# M6-T2d-1 FINAL VERIFICATION REPORT

**Task:** Verify production attachment upload cannot promote files without metadata persistence.
**Date:** 2026-12-11
**Branch:** `userGUIdev` (HEAD at verification start: `54ae320` "Add M6-T2d-1 task report")
**Verdict:** **PASS — no unsafe reachability exists. No code changes required.**

---

## 1. Production Reachability

The five questions from the task, answered with source-level evidence.

### Q1. Can production issue attachment tokens?

**YES — by design.** The claim-bound token handlers are registered in the production DI container and dispatched on the main JSON channel (port 5000):

- `src/Chat.Server/ServerServiceConfig.cs` (lines ~155-158):
  ```csharp
  services.AddSingleton<FileUploadTokenMessageHandler>();
  services.AddSingleton<FileDownloadTokenMessageHandler>();
  ```
- `src/Chat.Server/Handlers/FileUploadTokenMessageHandler.cs` (line ~188) calls
  `_tokens.IssueAttachment(..., FileTransferTokenService.KindAttachmentUpload, AttachmentTransferClaims.ForUpload(...))`
  **only after** `AuthorizeUploadAsync` returns `Allowed` (authorization point 1, lines ~150-180).
- `src/Chat.Server/Handlers/FileDownloadTokenMessageHandler.cs` (line ~128) does the same for downloads with `AttachmentTransferClaims` carrying the server-resolved storage name.

This is the intended M6-T2d-1 behavior: tokens are issued, but they are claim-bound and single-use.

### Q2. Can production redeem those tokens on port 5001?

**NO.** The port 5001 listener is wired exclusively to the avatar server:

- `src/Chat.Server/server.cs` (line ~63): `var transferServer = serviceProvider.GetRequiredService<FileTransferServer>();`
- `src/Chat.Server/server.cs` (line ~78): `_ = FileTransferListener.RunAsync(fileListener, certificate, transferServer, shutdown.Token);`
- `src/Chat.Server/FileTransfer/FileTransferServer.cs` (line ~283): `FileTransferListener.RunAsync(TcpListener, X509Certificate2, FileTransferServer transferServer, CancellationToken)` — the parameter is **typed to `FileTransferServer`**, so `AttachmentTransferServer` cannot be passed without a source change.
- `FileTransferServer.HandleConnectionAsync` (lines ~90, ~107) redeems the token and dispatches only on `KindUpload`/`KindDownload` (`"upload"`/`"download"`). An attachment-kind token (`"attachment_upload"`/`"attachment_download"`) fails the ordinal kind match in `FileTransferTokenService.Redeem` → `null` → status byte `1` (rejected).

`AttachmentTransferServer` is DI-registered (`ServerServiceConfig.cs` line ~138) but **never resolved or wired to any listener** in production composition (`server.cs` never references it).

### Q3. Can production attachment upload promote files?

**NO.** Two independent barriers:

1. **No listener:** `AttachmentTransferServer` has no TCP listener in production (see Q2). Its `HandleConnectionAsync` is unreachable from any production socket.
2. **Seam disabled + authorization recheck:** even if a connection reached it, the public constructor leaves `AllowPromotingUploadsForTests = false`, and the upload path (`AttachmentTransferServer.cs` lines ~219-330) requires, in order:
   - non-null `ticket.Claims` (fail-closed; `IssueAttachment` throws `ArgumentException` on attachment-kind-with-null-claims, so a null-claims attachment ticket cannot exist),
   - transfer-start `AuthorizeUploadAsync` recheck on fresh server state **before** the admission lease, size header, and first payload byte (the authorization linearization point),
   - admission lease (D7), disk-capacity gate (D8), bounded payload with idle+total timeouts.

### Q4. Can production upload succeed without metadata?

**NO.** There is no production path that accepts an attachment payload at all (Q2/Q3). The only upload path is inside `AttachmentTransferServer`, which is unreachable in production and gated by the authorization recheck. Metadata persistence (the DB INSERT) is explicitly deferred to M6-T2d-2 — the code comment at `AttachmentTransferServer.cs` (~line 408) states: *"M6-T2d will persist the metadata row (including stored.Sha256) and only then confirm; in M6-T2c the promoted file is the durable result."* Since the promoting path cannot be reached in production, **no file can be promoted without metadata in production**.

### Q5. Can avatar tokens reach attachment storage?

**NO.** `FileTransferServer` depends on `IFileStorage` (`FileTransferServer.cs` line 39), satisfied by `FileSystemAvatarStorage` (`ServerServiceConfig.cs` line ~131). `IAttachmentStorage`/`FileSystemAttachmentStorage` is a separate abstraction wired only into `AttachmentTransferServer` (unreachable). Avatar tokens are issued with `Issue(..., KindUpload/KindDownload)` and no claims (`AvatarUploadTokenMessageHandler.cs` line 84, `AvatarDownloadTokenMessageHandler.cs` line 97); even if such a token were presented to an attachment endpoint, the null-claims check rejects it.

---

## 2. Test-Only Bypass Analysis

