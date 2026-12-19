# Report — Refresh group permissions after admin transfer

- **Branch:** `debug` (base: `58ed77b` "Add date separators report")
- **Scope:** WPF-only state and layout fix. No server, protocol, database, transfer-semantics or authorization changes.

## Changed files (one commit each)

| Commit | File |
|--------|------|
| `a9a0807` | `src/Chat.Client.Wpf/ConversationSidebar.xaml.cs` |
| `e785f24` | `src/Chat.Client.Wpf/ConversationView.xaml.cs` |

## 1. Stale-state cause found in code

The old admin's role stayed cached at **three** points:

1. **`ConversationView.RunManagementActionAsync`** — after a successful `groups.transfer_admin` ACK it only set `StatusText` and re-enabled the buttons. `_myRole` stayed `"ADMIN"` and `_sidebar.ShowGroupManagement(true, isAdmin: true)` was never re-called, so "Đổi Admin" / "Xóa nhóm" stayed enabled.
2. **The server deliberately excludes the actor from the `groups.event` push** (`GroupEventPublisher.cs` ~line 210: "The actor already got the management_result ACK — never a duplicate push"). So `ChatWindow`'s `groups.event` case → `Conversation.HandleGroupMembershipChanged("role_changed", ...)` never fired on the old admin's client, and `RefreshSidebarAsync()` was not triggered either. The stale ADMIN gating persisted until the user re-clicked the group in the sidebar (which re-ran `Configure` with a fresh `groups.list` role).
3. **`ConversationSidebar.ShowGroupManagement` gated by VISIBILITY, not `IsEnabled`** — a MEMBER simply had the controls hidden; there was no disabled-but-visible state, and `SetGroupManagementEnabled` (connection-level) could re-enable admin actions regardless of role.

Additionally, `HandleGroupMembershipChanged` blindly adopted the event's `NewRole` as the *receiving client's own* role — correct only for the event target; a third member receiving a `role_changed` event would wrongly adopt the target's role.

## 2. Fix

### Layout: one layout for ADMIN and MEMBER (`ConversationSidebar.xaml.cs`)
- `ShowGroupManagement(isGroup, isAdmin)` now keeps "Đổi Admin" and "Xóa nhóm" **visible in the same positions with the same labels, icons and dimensions** for both roles; the role gates `IsEnabled` only. PRIVATE conversations still never see the section.
- New composed enabled state: `_managementEnabled` (connection/double-submit flag) AND `_isAdminRole` (confirmed role). `ApplyManagementEnabledState()` recomputes: "Xem thành viên" / "Rời nhóm" need only the connection flag; "Đổi Admin" / "Xóa nhóm" need connection **and** confirmed ADMIN. A disabled WPF button cannot be activated by mouse or keyboard. The existing disabled visual style applies automatically.

### Role state: one authoritative, observable source (`ConversationView.xaml.cs`)
- **New `_roleConfirmed` flag** — `_myRole` is trusted only when it comes from an authoritative source. On `Configure` with an empty/missing role, the admin actions start **disabled** and stay disabled until the authoritative refresh confirms the role.
- **`RefreshMemberCountAsync` is now the authoritative reconciler**: the existing `groups.members` response carries `GroupMemberItem.Role` per member including the caller's own row. The caller's row is matched by **authenticated username** (never by display name or notification text). On a role change (or an unconfirmed role) the open sidebar is updated **in place** — no workspace recreation, no history/draft/attachment/scroll reset. Guarded by `conversationId` and the existing `_conversationToken` generation: an older response can never restore a stale ADMIN state or touch a different group. On refresh **failure**, an unconfirmed role keeps the admin actions disabled; a previously confirmed role is kept (server remains authoritative for any action attempt).
- **Transfer ACK path**: `RunManagementActionAsync` gained `demoteCallerOnSuccess`. On a successful transfer ACK the caller is demoted locally **immediately** (`_myRole = "MEMBER"`, admin actions disabled) — the ACK itself is authoritative because the server's atomic swap made the old admin a MEMBER — then the authoritative `groups.members` refresh reconciles. Both transfer call sites pass the flag (`TransferAdminButton_Click` and the sole-admin transfer-and-leave in `LeaveButton_Click`). On transfer **failure or cancellation** nothing changes — the previous role and enabled state are preserved (the demotion only runs on `result.Success`).
- **`HandleGroupMembershipChanged`** no longer infers the role from the event payload (the latent third-member bug is fixed). Any membership/role event now just triggers the authoritative `groups.members` refresh, which updates the open sidebar in place. The event's `NewRole` is ignored as a role source.
- All updates run on the WPF UI thread (the existing `Dispatcher`-marshaled `MessageReceived` path and the async continuations on the UI context).

### How both clients update
- **Old admin (actor):** transfer ACK → immediate local demotion + disabled admin actions → authoritative `groups.members` reconciliation confirms MEMBER. (The server never sends the actor a `groups.event`; none is needed.)
- **Successor / other members:** existing `groups.event` (`role_changed`) → `HandleGroupMembershipChanged` → authoritative `groups.members` refresh → the caller's own row resolves the real role (successor becomes ADMIN and gains enabled controls; third members keep MEMBER). No inference from notification text or display names.

### Not changed
- "Xem thành viên", "Rời nhóm" behavior, all confirmation dialogs, transfer semantics, server authorization, protocol, schema.

## 3. Build

```
dotnet build src/Chat.Client.Wpf/Chat.Client.Wpf.csproj -p:EnableWindowsTargeting=true --nologo -v q
```

First attempt: **MSB3027/MSB3021** — the output `Chat.Client.Wpf.exe` was locked by two running client instances (the user's test clients); not a compilation error. Verified compilation with a separate output directory:

```
dotnet build src/Chat.Client.Wpf/Chat.Client.Wpf.csproj -p:EnableWindowsTargeting=true --nologo -o obj\Debug\buildcheck
```

→ **Build succeeded. 0 Error(s)** (4 pre-existing CS8603 warnings in `TlsChatConnection.cs`, untouched by this change). Temp output dirs removed.

Build passed; GUI not verified.
