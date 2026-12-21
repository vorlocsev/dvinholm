using System.Buffers.Binary;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using Microsoft.Win32.SafeHandles;

namespace Dvinholm.App;

// A selection identifies the encrypted bytes, including when a record is
// restored or replaced under an existing GUID. Neither the digest nor any
// ciphertext belongs in a caption, a serialized inventory or an error.
internal sealed class CemPinRecordSnapshot
{
    private readonly byte[] _digest;
    internal Guid Id { get; }

    internal CemPinRecordSnapshot(Guid id, ReadOnlySpan<byte> ciphertext)
    {
        Id = id;
        _digest = SHA256.HashData(ciphertext);
    }

    internal void Verify(ReadOnlySpan<byte> ciphertext)
    {
        Span<byte> actual = stackalloc byte[SHA256.HashSizeInBytes];
        try
        {
            SHA256.HashData(ciphertext, actual);
            if (!CryptographicOperations.FixedTimeEquals(_digest, actual))
                throw new IOException("PIN record changed since selection.");
        }
        finally { CryptographicOperations.ZeroMemory(actual); }
    }

    public override string ToString() => "Encrypted CEM PIN record (contents withheld)";
}

internal sealed record CemPinSavedEntry(CemPinRecordSnapshot Snapshot, uint PartNumber, DateTimeOffset SavedAt)
{
    internal Guid Id => Snapshot.Id;
    public override string ToString() => "Saved CEM PIN record (contents withheld)";
}
internal sealed record CemPinStoreInventory(IReadOnlyList<CemPinSavedEntry> Entries, int UnavailableCount)
{
    internal IReadOnlyList<CemPinRecordSnapshot> UnavailableRecords { get; init; } = [];
}

/// <summary>Per-find encrypted records. No VIN, plaintext PIN, or vehicle-match inference.</summary>
internal sealed class CemPinStore
{
    private const int PayloadLength = 23;
    internal const int MaxVisibleRecords = 128;
    private const int MaxProtectedBytes = 8192;
    private readonly string _directory;
    private readonly Action<string, byte[]> _stage;

