# Report — Group History Policy C & Group Ban

- **Branch:** `debug` (base: `d9c8d0d` "Add group system event order report")
- **Scope:** Two approved decisions implemented full-stack:
  1. **Group history policy C** — re-added members can access the COMPLETE group history (including messages sent while they were not members). While inactive (or banned) they must NOT access history/attachments.
  2. **Group ban** — the sole ADMIN can ban or unban users from a specific group.
- **Requirement IDs:** approved decisions in `docs/DECISION_OVERRIDES.md` (history policy C supersedes M5-T3-D02 for re-added members; ban decision: sole ADMIN bans/unbans per group).

---

## 1. Implementation summary

### History policy C
- `EfGroupRepository.AddMemberCoreAsync` and `ReviewInvitationAsync`: when the target has ANY prior CLOSED membership interval (`left_at != null`), the new interval's `history_access_from` is set to the group's `created_at` — regardless of the creator's history-sharing choice. First-time members keep M5-T3-D02 semantics (group `created_at` when history is shared, else their `joined_at`).
- While a user is NOT an active member, all existing authorization paths already reject history/attachment access (active-membership + `history_access_from` boundary checks). Policy C only widens the boundary at (re-)join time; it grants nothing to inactive users.
- Defense in depth for the banned case: `GroupHistoryHandler`, `AttachmentAuthorizationService` (upload + download) and `EfMessageRepository` (group send authorization) additionally check `IsBannedAsync` / the active-ban table.

### Group ban
- **Persistence:** new `group_bans` table (`GroupBanEntity` + EF migration `20261218130000_AddGroupBans`): one row per ban, `unbanned_at`/`unbanned_by` preserve history, partial unique index `UX_group_bans_active` on `(conversation_id, banned_account_id) WHERE unbanned_at IS NULL`, FKs (Restrict to accounts, Cascade to conversation), CHECK constraints on reason length.
- **Repository (`EfGroupRepository`):**
  - `BanMemberAsync` / `BanMemberCoreAsync`: under `WithRevocationGateAsync` → transaction → `LockLiveGroupAsync` (conversations row FOR UPDATE FIRST): caller must be ACTIVE (else `NotMember`) and ADMIN (else `NotAdmin`); target must exist; self-ban, already-ACTIVE-ban and target-is-ADMIN are `InvalidRequest`; the ban INSERT and the target's membership end (`left_at = now`) are ONE atomic write; `IsUniqueViolation` backstop for concurrent duplicate bans; COMMIT while the delivery gate is held.
  - `UnbanMemberAsync`: ACTIVE ADMIN only; sets `unbanned_at`/`unbanned_by` on the newest ACTIVE ban; target is NOT re-added automatically.
  - `ListBansAsync`: ACTIVE members only; public data only (username, display name, reason, banned-at — never account ids).
  - `IsBannedAsync`: used by add-member, invitation-approval, history, attachments and message-send paths.
  - Ban enforcement in `AddMemberCoreAsync` (re-add → `InvalidRequest`, mapped to `already_banned` in `GroupsAddMemberHandler`) and `ReviewInvitationAsync` (approval → `InvalidState`).
- **Protocol:** `groups.ban`, `groups.unban`, `groups.list_bans` requests; `groups.ban_result` (single response for ban/unban), `groups.list_bans_result`; `GroupEventTypes.MemberBanned` / `MemberUnbanned` system events published post-commit via `GroupEventPublisher`.
- **Server handlers:** `GroupBanHandler`, `GroupUnbanHandler`, `GroupsListBansHandler` (one message type each), registered in `ServerServiceConfig` (both DI lists).
- **Client transport:** `IChatTransport` + `TlsChatConnection`: `BanGroupMemberAsync`, `UnbanGroupMemberAsync`, `ListGroupBansAsync` (15 s correlated timeout); `groups.ban_result` and `groups.list_bans_result` added to the `ReceiveLoopAsync` pending-response whitelist (without these the responses fell through to `MessageReceived` and every ban call timed out).
- **WPF UI:** ban (no-entry) icon on eligible MEMBER rows in `GroupMembersWindow` (ADMIN viewer only, `AutomationId=GroupBanMemberIconButton`, Vietnamese confirm dialog), "Danh sách chặn" button (`AutomationId=GroupBanListButton`), and the new `GroupBanListWindow` (ban list with unban action, `BansChanged` notification back to the host window).

### Database repairs performed during this task (both `securechat_dev` and `securechat_test`)
- `group_bans.id` was created as plain `bigint NOT NULL` (probe INSERT failed with not-null violation). Fixed the migration file (`Npgsql:ValueGenerationStrategy` = IdentityAlwaysColumn) and applied `ALTER TABLE public.group_bans ALTER COLUMN id ADD GENERATED ALWAYS AS IDENTITY;` to BOTH existing databases so they match the corrected migration.
- `securechat_test` was missing the single-ADMIN partial unique index `ux_conversation_members_single_admin` (model has had it since commit `488d98e`, but no migration ever existed; dev had it manually). Created manually after cleaning duplicate-ADMIN / orphaned residue (conversations 24066, 24076, 7535, 7536; stale `m5t3fv` and `gbanfe7a` accounts with their dependent rows).

