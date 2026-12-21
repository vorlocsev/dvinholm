# CEM PIN operation lease (Development, partial implementation)

Reviewed 2026-11-01. This increment extends the existing coordinator from
PR #680; it does not introduce a second transport or an executable PIN method.

## Implemented behavior

`CemPinSessionGuard.Capture` binds one attempt to the existing `J2534Session`,
its current `CanBus` and an opaque ECU-context object. Explicit owner consent
is mandatory. A disconnected capture never becomes valid after connection;
reconnection never revives the previous lease. Read errors permanently
invalidate it **and fault the shared J2534 transport** with a non-blocking
atomic flag. A fresh guard remains invalid until the explicit adapter
Disconnect/Connect lifecycle completes; merely clearing a synthetic read
error must not re-arm CEM requests. The read-error handler verifies that the
current transport is the same CAN bus captured by the lease: a stale guard
left subscribed across reconnect must not poison a newer, unrelated session. Disposing the lease unsubscribes its
read-error handler and invalidates it. The caller owns the lease and must dispose it after completion.

The current-context callback must be thread-safe and return a new opaque token
whenever ECU selection, transport addressing, evidence or consent changes.
It must not read WinUI controls from the background monitor or contain a VIN.
This lease proves neither physical CEM identity nor service entitlement.
The existing capability matrix remains the separate authorization boundary.

The coordinator requires a valid lease, checks it before dispatch and after
completion, and monitors it every 50 ms during a provider call. A lost session
or changed context requests cancellation and discards the receipt. This is
cooperative cancellation, not an atomic lock over native driver calls. Future
providers must check cancellation before every request and use bounded native
calls; the guard cannot retract a request already sent. No such production
provider is registered.

The deadline defaults to two minutes; callers can select a positive deadline
up to one hour for a documented method. Deadline expiration requests
cancellation. **The concurrency gate remains held until the provider actually
terminates**, even if it ignores cancellation. Returning early and allowing a
second operation on a still-active ECU is deliberately prohibited. Such a
provider may exceed the deadline; this is not a forced driver termination.
Authorization callback exceptions are also sanitized and release the gate.

No PIN bytes, credentials, VIN, dumps, files, logs or network calls are added.
Synthetic completion remains `FinishedWithoutPin`, never a real PIN result.
There is no new research screen or enabled Read PIN button.

## Source review and remaining blockers

