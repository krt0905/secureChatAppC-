# M7-01 — Message Reactions — Task Report

**Milestone:** 7 · **Task:** M7-01 · **Branch:** `milestone7` · **Date:** 2026-12-19

## 1. Requirement

Implement message reactions per the M7-01 spec:

- Picker with exactly 👍 ❤️ 😂 😮 😢 😡.
- Explicit desired-state semantics: set or remove — the server never toggles on a retried request.
- One reaction per user per message; selecting a different emoji replaces; selecting the same emoji removes (UI interpretation; server receives the explicit remove).
- Summary below the message: emoji + count, consistent order, zero counts and empty summaries hidden, only the viewer's own reaction highlighted. No reactor list, no full picker.
- No reactions on date separators, system notifications, unsent messages, or inaccessible messages.
- Atomic add/replace/remove; concurrent requests from two sessions of the same account must not duplicate rows or inflate counts.
- Reuse visibility rules (group membership + bans, per-user history deletion, private restrictions); reject invalid/inaccessible without disclosure.
- History includes counts + viewer's own reaction, batched per page (not per message).
- Pushes only after commit, only to authorized viewers, shared counts separate from the viewer's selection.
- WPF in-place update on the UI thread, reconcile by stable message id, no double-count from ACK + push, stale updates guarded after a conversation switch, scroll/draft/separators preserved.
- New solicited result type verified in the `TlsChatConnection.ReceiveLoopAsync` whitelist; pushes kept outside the whitelist.

## 2. Schema decision — NO new migration

The spec's "add a non-destructive EF Core migration" clause is **not applicable**: the `message_reactions` table already exists (dormant since the M4 `AddMessagingAttachmentsReactions` migration) with exactly the required shape:

- Composite PK `(message_id, user_id)` — enforces ONE reaction per user per message at the database level.
- `emoji varchar(32) NOT NULL` + check constraint `CK_message_reactions_emoji_not_empty`.
- `created_at timestamptz DEFAULT NOW()`.
- Cascade FK to `messages`, Restrict FK to `accounts`, index `IX_message_reactions_user_id`.

`MessageReactionEntity` was already mapped in `ChatDbContext` (table `message_reactions`, schema `public`). Creating another migration would duplicate the table. This decision is recorded here per the task's documentation requirement.

## 3. Changed files (16 code files + this report)

| File | Change |
|---|---|
| `src/Chat.Protocol/MessageTypes.cs` | `messages.reaction_set`, `messages.reaction_result`, `messages.reaction_updated` |
| `src/Chat.Protocol/Contracts.cs` | `ReactionSetRequest`, `ReactionResult`, `ReactionCountItem`, `ReactionUpdatedEvent`, `ReactionStatus`; additive `ReactionCounts`/`MyReaction` on `PrivateMessageItem`/`GroupMessageItem` |
| `src/Chat.Server.Core/IMessageRepository.cs` | `SetReactionAsync`, `GetReactionSummariesAsync`, `ReactionSetStatus`, `ReactionSummary`, `ReactionCountEntry` |
| `src/Chat.Server.Infrastructure/EfMessageRepository.cs` | Transactional set/remove (FOR SHARE lock, membership + visibility checks, atomic upsert via `ON CONFLICT`, idempotent delete); batched summary query |
| `src/Chat.Server/Handlers/ReactionMessageHandler.cs` | NEW — validation, authorization, ACK with shared counts + caller's emoji, post-commit pushes |
| `src/Chat.Server/ServerServiceConfig.cs` | DI registration (both lists) |
| `src/Chat.Server/Handlers/PrivateHistoryHandler.cs` | Batched reaction summaries per history page |
| `src/Chat.Server/Handlers/GroupHistoryHandler.cs` | Batched reaction summaries per history page |
| `src/Chat.Client.Core/IChatTransport.cs` | `SetReactionAsync` |
| `src/Chat.Client.Infrastructure/TlsChatConnection.cs` | Transport method + `messages.reaction_result` whitelist entry (push type NOT whitelisted) |
| `src/Chat.Client.Wpf/ConversationView.xaml` | Reaction strip (chips) in the bubble template; collapsed when empty |
| `src/Chat.Client.Wpf/ConversationView.xaml.cs` | Chip model, right-click 6-emoji picker, explicit set/remove, in-place summary application by message id, staleness guards |
| `src/Chat.Client.Wpf/ChatWindow.xaml.cs` | `messages.reaction_updated` routing guarded by active conversation id + mode |
| `Tests/IntegrationTests/Chat.Server.Tests/Fakes.cs` | Fake reaction simulation (viewer-aware summaries) |
| `Tests/IntegrationTests/Chat.Server.Tests/ReactionMessageHandlerTests.cs` | NEW — 16 handler tests |
| `Tests/UnitTests/Chat.Client.Tests/FakeChatTransport.cs` | Fake reaction simulation |