---

## 2. Changed files (31 files, one commit each)

| # | Commit | File |
|---|--------|------|
| 1 | `9a72fa7` | `src/Chat.Server.Infrastructure/Migrations/20261218130000_AddGroupBans.cs` |
| 2 | `6150a48` | `src/Chat.Server.Infrastructure/Migrations/20261218130000_AddGroupBans.Designer.cs` |
| 3 | `c008ca8` | `src/Chat.Server.Infrastructure/ChatDbContext.cs` |
| 4 | `492dcec` | `src/Chat.Server.Infrastructure/Migrations/ChatDbContextModelSnapshot.cs` |
| 5 | `f02cb90` | `src/Chat.Server.Core/IGroupRepository.cs` |
| 6 | `2e7ebc7` | `src/Chat.Server.Infrastructure/EfGroupRepository.cs` |
| 7 | `34a94ed` | `src/Chat.Server.Infrastructure/EfMessageRepository.cs` |
| 8 | `3d9f1a6` | `src/Chat.Protocol/Contracts.cs` |
| 9 | `ab8d94d` | `src/Chat.Protocol/MessageTypes.cs` |
| 10 | `dfc4e35` | `src/Chat.Server/Handlers/GroupBanHandler.cs` |
| 11 | `bcd9ecb` | `src/Chat.Server/Handlers/GroupUnbanHandler.cs` |
| 12 | `20cb72a` | `src/Chat.Server/Handlers/GroupsListBansHandler.cs` |
| 13 | `161a7e3` | `src/Chat.Server/ServerServiceConfig.cs` |
| 14 | `46e7cf4` | `src/Chat.Server/Handlers/GroupsAddMemberHandler.cs` |
| 15 | `a4477e1` | `src/Chat.Server/Handlers/GroupHistoryHandler.cs` |
| 16 | `1e5bd8e` | `src/Chat.Server/FileTransfer/AttachmentAuthorizationService.cs` |
| 17 | `2b105bb` | `src/Chat.Client.Core/IChatTransport.cs` |
| 18 | `e225686` | `src/Chat.Client.Infrastructure/TlsChatConnection.cs` |
| 19 | `1fed185` | `src/Chat.Client.Wpf/GroupMembersWindow.xaml` |
| 20 | `5b569dc` | `src/Chat.Client.Wpf/GroupMembersWindow.xaml.cs` |
| 21 | `7afed67` | `src/Chat.Client.Wpf/GroupBanListWindow.xaml` |
| 22 | `b55a1fe` | `src/Chat.Client.Wpf/GroupBanListWindow.xaml.cs` |
| 23 | `09077fb` | `Tests/IntegrationTests/Chat.Server.Tests/AttachmentTokenAuthorizationTests.cs` |
| 24 | `fb261dd` | `Tests/IntegrationTests/Chat.Server.Tests/GroupEventPublisherTests.cs` |
| 25 | `61bf826` | `Tests/IntegrationTests/Chat.Server.Tests/GroupSystemNotificationTests.cs` |
| 26 | `0dac597` | `Tests/IntegrationTests/Chat.Server.Tests/GroupMessageHandlerTests.cs` |
| 27 | `c3cfe6a` | `Tests/IntegrationTests/Chat.Server.Tests/GroupsCreateHandlerTests.cs` |
| 28 | `94eefc4` | `Tests/IntegrationTests/Chat.Server.Tests/Round3UiHandlerTests.cs` |
| 29 | `cf3c17e` | `Tests/UnitTests/Chat.Client.Tests/FakeChatTransport.cs` |
| 30 | `6f9d644` | `Tests/IntegrationTests/Chat.Server.Tests/GroupBanAndHistoryPolicyCTests.cs` |
| 31 | `82bf7e9` | `Tests/IntegrationTests/Chat.Server.Tests/GroupApprovalIntegrationTests.cs` |
| 32 | (this commit) | `AgentReport/GROUP_HISTORY_POLICY_C_AND_BAN.md` |

Every commit was staged explicitly (`git add <path>`), verified with `git diff --cached --name-only` to contain exactly ONE file, and committed with a short English imperative message. No push, no amend, no rebase.

---

## 3. Tests

New targeted suite `GroupBanAndHistoryPolicyCTests` (H01–H04 history policy C, B01–B20 ban), including:
- H-series: re-added member sees complete history (direct add AND invitation approval); first-time member semantics unchanged; inactive/banned users get no history.
- B-series: ADMIN-only ban/unban (`NotMember`/`NotAdmin`), self-ban and ADMIN-target rejection (`InvalidRequest`), already-banned rejection, banned user cannot be re-added (`already_banned`) or re-join via invitation approval, banned sender cannot send, banned user cannot read history or use attachments, unban restores add/join eligibility, ban list authorization and data privacy, concurrency under the group row lock.

