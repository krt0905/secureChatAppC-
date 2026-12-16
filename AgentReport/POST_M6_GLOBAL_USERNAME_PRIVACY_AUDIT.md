# Global Username Privacy Audit & UI Fix — Report

- **Task**: P0 username-privacy audit of ALL user-facing WPF surfaces + fix of every confirmed other-user username disclosure (Part A: FriendRequestsWindow; Part B: full audit).
- **Branch**: `debug`
- **Initial HEAD**: `f0bbc2e` (clean tree)
- **Final HEAD**: `f0c7518`
- **Date**: 2026-12-17

---

## 1. Requirement IDs and security rule

Security rule (approved product policy): **"LOGIN USERNAME IS PRIVATE … DISPLAY: DisplayName … DO NOT DISPLAY: Username, NormalizedUsername, LoginName."** Presentation must never fall back to the username — the neutral fallback is **"Người dùng"**. The username remains the internal identity/routing key (isOwn comparison, `otherUsername` routing, RequestId addressing, auth) — those usages were deliberately **not** changed.

Occurrence classification used during the audit:
- **A** internal identity/routing — allowed, kept
- **B** authentication — allowed, kept
- **C** DB persistence — allowed, kept
- **D** protocol contract — additive display-name fields added (wire-compatible)
- **E** user-facing presentation — **all confirmed exposures fixed**
- **F** logging — unchanged (server-side logs are not user-facing)

---

## 2. Part A — FriendRequestsWindow root cause and fix

**Root cause**: `FriendRequestsWindow.xaml` bound BOTH `{Binding SenderUsername}` (primary, bold) and `{Binding SenderDisplayName}` (secondary) in the received template, and the same pair plus a duplicate hardcoded "Đang chờ" label in the sent template. `RespondAsync` interpolated `row.SenderUsername` into three status messages.

**Fix (client-side only — `FriendsRequestItem` already carries `SenderDisplayName`)**:
- `FriendRequestsWindow.xaml`: received template shows a single `{Binding DisplayLabel}`; sent template shows `{Binding DisplayLabel}` + exactly one status label (`{Binding StatusText}`); the duplicate hardcoded "Đang chờ" TextBlock was removed (PR04).
- `FriendRequestsWindow.xaml.cs`: added `RequestRow.DisplayLabel` (DisplayName trimmed, neutral "Người dùng" fallback, never username); status messages now use DisplayLabel or neutral text ("Đang chấp nhận lời mời...", "Đã chấp nhận. Bạn và {DisplayLabel} giờ là bạn bè.", "Đã từ chối lời mời."); `RequestId` addressing unchanged (PR05/PR06 still correct).

---

## 3. Part B — Full audit table