| Verification | Result | Evidence |
|---|---|---|
| Production composition root never enables bypass | ✅ | `server.cs` never references `AttachmentTransferServer`, `CreateForTests`, or `AllowPromotingUploadsForTests`. Workspace grep for `CreateForTests\|AllowPromotingUploadsForTests`: 15 matches in 7 files — production source touches only `AttachmentTransferServer.cs` (the declaration itself); all other matches are tests, the csproj comment, and reports. |
| No public API can enable the bypass | ✅ | `internal bool AllowPromotingUploadsForTests { get; private set; }` (`AttachmentTransferServer.cs` line 75) — no public setter. `internal static CreateForTests(...)` (line 84) is the only code path that sets it `true`. The public constructor leaves it `false` and **requires** `IAttachmentAuthorizationService` (fail-closed). |
| No production listener uses the bypass | ✅ | The only production listener (`FileTransferListener` in `FileTransferServer.cs`) is typed to `FileTransferServer` and handles only avatar kinds. `AttachmentTransferServer` is unwired. |
| No production attachment promoted without metadata | ✅ | Follows from Q3/Q4: the promoting path is unreachable in production and recheck-gated. |
| `InternalsVisibleTo` scope | ✅ | `src/Chat.Server/Chat.Server.csproj` lines 29-32: only `Chat.Client.Tests` and `Chat.Server.Tests`. No production assembly receives internals. |
| Regression coverage | ✅ | `AttachmentTokenAuthorizationTests` R07 (reflection): asserts no public writable `AllowPromotingUploadsForTests` and every public constructor requires `IAttachmentAuthorizationService`. |

**Conclusion: no unsafe reachability exists. Per the task instruction ("If unsafe reachability exists: Disable the unsafe path…"), no disabling change and no additional regression tests are required. M6-T2d-2 is NOT implemented.**

---

## 3. Authorization Regression Evidence (targeted suites only)

Executed after a clean solution build (`dotnet build ChatApp.sln -p:EnableWindowsTargeting=true` → **Build succeeded**):

| Suite | Command filter | Result |
|---|---|---|
| Attachment token issuance + transfer-start authorization (T01-T10, A03/A05-A07/A15, D02-D04, R06, R07, replay T05) | `dotnet test Tests/IntegrationTests/Chat.Server.Tests/Chat.Server.Tests.csproj --filter "FullyQualifiedName~AttachmentTokenAuthorizationTests\|FullyQualifiedName~FileTransferTokenServiceTests" --no-build` | **Passed: 51, Failed: 0** |
| Transfer-start recheck loopback + timeout/admission (production-ctor paths) | `dotnet test Tests/UnitTests/Chat.Client.Tests/Chat.Client.Tests.csproj --filter "FullyQualifiedName~AttachmentTransferLoopbackTests\|FullyQualifiedName~AttachmentTimeoutAdmissionTests" --no-build` | **Passed: 29, Failed: 0** |
| Avatar token compatibility (avatar kinds unaffected by M6-T2d-1) | `dotnet test Tests/UnitTests/Chat.Client.Tests/Chat.Client.Tests.csproj --filter "FullyQualifiedName~AvatarFileTransfer\|FullyQualifiedName~FileTransferLoopbackTests\|FullyQualifiedName~TlsChatConnectionAvatarTokenCorrelation" --no-build` | **Passed: 22, Failed: 0** |

**Total: 102 passed, 0 failed, 0 skipped.**

---

## 4. Tests Executed / Not Executed

- **Executed:** the three targeted suites above (102 tests, all green).
- **NOT executed (intentionally, per task §3):** full solution regression. No other suites were run.

---

## 5. Files Changed

**None.** The verification found no unsafe reachability, so no production or test code was modified in this task. Working tree at verification start already contained pre-existing unrelated untracked/modified files (diagnostic logs, SQL scratch files, earlier reports) — these were left untouched and unstaged.

---

## 6. Commit Hashes

No new code commits were required for this verification. The implementation under verification consists of the M6-T2d-1 commits `3e75fae..54ae320` on `userGUIdev` (final implementation commit `144b33b` "Add attachment token authorization test suite"; report commit `54ae320` "Add M6-T2d-1 task report"). The only new commit from this task is the report itself (see §8).

---

## 7. Remaining Risks

1. **`AttachmentTransferServer` is DI-registered but unwired** (`ServerServiceConfig.cs` line ~138). This is intentional scaffolding for M6-T2d-2, which must wire a dedicated attachment listener and add the metadata INSERT before confirming an upload. Until then, attachment tokens issued on port 5000 are redeemable nowhere — clients get a token that cannot be used (functional gap, not a security gap).
2. **Uploaded-file orphaning:** if M6-T2d-2 were partially wired without the metadata INSERT, staged files could orphan. Mitigated by design: startup-only orphan cleanup (D9) is planned for M6-T2d-2, and the current unreachable promoting path prevents any orphan creation today.
3. **`InternalsVisibleTo` grants test assemblies access to the seam.** Acceptable: both are test projects in the same solution; R07 pins the API shape via reflection.
4. **Authorization linearization is transfer-start only:** revocation after the recheck does not abort an in-flight transfer (documented task §14 E/F behavior, not a defect).

---

## 8. Closure Recommendation

**APPROVE M6-T2d-1 as verified.** Production cannot promote attachment uploads without metadata persistence: the promoting path is unreachable (no listener wiring), the test-only bypass is internal-only with no production call site, and the authorization recheck gates the only upload path. All 102 targeted authorization tests pass.

**Recommended next step (on explicit user instruction only):** proceed to M6-T2d-2 — wire the attachment transfer listener and persist the metadata row (including `stored.Sha256`) before confirming the upload, plus startup-only orphan cleanup (D9).

Per the task: M6-T2d-2 is NOT started. M6 is NOT frozen. Awaiting review.