### Commands and results (executed on the committed state, after all 31 commits)

| Suite | Command | Result |
|-------|---------|--------|
| Build | `dotnet build ChatApp.sln -c Debug --nologo` | **Build succeeded. 0 Error(s)** |
| Targeted | `$env:CHATAPP_TEST_DB='Host=localhost;Database=securechat_test;Username=postgres;Password=nhom9@123_abc'; dotnet test Tests\IntegrationTests\Chat.Server.Tests\Chat.Server.Tests.csproj -c Debug --no-build --nologo --filter "FullyQualifiedName~GroupBanAndHistoryPolicyCTests"` | **Passed: 24, Failed: 0** (24/24) |
| Full server | same command without the filter | **Passed: 1036, Failed: 0** (1036/1036) |
| Client unit | `dotnet test Tests\UnitTests\Chat.Client.Tests\Chat.Client.Tests.csproj -c Debug --no-build --nologo` | **Passed: 118, Failed: 0** (118/118) |
| Protocol unit | `dotnet test Tests\UnitTests\Chat.Protocol.Tests\Chat.Protocol.Test.csproj -c Debug --no-build --nologo` | **Passed: 56, Failed: 0** (56/56) |

Unit tests do not require PostgreSQL; only the integration suites use `securechat_test` via the `CHATAPP_TEST_DB` connection string. No production configuration, connection string or schema was modified to satisfy tests.

---

## 4. Remaining risks / disclosures

1. **GUI not manually verified.** The WPF ban icon, ban-list window and unban flow were implemented and compile, and the transport layer is covered by client unit tests (118/118), but no manual end-to-end GUI run was performed.
2. **Pre-existing uncommitted hunks co-committed in shared files.** The ban changes are interleaved in files that also carried earlier uncommitted work from previous tasks (single-ADMIN ownership transfer, username-privacy display names). Committing those files whole rode those hunks along:
   - `Contracts.cs`, `MessageTypes.cs`, `IChatTransport.cs`, `TlsChatConnection.cs`, `ServerServiceConfig.cs`, `IGroupRepository.cs`: `GroupsTransferAdminRequest` / `groups.transfer_admin` / `TransferGroupAdminAsync` / `GroupsTransferAdminHandler` registration (single-ADMIN ownership transfer), plus `UnsupportedOperation` status and `ActorDisplayName`/`TargetDisplayName` on `GroupEvent` (username privacy).
   - `GroupApprovalIntegrationTests.cs`: single-ADMIN rewrites of several approval/concurrency tests (hunks @@303, @@338, @@527, @@560, @@577, @@1048) in addition to the policy-C rejoin test update.
   - Test-fake files (commits 23, 26, 28, 29): pre-existing `TransferAdminAsync` fake methods ride along with the ban fake methods.
   - `EfGroupRepository.cs` and `ChatDbContext.cs` diffs were verified to contain ONLY this task's changes (no transfer-admin hunks).
3. **`group_bans.id` identity fixed via ALTER TABLE on both existing databases.** Fresh databases created from the corrected migration are fine; the two existing databases were repaired manually to match. Any other environment created before this fix needs the same `ALTER TABLE ... ADD GENERATED ALWAYS AS IDENTITY`.
4. **`ux_conversation_members_single_admin` has no migration.** The index exists in the model (since `488d98e`) and was created manually in both databases, but no EF migration file for it exists. A future migration should be generated to close this model/DB drift for fresh environments.
5. **Database residue cleanup was performed** in `securechat_test` (stale `m5t3fv`/`gbanfe7a` accounts with dependent rows, NULL-creator orphaned conversations 24066/24076, stale conversations 7535/7536) to satisfy schema invariants and the orphan checks in `MessagingSchemaIntegrationTests`.
6. **Deliberately left unstaged (pre-existing, unrelated to this task):** `ChatApp.sln`, `SearchWindow.xaml`, `EfUserProfileRepository.cs`, `GroupSetRoleHandler.cs`, `GroupSecurityVerificationTests.cs`, `GroupCreationIntegrationTests.cs`, `GroupManagementConcurrencyTests.cs`, `SingleAdminOwnershipTests.cs` (untracked), plus untracked diagnostics (`temp_*.sql`, `build_log.txt`, `server_console.log`, `CODEBASE_EXPORT.md`, `export-codebase.ps1`, `server-storage/`, `Tests/ManualDiagnostics/`, `AgentReport/DIAG_GROUP_CREATION_SIDEBAR_NAMING.md`, `AgentReport/GROUP_AUTHORIZATION_SECURITY_INVESTIGATION.md`) and all `bin/`/`obj/` output. These remain in the working tree untouched.