| Component | Username exposed before? | Fix applied? | DisplayName used? | Verification result |
|---|---|---|---|---|
| FriendRequestsWindow (received + sent rows, statuses) | YES (primary label + status strings) | YES | YES (DisplayLabel) | Build + code review; GUI NOT VERIFIED |
| ConversationListWindow (row label, avatar initial) | YES (OtherUsername primary; Initial from username) | YES | YES (DisplayLabel primary; Initial from DisplayName) | Build + code review; GUI NOT VERIFIED |
| ConversationView (bubble headers, history, gallery, live pushes) | YES (`{m.Sender} · time` headers) | YES | YES (SenderDisplayName, neutral fallback) | Build + code review; GUI NOT VERIFIED |
| ChatWindow (push handlers) | YES (passed raw username to view) | YES | YES (reads `senderDisplayName`, passes through) | Build + code review; GUI NOT VERIFIED |
| GroupChatWindow (live push label, history label) | YES (`{m.SenderUsername}:`) | YES | YES (ResolveDisplayName) | Build + code review; GUI NOT VERIFIED |
| PrivateChatWindow (live push label, history label, block confirm/status) | YES (labels + "Bạn có chắc muốn chặn {username}?" / "Đã chặn {username}.") | YES | YES (labels); block strings neutralized ("người dùng này") | Build + code review; GUI NOT VERIFIED |
| GroupApprovalsWindow (InvitedText/InviterText, review statuses) | YES (both usernames) | YES | YES (InvitedDisplayName/InviterDisplayName, neutral fallback) | Build + code review; GUI NOT VERIFIED |
| GroupInvitationsWindow (InviterText) | YES (inviter username) | YES | YES (InviterDisplayName, neutral fallback) | Build + code review; GUI NOT VERIFIED |
| ChatWindow own header "Đăng nhập: {username}" | Own username only | NO (allowed, R7.2-02 approved) | n/a | Compliant |
| SearchWindow | NO (DisplayLabel since R7.2-02) | NO | YES | Compliant |
| FriendListWindow | NO (DisplayLabel) | NO | YES | Compliant |
| GroupCreationWindow | NO (DisplayLabel) | NO | YES | Compliant |
| AddGroupMemberWindow | NO (neutral fallback) | NO | YES | Compliant |
| GroupMembersWindow | NO (presence-only DetailLine, Initial from DisplayName) | NO | YES | Compliant |
| BlockedListWindow | NO (DisplayLabel) | NO | YES | Compliant |
| ProfileWindow | Own profile only (allowed) | NO | YES | Compliant |
| ConversationSidebar tooltips | NO (FileName/Url/static) | NO | n/a | Compliant |
| XAML username bindings (global grep) | 3 hits → all fixed | YES | YES | grep clean after fix |

---

## 4. API-level findings (protocol contracts carrying Username)

| Contract | Username field | DisplayName added? | AccountId available? | Omission-safe? |
|---|---|---|---|---|
| `FriendsRequestItem` | SenderUsername | already had SenderDisplayName | no | Username kept for routing; client renders DisplayName only |
| `UsersSearchItem` | Username | n/a (already handled client-side R7.2-02) | no | Client renders DisplayLabel |
| `FriendsListItem` | Username | already had DisplayName | no | Client renders DisplayLabel |
| `ConversationListItem` | OtherUsername | already had OtherDisplayName | yes | Client renders DisplayLabel; username used for routing |
| `GroupMemberItem` | Username | already had DisplayName | yes | Client renders DisplayName |
| `PrivateMessageItem` | SenderUsername | **YES — added `SenderDisplayName` (default "")** | yes | Username kept for isOwn routing |
| `GroupMessageItem` | SenderUsername | **YES — added `SenderDisplayName` (default "")** | yes | Username kept for isOwn routing |
| `PrivateReceivedEvent` | SenderUsername | **YES — added `SenderDisplayName` (default "")** | yes | Username kept for isOwn routing |
| `GroupReceivedEvent` | SenderUsername | **YES — added `SenderDisplayName` (default "")** | yes | Username kept for isOwn routing |
| `GroupInvitationItem` | InviterUsername | **YES — added `InviterDisplayName` (default "")** | no | Username kept for InvitationId addressing |
| `GroupApprovalItem` | InvitedUsername, InviterUsername | **YES — added `InvitedDisplayName`, `InviterDisplayName` (default "")** | no | Usernames kept for InvitationId addressing |
| `UsersProfileResult` | Username | n/a (ProfileWindow hides for non-owners) | yes | Compliant |

**Design decision**: additive optional JSON fields with defaults are wire-compatible — legacy payloads without the new fields deserialize with an empty display name (covered by 7 new protocol tests). The server resolves display names from `user_profiles` (left joins / profile lookups); a missing profile or transient read failure degrades to an empty display name and the client falls back to "Người dùng" — delivery is never blocked by the lookup. **Full API-level confidentiality is NOT claimed**: the username fields remain on the wire because they are the stable identity/routing key (isOwn, addressing); the presentation layer no longer renders them.

---

## 5. Server-side changes