## 4. Implementation summary

### Server

- **Authorization (repository, inside one transaction):** FOR SHARE lock on the live conversation row → ACTIVE membership check → message must be live, belong to THAT conversation, and not be a SYSTEM row → visible-range enforcement (per-user hide boundary for both types; GROUP `history_access_from` boundary). COMMIT is the linearization point. Outcomes map to generic codes (`conversation_not_found`, `not_member`, `message_not_found`) — no disclosure of why a target is inaccessible.
- **Atomicity:** set/replace uses `INSERT … ON CONFLICT (message_id, user_id) DO UPDATE` — two concurrent sessions of the same account serialize on the composite PK; exactly one row survives; counts cannot inflate. Remove is an idempotent `ExecuteDelete`.
- **Desired-state semantics:** the handler validates the emoji against the approved 6-emoji set (`invalid_request` otherwise) and passes the explicit desired state through; the repository never toggles. A retried identical request produces the same row state.
- **ACK:** shared counts (identical for every viewer) + the CALLER's own emoji. A post-commit summary-read failure degrades to an empty summary — the operation is never failed after the commit.
- **Pushes:** `messages.reaction_updated` sent only AFTER the commit. PRIVATE: the other participant's session. GROUP: every online ACTIVE member except the actor, inside `WithDeliveryGateAsync` (same ordering as the group send path). Each recipient's payload carries the SHARED counts and THAT recipient's own emoji (resolved per viewer) — never the actor's selection. The actor is excluded (their ACK already updated their UI) → no double-count from ACK + push. Delivery failures are logged, never fail the operation.
- **History:** both history handlers do ONE batched `GetReactionSummariesAsync` call per page (never per message); a failure degrades to no summaries.

### Client

