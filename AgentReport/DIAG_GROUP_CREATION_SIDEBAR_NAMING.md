# Diagnostic Report — Group creation & sidebar naming (reproduce-only)

- **Branch / HEAD**: `debug` @ `7648eb3`
- **Working tree**: 2 pre-existing modified files from the previous approved task (left untouched, uncommitted): `src/Chat.Client.Wpf/SearchWindow.xaml`, `src/Chat.Server.Infrastructure/EfUserProfileRepository.cs`. No files were changed by this diagnostic.
- **Environment**: local dev (`securechat_dev` PostgreSQL on localhost:5432, read-only `psql` queries only). Dev server was **not running** during diagnosis (port 5000 closed; no `Chat.Server`/`Chat.Client.Wpf` processes).
- **Test group**: **none could be created** — see GUI blocker below. Existing group **32** (name `g`, creator `ima`, role ADMIN) was inspected read-only; it was not renamed or deleted.

---

## 1. GUI reproduction status: NOT VERIFIED (blocker)

- The dev server was not running (`Test-NetConnection 127.0.0.1:5000` → False; only an unrelated csdevkit dotnet process alive). `run-dev.ps1` launches the server and two WPF clients in **separate interactive windows**; no GUI-automation harness exists in the repo.
- Signing in as `ima` requires the account password. No local secret mechanism for it is available to this session, and embedding it in a script/command line/log is forbidden by the task. Per instructions I report the blocker instead of guessing or bypassing authentication.
- Therefore stages 1 (UI field text), 5 (dialog → `OpenCreatedGroupAsync` handoff), 6/7 (live sidebar observation) could not be captured for a **new** attempt. Stages 2–4 were verified by source inspection + read-only DB lookup of the **existing** attempt that produced group 32.

---

## 2. End-to-end correlation (source + DB evidence)

| # | Stage | Finding | Status |
|---|---|---|---|
| 1 | WPF field text at click | Not captured (GUI blocker). Submit handler reads `GroupNameBox.Text.Trim()` (`GroupCreationWindow.xaml.cs` → `CreateGroupAsync`) | NOT VERIFIED |
| 2 | Name serialized in `groups.create` | `new Contracts.GroupsCreateRequest(name, members)` — `name` is the trimmed field text, passed verbatim (`TlsChatConnection.CreateGroupWithMembersAsync` L471-483). No client-side rewrite | PROVEN (code) |
| 3 | Name received/persisted | `GroupsCreateHandler` → `GroupRules.NormalizeName(request.Name)` (trim + length 1..100 + no control chars — **no rewriting**), then `CreateGroupSafeAsync/CreateGroupWithMembersSafeAsync(creator.Id, normalized, …)`. DB read-only: conversation **32**, type GROUP, name **`g`**, created `2026-12-17 10:15:07.101804+07`; `ima` (account 4) is ADMIN, joined_at identical to conversation creation | PROVEN |
| 4 | Create response | `SendResult(..., group.ConversationId, group.Name, creator.Id)` — the ACK **does** carry the canonical persisted name (`GroupsCreateHandler` L235-238). Client stores only `CreatedConversationId` (`GroupCreationWindow.xaml.cs`: `CreatedConversationId = result.ConversationId;`) — **the ACK name is discarded** | PROVEN |
| 5 | Dialog → `OpenCreatedGroupAsync` | `ChatWindow.CreateGroupButton_Click`: only `window.CreatedConversationId` is consumed → `OpenCreatedGroupAsync(createdId)`. No name crosses this boundary | PROVEN |
| 6 | First `groups.list` after ACK | `OpenCreatedGroupAsync` bumps `_sidebarRefreshGeneration`, awaits `LoadFriendsAsync` then `LoadGroupsAsync`; `LoadGroupsAsync` maps `g.GroupName` → `GroupEntry.Name` verbatim (no prefix). Server `GroupsListHandler` → `EfGroupRepository.ListActiveGroupsAsync` projects `Conversation.Name` verbatim | PROVEN (code); live response NOT VERIFIED |
| 7 | Sidebar collection & render | `GroupsList.ItemsSource = _groups` (constructor, once). Row template binds `{Binding DisplayName}` where `GroupEntry.DisplayName => Name` — **no StringFormat, no `Nhóm:` prefix in the sidebar** (`ChatWindow.xaml` L336-345) | PROVEN (code); live render NOT VERIFIED |

### The `i` vs `g` mismatch

- DB PROVEN: group 32's persisted name is `g`; **no group named `i` exists anywhere in `conversations`** (recent groups: 32=`g`, 31=`d`, 30=`h`, 29=`h`, 28=`hf`, …). Group 31 was created 10:08, group 32 at 10:15 — two distinct attempts ~7 min apart.
- The server has **no code path** that alters the name between request and persistence (`NormalizeName` only trims/validates; the repository inserts `normalized` as-is). So a server-side `i`→`g` rewrite within one request is **not possible in the current code**.
- Conclusion: the mismatch was **NOT reproduced within one request**. The evidence is consistent with **two different attempts** (31=`d`, 32=`g`) or the field containing `g` at submit time; which one is **NOT VERIFIED** (no UI capture, no server log — the server logs to its console window only, which was not running).

---

## 3. First failure per symptom

### Symptom A — row shows `Nhóm: i` (prefix)