    internal CemPinStore(string directory, Action<string, byte[]>? stage = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(directory);
        _directory = Path.GetFullPath(directory);
        _stage = stage ?? ((path, bytes) =>
        {
            using var file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None);
            file.Write(bytes);
            file.Flush(flushToDisk: true);
        });
    }

    private Mutex AcquireWriteGate(
        CancellationToken cancellationToken = default, Func<bool>? leaseCurrent = null)
    {
        // Shared by Save and Delete so cooperating Dvinholm processes cannot
        // race record creation and deletion. Only the vault path, never a
        // vehicle identifier or PIN, contributes to the kernel mutex name.
        var normalized = Path.TrimEndingDirectorySeparator(_directory).ToUpperInvariant();
        var digest = SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(normalized));
        var mutex = new Mutex(false, @"Local\Dvinholm.CemPinVault." + Convert.ToHexString(digest));
        try
        {
            // A single 15-second WaitOne cannot observe a user's cancellation
            // or an invalidated ECU lease until the entire wait completes.
            // Poll at most every 50 ms, preserving the absolute deadline.
            var clock = Stopwatch.StartNew();
            var deadline = TimeSpan.FromSeconds(15);
            var interval = TimeSpan.FromMilliseconds(50);
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (leaseCurrent is not null && !leaseCurrent())
                    throw new InvalidOperationException();

                var remaining = deadline - clock.Elapsed;
                if (remaining <= TimeSpan.Zero) throw new IOException();
                try
                {
                    if (mutex.WaitOne(remaining < interval ? remaining : interval))
                        return mutex;
                }
                catch (AbandonedMutexException) { return mutex; }
            }
        }
        catch
        {
            mutex.Dispose();
            throw;
        }
    }

    internal CemPinSavedEntry Save(
        CemPinAttemptResult result, uint partNumber, CancellationToken cancellationToken = default)
    {
        try
        {
            using var mutex = AcquireWriteGate(cancellationToken, () => result?.HasPin == true);
            try { return SaveWithWriteGate(result, partNumber, cancellationToken); }
            finally { mutex.ReleaseMutex(); }
        }
        catch (Exception)
        {
            throw new InvalidOperationException("The encrypted PIN record could not be saved.");
        }
    }

    private CemPinSavedEntry SaveWithWriteGate(
        CemPinAttemptResult result, uint partNumber, CancellationToken cancellationToken)
    {
        byte[]? plain = null;
        byte[]? encrypted = null;
        string? temporary = null;
        CemPinRecordSnapshot? committed = null;
        try
        {
            ArgumentNullException.ThrowIfNull(result);
            void RequireCurrent()
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (!result.HasPin) throw new InvalidOperationException();
            }

            RequireCurrent();
            // Synthetic/metadata-only/expired or revoked results must never
            // populate this store. HasPin revalidates the live cancellation,
            // ECU identity and J2534 lease for an accepted live candidate.
            if (partNumber == 0 || result.Status != CemPinAttemptStatus.CandidateAccepted ||
                result.Origin != CemPinResultOrigin.AdapterUnattested || !result.HasPin)
                throw new InvalidOperationException();
            var id = Guid.NewGuid();
            var savedAt = DateTimeOffset.UtcNow;
            plain = new byte[PayloadLength];
            "DCP1"u8.CopyTo(plain);
            plain[4] = (byte)CemPinResultOrigin.AdapterUnattested;
            BinaryPrimitives.WriteUInt32LittleEndian(plain.AsSpan(5), partNumber);
            BinaryPrimitives.WriteInt64LittleEndian(plain.AsSpan(9), savedAt.UtcTicks);
            if (!result.TryReveal(bytes => bytes.CopyTo(plain.AsSpan(17))))
                throw new InvalidOperationException();
            // The plaintext payload is no longer needed after DPAPI returns.
            // Wipe it now, rather than retaining it throughout staging,
            // filesystem contention and possible rollback.
            encrypted = CemPinWindowsProtection.ProtectAndWipe(plain, id);
            RequireCurrent();
            if (encrypted.Length is <= 0 or > MaxProtectedBytes)
                throw new IOException("Protected record size rejected.");
            var snapshot = new CemPinRecordSnapshot(id, encrypted);
            RejectLinkedAncestors();
            Directory.CreateDirectory(_directory);
            RejectLinkedAncestors();
            // A process crash bypasses Save's finally cleanup. Recover only
            // expired, correctly named Dvinholm staging files in a bounded
            // best-effort sweep; never touch fresh or unrelated .tmp files.
            CleanupStaleTemporaryStages();
            RequireCurrent();
            // The inventory deliberately enumerates at most 128 protected
            // records. Do not silently save more entries than the UI can
            // enumerate, including malformed/undecryptable .dpapi files.
            EnsureRecordCapacity();
            temporary = Path.Combine(_directory, StageName(id, Guid.NewGuid()));
            _stage(temporary, encrypted);
            // Staging may take time or invoke an injected writer in tests.
            // A revoked in-memory candidate or cancelled caller must not
            // reach a final filename after the staging writer completes.
            RequireCurrent();
            var staged = ReadBounded(temporary);
            try { snapshot.Verify(staged); }
            finally { CryptographicOperations.ZeroMemory(staged); }
            RequireCurrent();
            // Recheck external additions after staging. Cooperating Dvinholm
            // writers are serialized until rollback/cleanup finishes.
            EnsureRecordCapacity();
            var destination = FilePath(id);
            if (File.Exists(destination))
                throw new IOException("PIN record collision.");
            // Recheck immediately before the atomic publication step, not
            // only when the secret was copied into the encryption buffer.
            RequireCurrent();
            File.Move(temporary, destination);
            temporary = null;
            committed = snapshot;
            // Revoke a newly published record if authorization disappeared
            // during the move. This never removes a pre-existing vault record.
            RequireCurrent();
            return new(snapshot, partNumber, savedAt);
        }
        catch (Exception)
        {
            if (committed is not null)
            {
                // We still hold the writer gate. Roll back only our own bytes.
                try { DeleteWithWriteGate(committed, requireStillUnavailable: false, null); }
                catch (Exception) { /* Best effort. Do not expose private file details. */ }
            }
            throw new InvalidOperationException("The encrypted PIN record could not be saved.");
        }
        finally
        {
            if (plain is not null) CryptographicOperations.ZeroMemory(plain);
            if (encrypted is not null) CryptographicOperations.ZeroMemory(encrypted);
            if (temporary is not null)
            {
                try { File.Delete(temporary); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        }
    }

    internal CemPinStoreInventory List()
    {
        try
        {
            RejectLinkedAncestors();
            if (!Directory.Exists(_directory)) return new(Array.Empty<CemPinSavedEntry>(), 0);
            var entries = new List<CemPinSavedEntry>();
            var unreadable = new List<CemPinRecordSnapshot>();
            var unavailable = 0;
            var inspected = 0;
            foreach (var path in Directory.EnumerateFiles(_directory, "*.dpapi"))
            {
                // A hostile or corrupted vault directory must not trigger an
                // unbounded number of DPAPI operations or consume arbitrary RAM.
                if (++inspected > MaxVisibleRecords)
                {
                    unavailable++;
                    break;
                }
                var filename = Path.GetFileName(path);
                if (!Guid.TryParseExact(Path.GetFileNameWithoutExtension(path), "N", out var id) ||
                    id == Guid.Empty || !string.Equals(filename, RecordName(id), StringComparison.Ordinal))
                {
                    // Only a byte-for-byte canonical lowercase filename may
                    // be turned into a selectable GUID. On case-sensitive
                    // Windows directories, the reconstructed FilePath(id)
                    // could otherwise refer to a different encrypted record.
                    unavailable++;
                    continue;
                }
                byte[]? encrypted = null;
                try
                {
                    // Classify and fingerprint one read. Reopening on a DPAPI
                    // error could make a different file eligible for deletion.
                    encrypted = ReadBounded(path);
                    var snapshot = new CemPinRecordSnapshot(id, encrypted);
                    if (ReadMetadata(snapshot, encrypted) is { } entry)
                        entries.Add(entry);
                    else
                    {
                        unreadable.Add(snapshot);
                        unavailable++;
                    }
                }
                catch (Exception)
                {
                    // A locked, oversized, linked or otherwise unverifiable
                    // file counts toward capacity but cannot be selected.
                    unavailable++;
                }
                finally
                {
                    if (encrypted is not null) CryptographicOperations.ZeroMemory(encrypted);
                }
            }
            return new(entries.OrderByDescending(e => e.SavedAt).ToArray(), unavailable)
            {
                UnavailableRecords = unreadable.ToArray()
            };
        }
        catch (Exception) { throw new InvalidOperationException("Saved PIN records are unavailable."); }
    }

    internal CemPinSecret Load(CemPinSavedEntry selected)
    {
        byte[]? encrypted = null;
        byte[]? plain = null;
        try
        {
            encrypted = ReadBounded(FilePath(selected.Id));
            selected.Snapshot.Verify(encrypted);
            plain = CemPinWindowsProtection.Transform(encrypted, selected.Id, protect: false);
            if (ParseEntry(selected.Snapshot, plain) != selected)
                throw new CryptographicException();
            return new CemPinSecret(plain.AsSpan(17, 6).ToArray(), CemPinResultOrigin.AdapterUnattested);
        }
        catch (Exception) { throw new InvalidOperationException("The saved PIN record is unavailable."); }
        finally
        {
            if (plain is not null) CryptographicOperations.ZeroMemory(plain);
            if (encrypted is not null) CryptographicOperations.ZeroMemory(encrypted);
        }
    }

    internal void Delete(CemPinSavedEntry selected, Func<bool>? stillCurrent = null) =>
        DeleteCore(selected.Snapshot, requireStillUnavailable: false, stillCurrent);

    internal void DeleteUnavailable(CemPinRecordSnapshot selected, Func<bool>? stillCurrent = null) =>
        DeleteCore(selected, requireStillUnavailable: true, stillCurrent);

    private void DeleteCore(CemPinRecordSnapshot selected, bool requireStillUnavailable, Func<bool>? stillCurrent)
    {
        try
        {
            using var mutex = AcquireWriteGate(leaseCurrent: stillCurrent);
            try { DeleteWithWriteGate(selected, requireStillUnavailable, stillCurrent); }
            finally { mutex.ReleaseMutex(); }
        }
        catch (Exception) { throw new InvalidOperationException("The saved PIN record could not be deleted."); }
    }

    private void DeleteWithWriteGate(
        CemPinRecordSnapshot selected, bool requireStillUnavailable, Func<bool>? stillCurrent)
    {
        using var file = OpenRecord(FilePath(selected.Id), forDeletion: true);
        if (file is null) return; // Only a missing record is an idempotent success.

        var encrypted = ReadBounded(file);
        try
        {
            selected.Verify(encrypted);
            if (requireStillUnavailable && ReadMetadata(selected, encrypted) is not null)
                throw new IOException("PIN record became readable.");
        }
        finally { CryptographicOperations.ZeroMemory(encrypted); }

        // Confirmation may have expired while waiting for the writer gate or
        // DPAPI. Keep the validated file open until Windows accepts deletion.
        if (stillCurrent is not null && !stillCurrent()) throw new InvalidOperationException();
        MarkForDeletion(file.SafeFileHandle);
    }

    // Both inventory and confirmed cleanup use the same definition of an
    // unreadable payload. Unexpected I/O or runtime errors must propagate.
    private static CemPinSavedEntry? ReadMetadata(CemPinRecordSnapshot selected, byte[] encrypted)
    {
        byte[]? plain = null;
        try
        {
            plain = CemPinWindowsProtection.Transform(encrypted, selected.Id, protect: false);
            return ParseEntry(selected, plain);
        }
        catch (Exception error) when (error is CryptographicException or ArgumentOutOfRangeException)
        {
            return null;
        }
        finally { if (plain is not null) CryptographicOperations.ZeroMemory(plain); }
    }

    private void EnsureRecordCapacity()
    {
        var count = 0;
        foreach (var _ in Directory.EnumerateFiles(
            _directory, "*.dpapi", SearchOption.TopDirectoryOnly))
        {
            // Fail closed before creating an entry that would be invisible
            // to List's bounded inventory; never delete an existing record
            // automatically to make space.
            if (++count >= MaxVisibleRecords)
                throw new IOException("Encrypted PIN vault is full.");
        }
    }

    private static string RecordName(Guid id) => $"{id:N}.dpapi";
    private string FilePath(Guid id) => Path.Combine(_directory, RecordName(id));
    private static string StageName(Guid id, Guid nonce) => $"{RecordName(id)}.{nonce:N}.tmp";

    // Round-trip through the writer's exact spelling. Two GUIDs alone do
    // not identify a Dvinholm stage, and Guid.TryParseExact accepts capitals.
    private static bool IsStageName(string name) =>
        name.Split('.') is [var record, _, var stage, _] &&
        Guid.TryParseExact(record, "N", out var id) && id != Guid.Empty &&
        Guid.TryParseExact(stage, "N", out var nonce) && nonce != Guid.Empty &&
        string.Equals(name, StageName(id, nonce), StringComparison.Ordinal);

    private void CleanupStaleTemporaryStages()
    {
        // A crash can leave an empty or partially written encrypted stage.
        // Cleanup is bounded, best effort and never needs to decrypt it.
        try
        {
            var olderThan = DateTime.UtcNow - TimeSpan.FromDays(1);
            foreach (var path in Directory.EnumerateFiles(
                _directory, "*.tmp", SearchOption.TopDirectoryOnly).Take(256))
            {
                if (!IsStageName(Path.GetFileName(path))) continue;

                try
                {
                    // Inspect and delete the same exclusive, non-link handle.
                    // A fresh replacement must never inherit an old timestamp
                    // check performed on a different file at this path.
                    using var file = OpenRecord(path, forDeletion: true);
                    if (file is null || file.Length > MaxProtectedBytes ||
                        File.GetLastWriteTimeUtc(file.SafeFileHandle) >= olderThan)
                        continue;
                    MarkForDeletion(file.SafeFileHandle);
                }
                catch (IOException) { /* An active or locked file is left alone. */ }
                catch (UnauthorizedAccessException) { }
                catch (System.Security.SecurityException) { }
            }
        }
        catch (IOException) { /* Cleanup is best effort, not a save prerequisite. */ }
        catch (UnauthorizedAccessException) { }
        catch (System.Security.SecurityException) { }
    }

    private void RejectLinkedAncestors()
    {
        // Reparse-point directories could redirect PIN records into a user-
        // unrelated tree. Fail closed rather than following a junction.
        for (DirectoryInfo? current = new(_directory);
            current is not null; current = current.Parent)
        {
            if (current.Exists &&
                (current.Attributes & FileAttributes.ReparsePoint) != 0)
                throw new IOException("Linked PIN vault directory rejected.");
        }
    }

    // File.Delete(path) would resolve the name again after validation.
    // Request DELETE access without DeleteOnClose so every rejected check
    // releases the handle with the original file intact.
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, FileShare share,
        IntPtr security, FileMode mode, uint flags, IntPtr template);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetFileInformationByHandle(
        SafeFileHandle file, int infoClass, ref byte info, uint size);

    private FileStream? OpenRecord(string path, bool forDeletion)
    {
        const uint genericRead = 0x80000000;
        const uint delete = 0x00010000;
        const uint openReparsePoint = 0x00200000;
        const int fileNotFound = 2, pathNotFound = 3;

        RejectLinkedAncestors();
        // Unlike FileStream, CreateFileW needs an extended path for long
        // profile names on hosts that have not opted in to long paths.
        if (path.Length >= 260 && !path.StartsWith(@"\\?\", StringComparison.Ordinal) &&
            !path.StartsWith(@"\\.\", StringComparison.Ordinal))
            path = path.StartsWith(@"\\", StringComparison.Ordinal)
                ? @"\\?\UNC\" + path[2..] : @"\\?\" + path;

        // Open the leaf itself, never a link target. Exclusive delete access
        // also excludes other writers and renames while comparing the bytes.
        var handle = CreateFileW(path, forDeletion ? genericRead | delete : genericRead,
            forDeletion ? FileShare.None : FileShare.Read, IntPtr.Zero,
            FileMode.Open, openReparsePoint, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastPInvokeError();
            handle.Dispose();
            if (forDeletion && error is fileNotFound or pathNotFound) return null;
            throw new IOException("Cannot open PIN record.");
        }
        try
        {
            if ((File.GetAttributes(handle) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                throw new IOException("Unsafe PIN record.");
            return new FileStream(handle, FileAccess.Read, bufferSize: 1);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    private static void MarkForDeletion(SafeFileHandle file)
    {
        const int fileDispositionInfo = 4;
        byte deleteFile = 1; // FILE_DISPOSITION_INFO contains one BOOLEAN.
        if (!SetFileInformationByHandle(file, fileDispositionInfo, ref deleteFile, sizeof(byte)))
            throw new IOException("Cannot delete PIN record.");
    }

    private byte[] ReadBounded(string path)
    {
        using var file = OpenRecord(path, forDeletion: false) ?? throw new FileNotFoundException();
        return ReadBounded(file);
    }

    private static byte[] ReadBounded(FileStream file)
    {
        var length = file.Length;
        if (length is <= 0 or > MaxProtectedBytes) throw new IOException();
        var bytes = new byte[(int)length];
        try
        {
            file.ReadExactly(bytes);
            return bytes;
        }
        catch
        {
            // An I/O failure after a partial read must not retain a
            // truncated protected record in a discarded managed buffer.
            CryptographicOperations.ZeroMemory(bytes);
            throw;
        }
    }

    private static CemPinSavedEntry ParseEntry(CemPinRecordSnapshot snapshot, byte[] plain)
    {
        if (plain.Length != PayloadLength || !plain.AsSpan(0, 4).SequenceEqual("DCP1"u8) ||
            plain[4] != (byte)CemPinResultOrigin.AdapterUnattested)
            throw new CryptographicException();
        foreach (var b in plain.AsSpan(17))
            if ((b >> 4) > 9 || (b & 15) > 9) throw new CryptographicException();
        var pn = BinaryPrimitives.ReadUInt32LittleEndian(plain.AsSpan(5));
        if (pn == 0) throw new CryptographicException();
        return new(snapshot, pn, new DateTimeOffset(BinaryPrimitives.ReadInt64LittleEndian(plain.AsSpan(9)), TimeSpan.Zero));
    }
}