- `EfMessageRepository.GetPrivateHistoryAsync` / `GetGroupHistoryAsync`: GroupJoin to `UserProfiles` resolves `SenderDisplayName` into `PrivateMessageRow` (new field, default "").
- `EfGroupRepository.ListIncomingInvitationsAsync` / `ListPendingApprovalsAsync`: correlated `UserProfiles` subqueries resolve `InviterDisplayName` / `InvitedDisplayName` into the summary records.
- `PrivateMessageHandler` / `GroupSendMessageHandler`: inject `IUserProfileRepository`, resolve the sender's display name (failure-tolerant) and include it in `private.received` / `groups.received` pushes.
- `AttachmentTransferServer`: optional `IUserProfileRepository` dependency (test seam preserved via `CreateForTests`), `ResolveDisplayNameAsync` helper, display name included in both attachment push events.
- `PrivateHistoryHandler` / `GroupHistoryHandler` / `GroupListInvitationsHandler` / `GroupListApprovalsHandler`: flow the new fields into the wire items.

---

## 6. Client-side changes

- `FriendRequestsWindow` (XAML + code-behind): DisplayLabel, single status label, neutral statuses.
- `ConversationListWindow` (XAML + code-behind): DisplayName primary, Initial from DisplayName, DisplayLabel property; `OtherUsername` kept for `OpenConversation` routing.
- `ConversationView`: history/gallery/live-push sender labels use `ResolveDisplayName(SenderDisplayName)`; `isOwn` still compares `SenderUsername` (routing only); local `ResolveDisplayName` helper (neutral fallback).
- `ChatWindow`: push handlers read `senderDisplayName` and pass it to `HandleLiveMessage`.
- `GroupChatWindow` / `PrivateChatWindow`: push + history labels use display names; PrivateChatWindow block confirm/status strings neutralized.
- `GroupApprovalsWindow` / `GroupInvitationsWindow`: row texts and review statuses use display names with neutral fallback.

---

## 7. Tests

**New targeted tests**:
- `Tests/UnitTests/Chat.Protocol.Tests/TypedContractTests.cs` — 7 wire-compatibility tests: legacy payloads without display-name fields deserialize with empty display names (PrivateMessageItem, GroupMessageItem, PrivateReceivedEvent, GroupInvitationItem) and new payloads round-trip display names (PrivateMessageItem, GroupReceivedEvent, GroupApprovalItem).
- `Tests/IntegrationTests/Chat.Server.Tests/PrivateMessageHandlerTests.cs` — `History_FlowsSenderDisplayNameIntoItems` (repository display name flows into wire items; username preserved) and `Send_OnlineRecipient_PushCarriesSenderDisplayName` (push carries resolved display name).

**Test DI fixes** (send handlers now depend on `IUserProfileRepository`): registered `FakeUserProfileRepository` in `GroupManagementConcurrencyTests`, `GroupMessageHandlerTests`, `GroupRuleIsolationTests`, `PrivateMessageHandlerTests`.

**Full regression (run once, final)**:

| Suite | Command | Result |
|---|---|---|
| Protocol | `dotnet test Tests/UnitTests/Chat.Protocol.Tests/Chat.Protocol.Test.csproj` | **Passed — 56/56** (49 + 7 new) |
| Client | `dotnet test Tests/UnitTests/Chat.Client.Tests/Chat.Client.Tests.csproj` | **Passed — 109/109** |
| Server integration | `$env:CHATAPP_TEST_DB='Host=localhost;Port=5432;Database=securechat_test;…'; dotnet test Tests/IntegrationTests/Chat.Server.Tests/Chat.Server.Tests.csproj` | **Passed — 977/977** (975 + 2 new) |
| WPF build | `dotnet build src/Chat.Client.Wpf/Chat.Client.Wpf.csproj -p:EnableWindowsTargeting=true` | **0 errors, 0 warnings** |

**GUI status: NOT VERIFIED** — the WPF client was not exercised end-to-end in this session; all verification is build + automated tests + source-level review.

