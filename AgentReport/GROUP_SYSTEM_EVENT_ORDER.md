# GROUP SYSTEM EVENT ORDER — Task Report

## 1. Initial HEAD

`d08061a` ("Add group system notifications report") on branch `debug`.

## 2. Root Cause

Two client-side defects — NOT a database or server ordering problem:

1. **Duplicate render of every management event.** For each group event, an online member received TWO pushes: the ephemeral `groups.event` (rendered by `ChatWindow.RenderGroupEventNotification` → `ConversationView.HandleSystemNotification` with a synthetic negative id) AND the durable `groups.received` (rendered by `HandleLiveMessage` with the real message id). The two rows have different ids, so the message-id dedup never collapsed them, and their texts differed slightly ("đã chuyển quyền trưởng nhóm cho" vs "đã chuyển quyền Admin cho"). Interleaved duplicates made the history appear out of order.
2. **Out-of-order append on non-clearing reload.** `LoadHistoryAsync(older:false)` after an attachment upload does not clear the list; `MergeHistoryPage` blindly appended the fresh page. The ACTOR of a management event never receives live pushes (server excludes the actor), so the durable SYSTEM rows only appeared via this reload — appended BELOW newer live messages.

**Ground truth verified:** the database stores SYSTEM rows in correct chronological order (queried `securechat_dev`, conversation 34: Ids 2548→2558, `created_at` ascending), and the server keyset query returns pages oldest→newest (`OrderByDescending(Id).Take(limit+1).OrderBy(Id)`). The server was never at fault.

## 3. Files Changed

| File | Commit |
|---|---|
| `src/Chat.Client.Wpf/ChatWindow.xaml.cs` | `a92076f` |
| `src/Chat.Client.Wpf/ConversationView.xaml.cs` | `a0e6161` |

## 4. Ordering Strategy

- **Single render path**: the durable `groups.received` push (real message id) is the ONLY live render path for system events. The ephemeral `groups.event` push no longer renders a chat row (it still drives sidebar refresh + member-count/role re-gating). The now-unused `HandleSystemNotification` and `RenderGroupEventNotification` were removed. A server-side persistence failure degrades to "row appears on the next history reload" — same as any other persistence failure.
- **Stable ordering key**: message `Id` (the canonical server sequence — `Id` order equals `created_at` order because ids are identity-generated). `MergeHistoryPage` (non-older path) now walks back past lines with a larger id and inserts at the chronological position, so a non-clearing reload can no longer place older SYSTEM rows below newer messages. The older-page prepend path and the live append path were already correct and are unchanged.
- **Dedup preserved**: `_knownMessageIds` still guards every insertion; equal ids cannot be inserted twice.

## 5. Build Result

`dotnet build ChatApp.sln -c Debug --nologo` → **Build succeeded. 0 Error(s)**.

## 6. GUI Verification Status

**NOT VERIFIED.** Manual GUI testing is pending and will be performed by the user. No GUI-verified claims are made.

## 7. Final HEAD

`a0e6161` on branch `debug`.

## Remaining Risks

- If the server fails to persist a SYSTEM row, the event is invisible until the next history reload (previously the ephemeral push masked this; now the degradation is consistent with other persistence failures).
- The legacy `GroupChatWindow` (unused, no UI entry point) still renders `groups.received` rows with its own simpler logic; it was left untouched (out of scope).
- Unrelated working-tree changes (transfer-admin protocol/UI, privacy search changes, `ChatApp.sln`, etc.) remain unstaged, as required.