- `messages.reaction_result` added to the `ReceiveLoopAsync` solicited whitelist (RequestId correlation via `_pendingProfile`); `messages.reaction_updated` deliberately NOT whitelisted → reaches `MessageReceived`.
- WPF: right-click on a message row opens the compact 6-emoji picker (the viewer's current emoji shows "(bỏ)" = remove). Clicking a chip in the strip toggles with explicit semantics. Summaries apply in place by stable message id (`with { }` line replacement — no re-order, no scroll jump, separators untouched). Push handling in `ChatWindow` is guarded by `_activeConversationId` + `_activeIsGroup`, so stale updates after a conversation switch are dropped. Date separators and SYSTEM rows never offer reactions.
- Strip visibility: hidden when a message carries no reactions; only count > 0 emojis shown in canonical order; only the viewer's own chip is highlighted.

## 5. Build evidence

| Command | Result |
|---|---|
| `dotnet build src/Chat.Server/Chat.Server.csproj -c Debug` | 0 Errors |
| `dotnet build src/Chat.Client.Wpf/Chat.Client.Wpf.csproj -c Debug -o obj\Debug\buildcheck` | 0 Errors (temp output dir; the running WPF app locks the normal bin dir) |
| `dotnet build Tests/IntegrationTests/Chat.Server.Tests/Chat.Server.Tests.csproj -c Debug` | 0 Errors |

Note: the full-solution build fails only with MSB3027 file locks from the currently RUNNING `Chat.Client.Wpf` process (PID 13560) — a pre-existing environmental condition, not a compile error. All projects compile cleanly individually.

## 6. Test evidence

| Command | Result |
|---|---|
| `dotnet test Tests/IntegrationTests/Chat.Server.Tests/Chat.Server.Tests.csproj -c Debug --filter "FullyQualifiedName~ReactionMessageHandlerTests"` | **Passed: 16, Failed: 0** |
| `$env:CHATAPP_TEST_DB='Host=localhost;Database=securechat_test;Username=postgres;Password=nhom9@123_abc'; dotnet test …Chat.Server.Tests.csproj -c Debug` | **Passed: 1052, Failed: 0** (full suite incl. DB integration) |
| `dotnet test Tests/UnitTests/Chat.Client.Tests/Chat.Client.Tests.csproj -c Debug` | **Passed: 118, Failed: 0** |
| `dotnet test Tests/UnitTests/Chat.Protocol.Tests/Chat.Protocol.Test.csproj -c Debug` | **Passed: 56, Failed: 0** |

Handler test coverage: unauthorized, invalid payload, emoji outside the approved set, unknown caller, conversation-not-found / not-member / message-not-found mapping, repository failure → unavailable, ACK shape (shared counts + own emoji), explicit remove (null emoji reaches the repository), private push with per-recipient own emoji, group push to other active members excluding the actor, offline viewer (no push, ACK still succeeds), summary-read failure (ACK still succeeds), RequestId echo, dispatcher routing.

## 7. Commits (one file per commit)

| Commit | File |
|---|---|
| `702c20b` | `src/Chat.Protocol/MessageTypes.cs` |
| `3b75b93` | `src/Chat.Protocol/Contracts.cs` |
| `8205c9b` | `src/Chat.Server.Core/IMessageRepository.cs` |
| `8e29c81` | `src/Chat.Server.Infrastructure/EfMessageRepository.cs` |
| `e028329` | `src/Chat.Server/Handlers/ReactionMessageHandler.cs` |
| `b35b716` | `src/Chat.Server/ServerServiceConfig.cs` |
| `021b930` | `src/Chat.Server/Handlers/PrivateHistoryHandler.cs` |
| `79928c2` | `src/Chat.Server/Handlers/GroupHistoryHandler.cs` |
| `8419a5a` | `src/Chat.Client.Core/IChatTransport.cs` |
| `692de0b` | `src/Chat.Client.Infrastructure/TlsChatConnection.cs` |
| `ac17f51` | `src/Chat.Client.Wpf/ConversationView.xaml` |
| `a4bbd36` | `src/Chat.Client.Wpf/ConversationView.xaml.cs` |
| `cd0f3e0` | `src/Chat.Client.Wpf/ChatWindow.xaml.cs` |
| `ad8b1de` | `Tests/IntegrationTests/Chat.Server.Tests/Fakes.cs` |
| `55c0675` | `Tests/IntegrationTests/Chat.Server.Tests/ReactionMessageHandlerTests.cs` |
| `7217e10` | `Tests/UnitTests/Chat.Client.Tests/FakeChatTransport.cs` |
| *(this report)* | `AgentReport/M7_01_MESSAGE_REACTIONS.md` |

## 8. Branch state

- `milestone7` @ `7217e10` (checked out; fast-forwarded from `59cf748` with the 16 M7-01 commits).
- **Note on the `debug` ref:** the commits were created while `debug` was checked out (the session's working branch), so `debug` also points at `7217e10`. The frozen milestone-6 content is untouched — `debug` simply advanced with the new work, identical to `milestone7`. No history rewrite occurred; if you want `debug` pinned back to `59cf748`, say so and I will move it with your approval.

## 9. Remaining risks

1. **GUI not verified** — the WPF reaction picker/strip/push rendering has NOT been manually tested (per session convention, the user tests the GUI). The XAML bindings (`ReactionChips`, `ReactionStripVisibility`, `ToggleReactionCommand`) compile but are unverified at runtime.
2. **Concurrent-session upsert** is guaranteed by the composite PK + `ON CONFLICT`, but the concurrency scenario was verified by design review, not by a live two-session DB test (the handler tests cover the single-session semantics; the PK constraint itself is covered by the pre-existing `MessagingSchemaIntegrationTests`).
3. **Per-recipient push emoji lookup** adds one summary query per online recipient for groups — acceptable at this scale (≤ 50 members), noted for future batching.
4. **Pre-existing environmental noise (not touched):** untracked junk files (`build_log.txt`, `temp_*.sql`, `server_console.log`, `server-storage/`, `Tests/ManualDiagnostics/`, `export-codebase.ps1`, `AgentReport/CODEBASE_EXPORT.md`) remain unstaged/untracked as required.
