using System.Security.Cryptography;

namespace Dvinholm.App.Tests;

/// <summary>
/// Synthetic Windows-only DPAPI vault checks. No live CEM, PIN search
/// transport, vehicle identifier or real user vault is ever accessed.
/// </summary>
public sealed class CemPinVaultHardeningTests
{
    private static CemPinAttemptResult SyntheticAdapterCandidate() =>
        CemPinAttemptResult.Accepted(new CemPinSecret(
            [0x12, 0x34, 0x56, 0x78, 0x90, 0x12],
            CemPinResultOrigin.AdapterUnattested));

    private static void InVault(Action<string, CemPinStore> test)
    {
        if (!OperatingSystem.IsWindows()) return;
        var path = Path.Combine(Path.GetTempPath(),
            "dvinholm-cem-vault-check-" + Guid.NewGuid().ToString("N"));
        try { test(path, new CemPinStore(path)); }
        finally { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
    }

    [Fact]
    public void ProtectAndWipeErasesPlaintextBeforeReturningEncryptedPayload()
    {
        if (!OperatingSystem.IsWindows()) return;
        var recordId = Guid.NewGuid();
        var original = new byte[] { 0x12, 0x34, 0x56, 0x78, 0x90, 0x12 };
        var plaintext = (byte[])original.Clone();
        byte[]? encrypted = null;
        byte[]? restored = null;
        try
        {
            encrypted = CemPinWindowsProtection.ProtectAndWipe(plaintext, recordId);
            Assert.All(plaintext, b => Assert.Equal((byte)0, b));
            Assert.Equal(-1, encrypted.AsSpan().IndexOf(original));
            restored = CemPinWindowsProtection.Transform(encrypted, recordId, protect: false);
            Assert.Equal(original, restored);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(original);
            CryptographicOperations.ZeroMemory(plaintext);
            if (encrypted is not null) CryptographicOperations.ZeroMemory(encrypted);
            if (restored is not null) CryptographicOperations.ZeroMemory(restored);
        }
    }

    [Fact]
    public void ProtectAndWipeErasesPlaintextOnDpapiSizeRejection()
    {
        if (!OperatingSystem.IsWindows()) return;
        var plaintext = new byte[9000];
        Array.Fill(plaintext, (byte)0xA5);
        try
        {
            Assert.Throws<CryptographicException>(() =>
                CemPinWindowsProtection.ProtectAndWipe(plaintext, Guid.NewGuid()));
            Assert.All(plaintext, b => Assert.Equal((byte)0, b));
        }
        finally { CryptographicOperations.ZeroMemory(plaintext); }
    }

    [Fact]
    public void OversizedDpapiOutputIsRejectedWithoutReturningProtectedBytes()
    {
        if (!OperatingSystem.IsWindows()) return;
        // Larger than the vault's bounded encrypted record: DPAPI itself
        // succeeds but Transform must reject the >8192-byte native output.
        var oversized = new byte[9000];
        Array.Fill(oversized, (byte)0xA5);
        try
        {
            var error = Assert.Throws<CryptographicException>(() =>
                CemPinWindowsProtection.Transform(oversized, Guid.NewGuid(), protect: true));
            Assert.DoesNotContain("A5A5", error.ToString());
        }
        finally { CryptographicOperations.ZeroMemory(oversized); }
    }

    [Fact]
    public void DpapiOutputCannotBeRestoredWithDifferentRecordEntropy()
    {
        if (!OperatingSystem.IsWindows()) return;
        var synthetic = new byte[] { 0x12, 0x34, 0x56, 0x78, 0x90, 0x12 };
        var first = Guid.NewGuid();
        var second = Guid.NewGuid();
        byte[]? protectedBytes = null;
        byte[]? restored = null;
        try
        {
            protectedBytes = CemPinWindowsProtection.Transform(synthetic, first, protect: true);
            Assert.Equal(-1, protectedBytes.AsSpan().IndexOf(synthetic));
            Assert.Throws<CryptographicException>(() =>
                CemPinWindowsProtection.Transform(protectedBytes, second, protect: false));
            restored = CemPinWindowsProtection.Transform(protectedBytes, first, protect: false);
            Assert.Equal(synthetic, restored);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(synthetic);
            if (protectedBytes is not null) CryptographicOperations.ZeroMemory(protectedBytes);
            if (restored is not null) CryptographicOperations.ZeroMemory(restored);
        }
    }

    [Fact]
    public void CurrentUserDpapiRoundtripOnlyPublishesOpaqueFile() =>
        InVault((folder, store) =>
        {
            using var candidate = SyntheticAdapterCandidate();
            var record = store.Save(candidate, 30682981);
            var encoded = File.ReadAllBytes(Path.Combine(folder, record.Id.ToString("N") + ".dpapi"));
            Assert.True(encoded.Length > 23);
            Assert.Equal(-1, encoded.AsSpan().IndexOf(
                new byte[] { 0x12, 0x34, 0x56, 0x78, 0x90, 0x12 }));
            Assert.Single(store.List().Entries);
            using var restored = store.Load(record);
            Assert.True(restored.TryReveal(bytes =>
                Assert.True(bytes.SequenceEqual(new byte[] { 0x12, 0x34, 0x56, 0x78, 0x90, 0x12 }))));
        });

    [Fact]
    public void InventoryNeverProcessesMoreThanBoundedFileCount() =>
        InVault((folder, store) =>
        {
            Directory.CreateDirectory(folder);
            for (var i = 0; i <= CemPinStore.MaxVisibleRecords; i++)
                File.WriteAllText(Path.Combine(folder,
                    Guid.NewGuid().ToString("N") + ".dpapi"), "not DPAPI");
            var result = store.List();
            Assert.Empty(result.Entries);
            Assert.Equal(CemPinStore.MaxVisibleRecords + 1, result.UnavailableCount);
        });

    [Fact]
    public void OversizedRecordIsUnreadableAndNeverDisclosesItsContents() =>
        InVault((folder, store) =>
        {
            using var candidate = SyntheticAdapterCandidate();
            var selected = store.Save(candidate, 30682981);
            File.WriteAllBytes(Path.Combine(folder, selected.Id.ToString("N") + ".dpapi"),
                new byte[8193]);
            Assert.Equal(1, store.List().UnavailableCount);
            var ex = Assert.Throws<InvalidOperationException>(() => store.Load(selected));
            Assert.DoesNotContain(folder, ex.ToString());
            Assert.DoesNotContain("123456789012", ex.ToString());
        });

    [Fact]
    public void RenamedEncryptedRecordCannotBeReadUnderAnotherGuid() =>
        InVault((folder, store) =>
        {
            using var candidate = SyntheticAdapterCandidate();
            var saved = store.Save(candidate, 30682981);
            var second = Guid.NewGuid();
            File.Move(Path.Combine(folder, saved.Id.ToString("N") + ".dpapi"),
                Path.Combine(folder, second.ToString("N") + ".dpapi"));
            var inventory = store.List();
            Assert.Equal(1, inventory.UnavailableCount);
            var renamed = Assert.Single(inventory.UnavailableRecords);
            Assert.Equal(second, renamed.Id);
            Assert.Throws<InvalidOperationException>(() => store.Load(saved with { Snapshot = renamed }));
        });

    [Fact]
    public void ExclusiveRecordLockTemporarilyPreventsDecryptWithoutDataLoss() =>
        InVault((folder, store) =>
        {
            using var candidate = SyntheticAdapterCandidate();
            var saved = store.Save(candidate, 30682981);
            var file = Path.Combine(folder, saved.Id.ToString("N") + ".dpapi");
            using (new FileStream(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                Assert.Throws<InvalidOperationException>(() => store.Load(saved));
                var locked = store.List();
                Assert.Equal(1, locked.UnavailableCount);
                Assert.Empty(locked.UnavailableRecords);
                Assert.Throws<InvalidOperationException>(() => store.Delete(saved));
            }
            using var restored = store.Load(saved);
            Assert.True(restored.IsAvailable);
        });

    [Fact]
    public void RevokedCandidateBeforeStagingDoesNotCreateVaultDirectory()
        => InVault((folder, store) =>
        {
            var bytes = new byte[] { 0x12, 0x34, 0x56, 0x78, 0x90, 0x12 };
            using var secret = new CemPinSecret(bytes, CemPinResultOrigin.AdapterUnattested);
            using var candidate = CemPinAttemptResult.Accepted(secret, () => false);
            var error = Assert.Throws<InvalidOperationException>(() =>
                store.Save(candidate, 30682981));
            Assert.Equal("The encrypted PIN record could not be saved.", error.Message);
            Assert.False(Directory.Exists(folder));
            Assert.All(bytes, b => Assert.Equal((byte)0, b));
        });

    [Fact]
    public void FailedTruncatedStagingDoesNotOverwritePreviousEncryptedPin() =>
        InVault((folder, store) =>
        {
            using var candidate = SyntheticAdapterCandidate();
            var original = store.Save(candidate, 30682981);
            var broken = new CemPinStore(folder, (path, bytes) =>
            {
                File.WriteAllBytes(path, bytes[..Math.Min(8, bytes.Length)]);
                throw new IOException("PRIVATE PIN NEVER LOG");
            });
            var ex = Assert.Throws<InvalidOperationException>(() =>
                broken.Save(candidate, 30682981));
            Assert.DoesNotContain("PRIVATE PIN NEVER LOG", ex.ToString());
            Assert.Single(Directory.GetFiles(folder, "*.dpapi"));
            Assert.Empty(Directory.GetFiles(folder, "*.tmp"));
            using var restored = store.Load(original);
            Assert.True(restored.IsAvailable);
        });

    [Fact]
    public void DeleteIsIdempotentAndCannotAffectAnotherSavedEntry() =>
        InVault((folder, store) =>
        {
            using var first = SyntheticAdapterCandidate();
            using var second = SyntheticAdapterCandidate();
            var a = store.Save(first, 30682981);
            var b = store.Save(second, 30682981);
            store.Delete(a);
            store.Delete(a);
            Assert.Throws<InvalidOperationException>(() => store.Load(a));
            Assert.Equal(b.Id, Assert.Single(store.List().Entries).Id);
        });

    [Fact]
    public void ReplacingSavedResultDisposesPreviousSecretBeforeNewReveal() =>
        InVault((folder, store) =>
        {
            using var first = SyntheticAdapterCandidate();
            var oldRecord = store.Save(first, 30682981);
            using var second = SyntheticAdapterCandidate();
            var newRecord = store.Save(second, 30682981);
            var previous = store.Load(oldRecord);
            using var oldResult = CemPinAttemptResult.Restored(previous);
            Assert.True(previous.IsAvailable);
            var next = store.Load(newRecord);
            oldResult.Dispose();
            Assert.False(previous.IsAvailable);
            using var newResult = CemPinAttemptResult.Restored(next);
            Assert.True(newResult.HasPin);
            var unexpectedReveal = false;
            Assert.False(oldResult.TryReveal(_ => unexpectedReveal = true));
            Assert.False(unexpectedReveal, "Replaced PIN must not reach the callback.");
        });
}
