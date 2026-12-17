# GROUP SYSTEM NOTIFICATIONS — Task Report

## 1. Requirement IDs

- **GROUP SYSTEM NOTIFICATIONS** (approved decision): durable, consistent group system notifications with a distinct visual style.
- Related rules: RULE 15 (DisplayName-only rendering — login usernames never user-visible), RULE 1 (single-ADMIN ownership model context for transfer events).

## 2. Existing-Code Touchpoints

- `src/Chat.Server/Handlers/GroupEventPublisher.cs` — ephemeral `groups.event` push (M6-T3, O3).
- `src/Chat.Server/Handlers/GroupsAddMemberHandler.cs`, `GroupLeaveHandler.cs`, `GroupRemoveMemberHandler.cs`, `GroupReviewInvitationHandler.cs` — management handlers that emit events.
- `src/Chat.Server.Infrastructure/EfMessageRepository.cs` / `src/Chat.Server.Core/IMessageRepository.cs` — message persistence.
- `src/Chat.Server.Infrastructure/Migrations/` — EF Core migrations + model snapshot.
- `src/Chat.Client.Wpf/ConversationView.xaml(.cs)` — conversation rendering.
- `src/Chat.Server.Infrastructure/EfGroupRepository.cs` — group list previews.

## 3. Initial State

- Branch: `debug`, initial HEAD: `746b892` ("Add group chat UI redesign report").
- Build green; server test suite at 1011/1012 (one pre-existing failure, see §11).

## 4. Persistence Changes

- **New migration** `20261218120000_AddSystemMessageType` (+ Designer): widens check constraint `CK_messages_message_type` to `message_type IN ('TEXT', 'ATTACHMENT', 'SYSTEM')`. **Applied to `securechat_dev`** via `dotnet ef database update` (output: "Applying migration '20261218120000_AddSystemMessageType'. Done.").
- `ChatDbContext.cs` + `ChatDbContextModelSnapshot.cs`: constraint updated to include `'SYSTEM'`; doc comments updated.
- `IMessageRepository.SaveGroupSystemMessageAsync(conversationId, senderAccountId, operationId, text)`: new contract method.
- `EfMessageRepository.SaveGroupSystemMessageAsync`: own transaction; FOR SHARE lock on the live GROUP row (`type='GROUP' AND deleted_at IS NULL`); idempotency probe on `(sender_account_id, operation_id)`; inserts `MessageType = "SYSTEM"` with the actor's account id as `sender_account_id` (column NOT NULL) and the formatted Vietnamese text as content; unique-violation race re-reads the original row; rollback → Failed on error. NO membership check — the caller is a management handler post-commit.
- `EfGroupRepository.ListActiveGroupsAsync`: `LastMessagePreview` subquery now filters `msg.MessageType != "SYSTEM"` so formatted system text never leaks into sidebar previews.

## 5. Realtime Delivery Changes

- `GroupEventPublisher` ctor gained `IMessageRepository` + `ILogger<GroupEventPublisher>`; `PublishAsync` gained trailing params `long actorAccountId = 0, string systemText = ""`.
- Before the delivery gate: when `systemText` is non-empty and `actorAccountId > 0`, the publisher derives a deterministic `operationId` (`DeriveSystemOperationId`: SHA-256 of `$"group-system:{conversationId}:{eventType}:{actorAccountId}:{targetUsername}"`, first 16 bytes → Guid) and persists the SYSTEM row via `SaveGroupSystemMessageAsync` inside try/catch (`InvalidOperationException`/`DbException` → LogWarning; delivery continues).
- Inside the gate: legacy `groups.event` push (unchanged) + NEW `groups.received` push carrying `GroupReceivedEvent(systemMessageId, conversationId, groupName, actorAccountId, actorUsername, systemText, systemCreatedAt, MessageType: "SYSTEM", SenderDisplayName: actorDisplayName)` to each online member except the actor.
- `MessageHandlerBase.ResolveDisplayName`: shared fallback → `"Người dùng"` when a display name is empty (RULE 15).
- Management handlers pass `actorAccountId` + `systemText` on Success:
  - `GroupsAddMemberHandler`: `"{actor} đã thêm {target} vào nhóm"`.
  - `GroupLeaveHandler`: `"{actor} đã rời nhóm"`.
  - `GroupRemoveMemberHandler`: `"{actor} đã xóa {target} khỏi nhóm"`.
  - `GroupsTransferAdminHandler`: `"{actor} đã chuyển quyền Admin cho {target}"`.
  - `GroupReviewInvitationHandler`: member_added format on approval; gained `IUserProfileRepository` to resolve display names (target resolved via `_accounts.FindByUsernameAsync` — `GroupInvitationDetail` has no TargetUserId).

## 6. WPF Rendering Changes

- `ConversationView.xaml.cs`: `ConversationLine` gained `IsSystem`. `MergeHistoryPage` / `HandleLiveMessage`: `isSystem = m.Type == "SYSTEM"`; `isOwn = !isSystem && ...`; empty header for SYSTEM. `HandleSystemNotification` (fallback path) sets `IsSystem = true` with a negative synthetic id. `BuildGalleryLines`: SYSTEM rows never become gallery lines.
- `ConversationView.xaml`: item template wrapped in a `ContentControl` whose Style has a `DataTrigger` on `IsSystem=True` swapping the template to a plain centered `TextBlock` (`HorizontalAlignment="Center"`, `Foreground="#808080"`, `FontSize="12"`, `FontWeight="SemiBold"`, `MaxWidth="460"`) — no bubble border, no avatar, no header, no attachment card.