---

## 8. Commits (one file per commit, in order)

| Commit | File |
|---|---|
| `439d5c1` | `src/Chat.Protocol/Contracts.cs` |
| `2568d6d` | `src/Chat.Server.Core/IMessageRepository.cs` |
| `844f5f9` | `src/Chat.Server.Core/Groups/IGroupInvitationRepository.cs` |
| `ff9acda` | `src/Chat.Server.Infrastructure/EfMessageRepository.cs` |
| `39b888b` | `src/Chat.Server.Infrastructure/EfGroupRepository.cs` |
| `dda0fe1` | `src/Chat.Server/Handlers/PrivateHistoryHandler.cs` |
| `b26bd12` | `src/Chat.Server/Handlers/GroupHistoryHandler.cs` |
| `fa09604` | `src/Chat.Server/Handlers/PrivateMessageHandler.cs` |
| `de99873` | `src/Chat.Server/Handlers/GroupSendMessageHandler.cs` |
| `418f443` | `src/Chat.Server/Handlers/GroupListInvitationsHandler.cs` |
| `c2d70ea` | `src/Chat.Server/Handlers/GroupListApprovalsHandler.cs` |
| `c7f62ee` | `src/Chat.Server/FileTransfer/AttachmentTransferServer.cs` |
| `64a96f7` | `src/Chat.Client.Wpf/FriendRequestsWindow.xaml` |
| `6964984` | `src/Chat.Client.Wpf/FriendRequestsWindow.xaml.cs` |
| `20ee1b8` | `src/Chat.Client.Wpf/ConversationListWindow.xaml` |
| `2160431` | `src/Chat.Client.Wpf/ConversationListWindow.xaml.cs` |
| `ed9706b` | `src/Chat.Client.Wpf/ChatWindow.xaml.cs` |
| `9c7a134` | `src/Chat.Client.Wpf/ConversationView.xaml.cs` |
| `0cdc29e` | `src/Chat.Client.Wpf/GroupChatWindow.xaml.cs` |
| `d7420c3` | `src/Chat.Client.Wpf/PrivateChatWindow.xaml.cs` |
| `fd046ff` | `src/Chat.Client.Wpf/GroupApprovalsWindow.xaml.cs` |
| `32ae8c2` | `src/Chat.Client.Wpf/GroupInvitationsWindow.xaml.cs` |
| `9436e70` | `Tests/UnitTests/Chat.Protocol.Tests/TypedContractTests.cs` |
| `a0fb8eb` | `Tests/IntegrationTests/Chat.Server.Tests/PrivateMessageHandlerTests.cs` |
| `f629031` | `Tests/IntegrationTests/Chat.Server.Tests/GroupManagementConcurrencyTests.cs` |
| `7142620` | `Tests/IntegrationTests/Chat.Server.Tests/GroupMessageHandlerTests.cs` |
| `f0c7518` | `Tests/IntegrationTests/Chat.Server.Tests/GroupRuleIsolationTests.cs` |

Nothing was pushed. Untracked permanent files (`build_log.txt`, `CODEBASE_EXPORT.md`, `export-codebase.ps1`, `server-storage/`) were left out of all commits.

---

## 9. Remaining risks

1. **Usernames remain on the wire** (by design, for identity/routing). A malicious client could read other users' login usernames from protocol payloads. Full API-level confidentiality would require an identity-migration (AccountId-addressed presentation contracts) — deliberately NOT attempted to avoid breaking chat (per task guidance).
2. **GUI NOT VERIFIED** — the WPF app was not run; visual verification of the new labels is pending.
3. `DisplayName` is not unique — it is used for presentation only, never as a key (verified: all addressing still uses RequestId / InvitationId / ConversationId / username routing).
4. Old clients (pre-change) ignore the new fields; new clients talking to an old server get empty display names and show "Người dùng" — acceptable degraded presentation, no functional break.