| Source | Confirmed public information | Consequence for Dvinholm |
| --- | --- | --- |
| [Volvo VIDA communication tools](https://vidaresources.volvocars.biz/help-wbt/en/84bd9b036de4d0cbc0a801cc13408738.htm) | DiCE supports D2/GGD vehicles; the page distinguishes J2534-1 and J2534-2 scope in VIDA. | A generic J2534 connection or successful UDS reply does not establish a P2 CEM route. Reuse the existing stack only after the actual protocol and adapter capabilities are verified. |
| [D5T5 PIN information](https://d5t5.com/article/volvo-cem-pin-code) | Advertises VDASH for some P2 including XC90 V8; VDD has V8 exclusions. | A product workflow is described, but this page supplies no integration contract or revision-specific commands for Dvinholm. Do not automate its private endpoints or assume consent authorizes its protocol. |
| [P3Tool](https://p3tool.org/) | The public entry point is an account login. | No public P2 V8 service API or revision-specific contract was obtained in this review. P3 feature labels cannot establish P2 compatibility; no closed code was read or copied. |
| [vtl/volvo-cem-cracker README](https://github.com/vtl/volvo-cem-cracker) | Describes an OBD cracking project and model coverage claims. | Its brute-force route is explicitly outside this task. No algorithm, command, CAN ID or memory address is copied. |
| [kForth/CEM-B-Pin-Tool README](https://github.com/kForth/CEM-B-Pin-Tool) | Requires an already-read firmware image from an early P2 CEM-B. | Does not establish a live DiCE/J2534 method for a physical MY2009 V8 CEM. No firmware is uploaded or parsed. |

These sources do not validate an exact hardware/application/diagnostic software
revision, a callable authorized provider, or physical acceptance. The built-in
CEM support catalog remains empty. XC90 P2 V8 MY2009 remains a research target,
not a supported revision. There is no known verified PIN to reveal or persist.

To advance identification and a real provider, obtain an independently checked
hardware/software fingerprint, documented read-only protocol/addressing,
adapter capability evidence and a licensed service integration contract with
entitlement verification and result provenance. A generic VIN DID cannot fill
these gaps. Secure temporary PIN presentation and RU/EN live UI integration
remain unimplemented until there is a real provider result contract.

## Validation and physical acceptance protocol

Eight added automated checks cover consent/unknown-revision denial with zero
frames, stale connections, changed ECU context, read error/disconnection,
deadline/retry, non-cooperative cancellation with single-flight retention,
private callback-error redaction, and missing lease/invalid deadlines. They use
the existing in-memory J2534 adapter through real session lifecycle code.
All authorization bypasses are internal synthetic test seams, absent from UI.
The original eight coordinator tests now supply synthetic leases explicitly.

Local regression on a two-core Windows host initially passed 2184/2187 tests.
Three existing fixture issues were corrected without changing updater or
transport code: ZIP timestamps have no UTC offset, ISO-TP cancellation must
not depend on pool-timer availability, and passive scan traffic must not rely
on a delayed test continuation arriving within a 500 ms window. The latter
now feeds periodic synthetic RX traffic on a dedicated worker and still
requires exactly the two valid responder IDs, rejects both malformed IDs and
asserts zero transmitted frames. Final validation results belong to the PR's
exact-head CI and local test record, not to synthetic hardware support claims.
The final local focused run passed 35/35 checks (CEM PIN plus the three
affected regression classes) on Windows x86 with .NET SDK 10.0.403.

Windows x86 compilation and automatic tests are separate from interactive
Windows GUI acceptance. Neither constitutes a physical DiCE/J2534/CEM test.
No installed application, published Stable artifact or Virtual Car release is
modified by this increment.

Future physical acceptance, only after the documented route is approved:

1. Record adapter model, firmware, driver version, x86 capability and transport support.
2. Record owner consent and service entitlement without secrets in the report.
3. Verify exact CEM hardware/application/diagnostic identity independently of VIN.
4. Check the documented read-only route and reject unknown revisions before transmission.
5. Run the approved provider with stage reporting and verify result provenance privately.
6. Exercise cancellation, timeout, read failure and disconnect on a bench first.
7. Verify no secrets in logs, settings, snapshots or artifacts; test temporary reveal.
8. Verify CAN Monitor/UDS and GUI recovery, then record exact build SHA and verdict.

Until these checks pass, claim only partial implementation, not CEM PIN support.

Queued WinUI receive-error callbacks also capture `J2534Session.ConnectionEpoch`.
Every disconnect/replacement connection (including failed replacement) advances
that epoch before native teardown. If a queued error belongs to an old epoch,
its UI callback does not clear a newly connected session's diagnostic result.
These guards are synthetic and static checks, not interactive WinUI acceptance.

For read errors, J2534Session now stamps events with the generation captured
when each CAN receive bus is created. Both the WinUI callback and CEM lease
use this original bus generation, so a delayed old receive callback cannot
be confused with an error from a newly connected bus.

A CEM lease now acquires its CAN bus and originating read-error epoch in one
`J2534Session.CaptureConnectedBusSnapshot()` operation under the connection
lifecycle lock. Capture waits for an in-progress synthetic Connect (including
a failed Open) rather than combining an older bus with a newer epoch. This
snapshot does not start an ECU request or verify any physical CEM.

A subsequent receive-fault race hardening increment makes native RX invalidation
**epoch-scoped and lock-free**: a CEM guard stamps the originating CAN epoch,
not a global fault flag after a non-atomic bus comparison. If reconnect finishes
before a delayed old callback runs, that stamp cannot disable the new bus.
Fault stamps only advance monotonically, so a still-later old callback cannot
undo a newer bus's fault. An affected epoch remains blocked until explicit
Disconnect/Connect; capture refuses a faulted bus. Three extra offline tests
cover delayed old faults, out-of-order faults and reconnect recovery, with
zero synthetic transmitted CAN frames. No physical CEM operation is initiated.

The next offline increment distinguishes native adapter Read failures from
non-native receive diagnostics. A native read returning an error or throwing
now stamps its originating J2534 generation as faulted before any callback,
even when no CEM lease is subscribed. A late old-bus fault still cannot poison
a replacement connection. The session rejects fresh diagnostic snapshots until
an explicit disconnect/reconnect. Malformed CAN messages and failures of an
individual subscription filter remain nonfatal for the shared J2534 session
when no CEM lease is active. An active CEM PIN guard still conservatively
invalidates its own operation on any read-error notification. Added isolated
tests cover failure without a lease and nonfatal decode notification; existing
callback isolation and deferred teardown fixtures assert immediate fail-closed
status. No physical adapter was exercised.

A CI-discovered regression showed a short teardown window: after incrementing
the connection epoch, the old read-fault stamp no longer matched while the old
CAN bus had not yet been disposed. The session now marks the transport
invalid before incrementing the epoch or waiting for the native read worker.
The flag is cleared only after bus detach and adapter cleanup. A deterministic
offline test holds an in-flight fake Read while Disconnect retires the epoch
and asserts the old bus is never reported connected during teardown. No CEM
request is sent; no physical J2534 hardware is used.

The following offline lifecycle hardening closes a pre-dispatch window in
CemPinAttemptCoordinator. The first CEM lease check precedes the deadline and
cancellation-monitor setup; a reconnect, consent/context change or cancellation
can occur during that preparation. A second lease check and caller-cancellation
check now run immediately before invoking a PIN provider. The diagnostic gate
still remains held until any already-started provider terminates; each provider
must revalidate before every native request. Three synthetic regression tests
verify stale context, cancellation during final validation and a private
callback exception. Each denies provider invocation and PIN publication, with
no J2534 access or ECU transmissions.

The candidate itself now carries a revocable post-completion lease. The
coordinator binds an accepted in-memory candidate to the caller's
CancellationToken, its operation cancellation state and the original CEM
session/ECU/consent guard. HasPin, Origin and TryReveal recheck the lease;
failed checks dispose and cryptographically zero the owned six-byte buffer.
A late caller cancellation or ECU/context change therefore cannot leave an
old result available for subsequent reads after the single-flight coordinator
releases its gate. Saved vault records remain a distinct, explicitly
unverified offline workflow, not a live authorized CEM lease. This does not
retroactively undo a reveal or completed encrypted save that occurred before
revocation. Synthetic unit tests cover byte erasure/private callback errors;
virtual-adapter tests cover candidate revocation after completion without
physical ECU traffic.

The encrypted PIN vault now revalidates the revocable candidate at several
publication boundaries: before DPAPI encryption, after staging the temporary
encrypted file, before its final atomic rename, and after that rename. A
candidate revoked during staging therefore leaves no new .dpapi record or
temporary file. If revocation is detected immediately after the final rename,
Save attempts to remove only the new UUID-named record; existing records are
never overwritten or removed. Failures remain sanitized. This is a
best-effort check at filesystem boundaries, not a guarantee against a
revocation that occurs after Save has successfully returned or a filesystem
that refuses rollback deletion. No physical CEM or adapter tests are involved.

After a crash, an encrypted staging file can survive until a later authorized
save. Under the writer mutex, each save examines at most 256 top-level
`*.tmp` entries. The writer and cleanup share the exact filename format
`<record>.dpapi.<stage>.tmp`. Both IDs must be nonempty GUIDs written as 32
lowercase hexadecimal digits. Dvinholm has never written the shorter
`<record>.<stage>.tmp` form, so cleanup leaves those files alone.

Cleanup opens the file exclusively, rejects reparse points and directories,
then checks size and last-write time on the same handle used for deletion.
Only stages older than 24 hours and at most 8192 bytes qualify, including
empty or partial files left by an interrupted write. Cleanup never reads,
decrypts or logs their contents. Locked files and access errors are handled
on a best-effort basis. A later save can retry. Final `.dpapi` records and
subdirectories stay outside this sweep.

The Windows regression test holds a writer-generated stage open during
a simulated failure, then ages the surviving file and saves again. Other
tests cover similar filenames, fresh files, locks, the size and scan limits,
and preservation of committed records. All use isolated synthetic data.
On a short read or I/O error, `ReadBounded` still wipes any partial buffer.

Capacity of the encrypted PIN inventory is enforced at Save as well as at
List. Existing inventory scans intentionally stop after 128 .dpapi entries;
previously Save could still commit a 129th protected record that would become
unreachable through the bounded UI listing. Save now refuses a new record if
128 or more final .dpapi files already exist, regardless of whether those
files can be decrypted. The limit is checked once before staging and again
after staging, before publication, to catch sequential external additions.
Neither invalid nor old records are deleted automatically. A concurrent
external writer could still race the final check; this is not a global
cross-process transaction. Offline Windows DPAPI regression tests cover a full
vault, preserving existing records and restoring capacity, and a vault filled
during staging. No real CEM or native J2534 device is contacted.

Sequential capacity checks alone did not serialize concurrent Dvinholm
instances: with 127 records two writers could each observe spare capacity
and commit a 129th record. Save now holds a path-derived Windows Local named
mutex across its complete lifecycle, from capacity validation through
staging, final publication, failure rollback and temporary cleanup.
The name is SHA-256 of the canonical case-folded vault directory; no PIN,
VIN or other material is in the mutex name, and no lock file is created.
A bounded 15-second wait fails closed on contention; an abandoned mutex is
acquired for recovery, with normal vault validation still required. Mutex
scope is the current Windows logon session: unrelated sessions and
non-cooperating external filesystem writers can still race, so this is a
serialization guarantee for cooperating same-session Dvinholm instances,
not a global filesystem transaction. Offline tests verify that two stores
cannot exceed the visible 128-record cap and different vault directories
do not unnecessarily block one another. No physical J2534/CEM access.

The WinUI PIN experiment previously called CemPinStore.Save on the UI
dispatcher after provider completion. The new cooperating-instance mutex
may wait up to 15 seconds; blocking the dispatcher would delay Cancel,
window close and context edits. The UI now awaits the synchronous vault
save via Task.Run while continuing to hold its diagnostic _udsGate and own
the candidate/guard. After the worker completes it rechecks the window
generation, caller cancellation, CEM lease and candidate availability
before promoting the candidate into the revealable UI result. The finally
path still releases the diagnostic gate only after storage I/O has ended.
A static WinUI contract test verifies offload/revalidation/cleanup order.
The encrypted store's own revocation checks remain authoritative. No
physical ECU validation was conducted.

A narrow WinUI publication gap remained after moving PIN vault I/O to a
worker: Save could commit a new encrypted .dpapi entry, then the user could
cancel or change the ECU context before the UI resumed. The operation now
retains the encrypted record snapshot returned by Save. If the window closed,
diagnostic result generation changed, cancellation occurred, the CEM lease
became stale or the candidate expired before publication, the UI attempts
to roll back exactly that new record on a worker thread, while still holding
the diagnostic gate. It never deletes unrelated or pre-existing entries.
Rollback errors are sanitized and cannot restore an invalid result; a file
held by an external process might nevertheless survive a failed delete.
A static WinUI ordering check and a synthetic Windows DPAPI test verify
the rollback path and protection of an existing record. No live CEM is used.

The vault's path-scoped named mutex is now shared by Delete as well as Save.
Deleting a record from another cooperating Dvinholm instance waits for the
in-flight save's completion, then verifies the selected ciphertext before
requesting deletion on the open file. The mutex acquisition is centralized so
both operations have the same bounded 15-second fail-closed behavior, including
abandoned-mutex recovery. The saved-PIN WinUI dialog now performs DPAPI Load
and mutex-serialized Delete with Task.Run, without blocking the dispatcher;
after each awaited action it rechecks window closing and diagnostic generation.
A stale loaded secret is disposed by the existing finally block, never promoted
to the revealable UI state. Synthetic tests verify cross-instance save/delete
serialization and WinUI off-dispatcher ordering; no real CEM is contacted.

The PIN vault's cross-process writer lock now responds to cancellation or
revocation while contended. Save accepts an optional CancellationToken, and
the mutex waits in <=50 ms slices within the existing absolute 15-second
deadline, checking both the caller token and the candidate's live CEM lease.
The WinUI CEM PIN handler passes its cancellation token into the worker
rather than merely checking it after the save completes. Save also checks
the token after encryption, maintenance, staging, validation and final
publication; a cancellation detected after the rename still attempts to
remove only that new record. Delete retains the same gate and timeout
without an unrelated CEM cancellation dependency. Synthetic DPAPI tests
cover cancellation during a contended wait and staging without publishing
a second record. A blocked OS file operation cannot be forcefully aborted
by these checks, and the final UI publication race continues to use the
separate returned-record rollback. No physical CEM was contacted.

Deletion now distinguishes a genuinely absent record from an existing object
that cannot safely be deleted. File.Exists is insufficient for that decision:
it can return false on access errors or for a directory occupying a .dpapi
record path. Delete checks the opened handle and treats only
`ERROR_FILE_NOT_FOUND` and `ERROR_PATH_NOT_FOUND` as idempotent absence,
rejects directories and reparse points, and surfaces other failures as the
same sanitized user-facing error. Corrupt but ordinary encrypted files remain
explicitly deletable without modifying other vault records. Offline Windows
regression tests cover a disguised record directory, corrupt record removal,
and idempotence. No physical CEM or real adapter tests were performed.

DPAPI sensitive memory cleanup has been hardened in CemPinWindowsProtection.
On a failed Marshal.Copy, the destination managed buffer is now explicitly
zeroed before the exception propagates. In the native finally block, every
positive-length DPAPI output is wiped before LocalFree, including outputs
rejected as larger than the 8192-byte record limit; the earlier condition
skipped wiping rejected oversized outputs. The successful data layout,
current-user protection, GUID-bound entropy and size limits are unchanged.
Windows-only synthetic tests cover oversized DPAPI output rejection and
record GUID entropy mismatch, with explicit disposal of test buffers.
No physical CEM or external adapter was involved.

CemPinWindowsProtection.ProtectAndWipe now encapsulates protection of the
writable plaintext payload and guaranteed immediate zeroing of that same
managed buffer, whether encryption succeeds or DPAPI rejects the result.
CemPinStore.Save uses this helper, reducing plaintext residency across the
encrypted staging-file write, vault capacity scans, and publication.
Save's existing finally erasure remains as an additional defense. This
does not change the current-user DPAPI blob, GUID entropy, file naming or
on-disk format. Windows-only synthetic tests verify plaintext erasure on
successful encryption and an oversized protected-output failure, including
a valid same-GUID decrypt round trip. No vehicle or hardware tests.

The confidential CemPinSecret.TryReveal callback is now fail-closed.
Previously, an exception thrown by a WinUI text presenter or any other
reveal callback escaped through the result, leaving the owned six-byte PIN
available until its timer expired. The callback invocation is now guarded
inside the existing secret ownership lock: on exception the owned buffer
is immediately zeroed, the expiry timer is disposed, and TryReveal returns
false without exposing callback exception details. A subsequent reveal
cannot run. This applies both to live adapter-unattested candidates and
separately restored (locally encrypted) records. Tests use synthetic
callback exceptions and inspect owned buffer erasure and single-invocation
semantics; no real ECU or user PIN is involved.

Regression assertion integrity: CemPinSecret.TryReveal intentionally returns
false rather than propagating private callback errors. Existing negative tests
used Assert.Fail inside the callback and thus could no longer reliably
distinguish an unexpected callback from correctly denied access. All eight
identified negative callback checks in CemPinSecretTests, CemPinStoreTests and
CemPinVaultHardeningTests now set an explicit invocation marker, assert that
TryReveal returns false, and independently assert that the callback was never
invoked. This is a test-only guard against false-positive confidential
material disclosure checks.

A further reveal-lifecycle race is now covered by CemPinSecret.TryReveal.
A reveal callback can synchronously reenter Dispose (C# Monitor locks are
reentrant), or can run until the monotonic expiry deadline is reached.
Previously TryReveal returned true unconditionally after a nonthrowing
callback even if secret ownership had already been cleared. It now repeats
the monotonic expiry check after callback completion and reports success
only while the owned buffer remains available. Synthetic tests cover
reentrant disposal and an expiry clock advanced inside the callback;
both ensure zeroed source bytes, false success and no subsequent callback.
No live CEM or physical J2534 adapter is involved.

Recursive reveal is now denied. CemPinSecret holds a Monitor lock while
executing its disclosure callback; a callback on the same thread could
previously reenter either CemPinSecret.TryReveal or
CemPinAttemptResult.TryReveal and receive the same sensitive buffer again.
An ownership-locked _revealing gate now refuses nested disclosure without
calling the nested callback. The gate is reset in finally, including after
callback exceptions or revocation; valid subsequent explicit reveals remain
possible until expiry. Synthetic tests cover direct and result-mediated
recursive calls and expiry during the outer callback. No real CEM traffic.

Reveal callbacks no longer run while holding CemPinSecret's ownership lock.
A stalled WinUI presenter previously prevented the 30-second expiry timer
or another thread's Dispose from entering Clear, prolonging retention of the
owned six-byte PIN. TryReveal now creates an ephemeral six-byte presentation
copy under the lock, sets the recursive-reveal gate, then invokes the callback
outside the lock. Clear synchronously zeroes both the owned buffer and any
in-flight presentation copy on expiry/disposal. The callback's finally block
zeroes the copy again and releases the recursive-reveal gate, including when
the callback throws; post-callback expiry and ownership checks still reject a
revoked PIN. Synthetic concurrent tests demonstrate that explicit Dispose
and monotonic expiry can erase both buffers while a callback is paused and
that a resumed callback cannot report success. An in-flight callback may see
already-zeroed bytes after concurrent revocation; this intentionally fails
closed. The callback cannot be forcibly interrupted by the secret owner.
No physical CEM or J2534 hardware was exercised.

The final timer disposal step is now also fail-closed: Clear first zeroes the
owned PIN and any in-flight presentation buffer, then detaches the ITimer
reference before attempting Dispose. A custom TimeProvider may return a
timer whose Dispose throws; such an exception must not escape through UI or
prevent future idempotent revocation. The timer error is sanitized. Two
synthetic tests cover explicit secret disposal and monotonic expiry with a
fault-injecting ITimer that throws during Dispose. Production System timers
remain unchanged, and no CEM/driver access was performed.

### Expiry checks for live and restored results

After constructor validation, the secret owns the buffer. If the first
timestamp or expiry timer is unavailable, construction wipes that buffer
and returns a generic error. During use, a clock exception or a negative
elapsed time revokes access and wipes both the original and any active
presentation copy. A later successful clock reading cannot restore them.

Reading `Origin` applies the same lifetime and session checks as `HasPin`.
Once the 30-second limit is reached, the result reports no origin even if
the timer callback is still pending. `TryReveal` checks availability again
after the final session check, since time can expire during that check.
This prevents reporting success for an expired result. It cannot retract
bytes already seen by a callback. The separate 15-second WinUI display
limit and the encrypted file format are unchanged.

### Temporary display in Development

The window starts a repeating dispatcher timer before it enables Reveal for
either a live result or a saved record. If the timer fails to start or its
state cannot be read, the window discards the in-memory result. This does
not delete a saved record. An inactive window ignores reveal requests.
Switching away while a PIN is visible clears it. An unopened result stays
hidden and remains subject to its original expiry.

The reveal callback formats into a temporary character buffer. Only after
the callback returns successfully and the window rechecks the session,
timer and active window does it create a string for the text block. The
temporary buffer is wiped on every exit. The window clears the secret and
visible text before attempting timer cleanup, so failure to stop the timer
cannot keep the old result visible.

The view checks elapsed time every 200 ms and clears the text on the first
dispatched check at or after 15 seconds, or earlier on revocation. A blocked
UI thread can delay that check. The application cannot guarantee erasure of
an immutable string already handed to XAML. Synthetic session tests cover
cancellation, changed context, disconnect and receive failure. Source checks
cover WinUI wiring. Interactive focus changes and timing on Windows still
require separate verification.

## Selecting and deleting encrypted records in Development

Opening the saved-record dialog reads up to 128 local records. The dialog
lists readable entries by save time and part number. It labels an unreadable
entry as “Unavailable record N” and disables loading for that entry. A failed
decryption can also mean the file belongs to another Windows user. Deleting
either kind of record requires a second confirmation with Cancel as the
default. The confirmation never shows the PIN, a vehicle identity or a path.

Only a nonempty GUID in exactly 32 lowercase hexadecimal characters followed
by `.dpapi` can be selected. Reconstructing any other name could address a
different file in a case-sensitive directory. Malformed names, locked files,
links, empty files, files larger than 8192 bytes and the overflow marker
contribute to `UnavailableCount` without becoming selectable.

### What the selection covers

`List` reads each candidate once. It computes a SHA-256 digest and attempts
DPAPI validation on the same bounded buffer. Each `CemPinRecordSnapshot`
holds the GUID and a private digest. The UI keeps this object with the
selection. It never prints or serializes the digest. The DPAPI format,
current-user scope and GUID-based entropy remain unchanged.

- **Load** verifies the selected ciphertext before decrypting those bytes.
  A replacement with the same name, size, timestamp and part number still
  requires reopening the list. A stale UI result is disposed before display.
- **Delete** checks the snapshot under the vault writer mutex. For an
  unavailable entry it also repeats DPAPI and payload validation. If the
  same bytes have become readable, the deletion is refused.
- **Rollback** uses the snapshot taken at save time. Revocation immediately
  after publication or before the UI resumes can remove only the bytes
  committed by the cancelled save. Cleanup remains best effort if Windows
  refuses access.

The worker opens the final path component with `FILE_FLAG_OPEN_REPARSE_POINT`
and rejects reparse points and directories. For deletion it requests exclusive
read and delete access. It checks the encrypted bytes, rechecks the window
and diagnostic generation for a user action, then calls
`SetFileInformationByHandle(FileDispositionInfo)` on the same handle. Failed
checks close the handle without requesting deletion. Only a missing file or
path is an idempotent success. The UI stays responsive during disk access and
the mutex wait.

The digest identifies content. A byte-for-byte identical copy is equivalent.
Ancestor directories are checked separately and are not held open. The
design assumes a trusted per-user vault directory. Windows tests use
temporary directories and synthetic data, including an attempted rename
during the final check. Interactive WinUI and physical vehicle acceptance
remain separate. Release builds exclude the vault and its snapshot type.