## 7. Files Changed (22)

| # | File | Commit |
|---|------|--------|
| 1 | `src/Chat.Server.Infrastructure/Migrations/20261218120000_AddSystemMessageType.cs` (new) | `e68c70f` |
| 2 | `src/Chat.Server.Infrastructure/Migrations/20261218120000_AddSystemMessageType.Designer.cs` (new) | `1e18456` |
| 3 | `src/Chat.Server.Infrastructure/Migrations/ChatDbContextModelSnapshot.cs` | `6152366` |
| 4 | `src/Chat.Server.Infrastructure/ChatDbContext.cs` | `488d98e` |
| 5 | `src/Chat.Server.Core/IMessageRepository.cs` | `64a5929` |
| 6 | `src/Chat.Server.Infrastructure/EfMessageRepository.cs` | `9603527` |
| 7 | `src/Chat.Server/Handlers/MessageHandlerBase.cs` | `76c3de7` |
| 8 | `src/Chat.Server/Handlers/GroupEventPublisher.cs` | `7c61af1` |
| 9 | `src/Chat.Server/Handlers/GroupsAddMemberHandler.cs` | `dc86f88` |
| 10 | `src/Chat.Server/Handlers/GroupLeaveHandler.cs` | `a765000` |
| 11 | `src/Chat.Server/Handlers/GroupRemoveMemberHandler.cs` | `31f9caf` |
| 12 | `src/Chat.Server/Handlers/GroupsTransferAdminHandler.cs` (new file — never previously committed; verified via `git log --all --diff-filter=A`, pickaxe `-S`/`-G` all returned 0) | `e5a4a3c` |
| 13 | `src/Chat.Server/Handlers/GroupReviewInvitationHandler.cs` | `1c8bb6b` |
| 14 | `src/Chat.Server.Infrastructure/EfGroupRepository.cs` | `c4e42ee` |
| 15 | `src/Chat.Client.Wpf/ConversationView.xaml` | `b44363f` |
| 16 | `src/Chat.Client.Wpf/ConversationView.xaml.cs` | `61bce07` |
| 17 | `Tests/IntegrationTests/Chat.Server.Tests/Fakes.cs` | `f358312` |
| 18 | `Tests/IntegrationTests/Chat.Server.Tests/GroupEventPublisherTests.cs` | `b88b691` |
| 19 | `Tests/IntegrationTests/Chat.Server.Tests/GroupApprovalHandlerTests.cs` | `063e28d` |
| 20 | `Tests/IntegrationTests/Chat.Server.Tests/GroupsCreateHandlerTests.cs` | `dc8b90b` |
| 21 | `Tests/IntegrationTests/Chat.Server.Tests/Round4GroupUiHandlerTests.cs` | `f90f7a1` |
| 22 | `Tests/IntegrationTests/Chat.Server.Tests/GroupSystemNotificationTests.cs` (new) | `fac8ddf` |

Final HEAD: `fac8ddf` on branch `debug`.

## 8. Implementation Notes

- Design decision: handler post-commit insert via `IMessageRepository` keeps `IGroupRepository` untouched (5 existing test fakes unaffected); handlers only insert on the Success outcome.
- `GuidUtility` did not exist → self-contained SHA-256-based `DeriveSystemOperationId` in the publisher.
- Test project does not reference `Chat.Client.Wpf` → N13–N15 rewritten as server-side MessageType contract tests (`GroupReceivedEvent`/`PrivateMessageRow` carry `"SYSTEM"`); WPF rendering verified by code review only.

## 9. Build Results

- Command: `dotnet build ChatApp.sln -c Debug --nologo`
- Result: **Build succeeded. 10 Warning(s) 0 Error(s)**.
- Migration applied to `securechat_dev` (see §4).

## 10. Test Results

- New suite `GroupSystemNotificationTests` (N01–N15): **15/15 Passed**.
- Full server suite (`Tests/IntegrationTests/Chat.Server.Tests`, env `CHATAPP_TEST_DB` set): **Failed: 1, Passed: 1011, Skipped: 0, Total: 1012** — the single failure is pre-existing (see §11).
- `Chat.Client.Tests`: **118/118 Passed**.
- `Chat.Protocol.Test`: **56/56 Passed**.

## 11. GUI Verification Status

**NOT VERIFIED.** Manual GUI testing is pending and will be performed by the user. No GUI-verified claims are made in this report.

## 12. Remaining Risks

1. **Pre-existing failure** `Review_ConcurrentApproveVsReject_ExactlyOneWins` (23505 duplicate key `ux_conversation_members_single_admin`) — verified pre-existing via `git stash push -- <file>` + test + `git stash pop` (fails identically on committed code); unrelated to this task.
2. `GroupsTransferAdminHandler.cs` was committed as a NEW file (it had never been committed despite existing in the working tree); its single-admin transfer logic is now under version control for the first time.
3. SYSTEM rows are excluded from group list previews but still count toward unread counters (unread-count queries were not modified).
4. If the SYSTEM persist fails, delivery continues with only the ephemeral push — the notification is then not durable (logged as a warning, by design).
5. Unrelated working-tree changes were deliberately left unstaged (transfer-admin protocol/UI work, username-privacy search changes, `ChatApp.sln` diagnostics projects, `SearchWindow.xaml` layout, manual diagnostics artifacts, temp SQL files, logs).