- **First failing stage**: not the sidebar row — the **workspace/chat header title**.
- **Exact locations** (`src/Chat.Client.Wpf/ChatWindow.xaml.cs`):
  - `OpenCreatedGroupAsync` (~L425): `ShowConversation(entry.ConversationId, …, $"Nhóm: {entry.Name}", groupName: entry.Name);`
  - `GroupsList_Click` (~L791): same `$"Nhóm: {entry.Name}"` title.
- The sidebar row itself renders `{Binding DisplayName}` with no formatter (`ChatWindow.xaml` L341-345), so the row text is exactly the stored name (`i` would render as `i`).
- **PROVEN**: `Nhóm:` is prepended by the title string interpolation in the two `ShowConversation` call sites — a separate path from the sidebar row.

### Symptom B — `Nhóm: Nhóm mới` (placeholder name)

- **First failing stage**: `OpenCreatedGroupAsync` merge branch (`ChatWindow.xaml.cs` ~L414-421):

```csharp
GroupEntry? entry = _groups.FirstOrDefault(
    g => g.ConversationId == conversationId);
if (entry is null)
{
    entry = new GroupEntry(conversationId, "Nhóm mới", "ADMIN");
    _groups.Insert(0, entry);
    GroupsStatusText.Text = "Đã tạo nhóm. Danh sách sẽ cập nhật đầy đủ ở lần tải sau.";
}
ShowConversation(entry.ConversationId, …, $"Nhóm: {entry.Name}", …);
```

- This branch runs when the first `groups.list` response (after `LoadFriendsAsync` + `LoadGroupsAsync` complete) does not contain the ACK'd id, **or** when `LoadGroupsAsync`'s response is discarded by the generation guard because a concurrent refresh (`MembersChanged`, `MessageReceived`, `groups.received` — all fire-and-forget `RefreshSidebarAsync`) bumped `_sidebarRefreshGeneration` in between. In both cases the placeholder `Nhóm mới` is inserted and opened as `Nhóm: Nhóm mới`; a later successful refresh replaces it with the authoritative name (matching the user's "later refresh fixed it" experience).
- **PROVEN** that this is the only source of the literal `Nhóm mới` (grep: no other occurrence in the client; the server never inserts such a name). Whether it ran in the user's specific attempt: **NOT VERIFIED** (no live capture).
- Root contributor: the create ACK **does** carry the saved name (`result.GroupName`), but `GroupCreationWindow` exposes only `CreatedConversationId`, so `OpenCreatedGroupAsync` must rely on `groups.list` for the name.

### Symptom C — delayed/missing row

- The sidebar collection `_groups` is bound once in the constructor; `LoadGroupsAsync` rebuilds it only when `generation == _sidebarRefreshGeneration`. A stale (older-generation) response is discarded entirely — correct anti-clobber behavior, but it means `OpenCreatedGroupAsync` can end with an empty/unrefreshed `_groups` and fall into the `Nhóm mới` merge. **HYPOTHESIS** (consistent with code; not observed live).

### `Nhóm mới` vs `Nhóm:` — separate paths?

- **Yes, PROVEN**: `Nhóm mới` comes from the client merge placeholder in `OpenCreatedGroupAsync`; `Nhóm:` comes from the title interpolation in `ShowConversation` call sites. They combine into `Nhóm: Nhóm mới` only when the merge branch runs.

---

## 4. Smallest candidate fixes (NOT implemented)

| Issue | Smallest fix | Files | Risks |
|---|---|---|---|
| `Nhóm:` prefix on the workspace title | Remove the `$"Nhóm: …"` interpolation in `OpenCreatedGroupAsync` and `GroupsList_Click` (pass `entry.Name` directly), or keep prefix only if the header design requires it | `src/Chat.Client.Wpf/ChatWindow.xaml.cs` (2 call sites) | Cosmetic only; verify no other code parses the title |
| `Nhóm mới` placeholder | Expose the ACK name from the dialog (e.g. `public string? CreatedGroupName { get; private set; }` set from `result.GroupName`), pass it into `OpenCreatedGroupAsync(createdId, createdName)` and use it for the merged `GroupEntry` instead of `"Nhóm mới"` | `src/Chat.Client.Wpf/GroupCreationWindow.xaml.cs`, `src/Chat.Client.Wpf/ChatWindow.xaml.cs` | None functional; the follow-up `groups.list` still replaces the merged row with the authoritative name |
| Stale-generation discard hiding the new row | Optional: after the guard discards in `OpenCreatedGroupAsync`, re-run a single `LoadGroupsAsync` with a fresh generation (no Task.Delay/retry loop) | `src/Chat.Client.Wpf/ChatWindow.xaml.cs` | Slight extra request; keep the existing generation guard semantics |
| `i` vs `g` mismatch | No code fix — server path is verbatim. If it recurs, add temporary request/response logging around `groups.create` to capture the wire name per attempt | none (or logging only) | — |

---

## 5. Verification status

- Source-level findings: PROVEN (file/method excerpts above).
- Live WPF behavior (stages 1, 5, 6, 7 for a new `i` attempt): **NOT VERIFIED** — blocker: dev server not running + no GUI automation + no safe password input for `ima`.
- Database evidence (group 32 = `g`, ima ADMIN, no group named `i`): PROVEN via read-only `psql` against `securechat_dev`. No data was modified; no SQL inserts were used.

No code, schema, or data changes were made. Stopping here for review.
