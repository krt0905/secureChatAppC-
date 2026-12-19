# M7-03 — System Event Timestamp

**Task**: Prefix system event messages in the conversation view with `HH:mm` (24-hour, two digits) using the event's actual creation timestamp.

**Status**: Implemented, WPF build 0 Errors. **GUI NOT VERIFIED** (manual user testing pending). Targeted unit tests were drafted but **discarded at user request** ("skip writing tests file") — see §5.

**Initial HEAD**: `4d56825` (milestone7)

---

## 1. Timestamp source

Every SYSTEM row already carries its stored creation timestamp in `ConversationLine.CreatedUtc` (UTC, exactly as the server returned it):

- **History paths** (initial load + older pagination, `BuildMessageLines`): `CreatedUtc = m.Created` — the persisted `messages` creation time.
- **Realtime path** (`HandleLiveMessage`): previously used `DateTimeOffset.Now` (receive time) — **fixed** in this task. The `private.received` / `groups.received` push payloads already carry `CreatedAtUtc` (`PrivateReceivedEvent.CreatedAtUtc` / `GroupReceivedEvent.CreatedAtUtc`); it is now read and passed through, so the live row stores the same persisted timestamp history will later return.
- **Own-sent path** (`HandleOwnSentMessage`): unchanged — SYSTEM rows never originate there.

No server, protocol, or database change was needed — the timestamp dependency already existed on the wire and in storage.

## 2. Timezone conversion and formatting

One shared computed property on `ConversationLine` — no per-event-type logic:

```csharp
public string SystemEventText =>
    $"{CreatedUtc.ToLocalTime().ToString("HH:mm")} {Text}";
```

- `DateTimeOffset.ToLocalTime()` — the SAME display-zone conversion the ordinary message bubble headers use.
- `"HH:mm"` — 24-hour, always two digits for hours and minutes.
- Computed at render time from the untouched stored `Text` → a refreshed, reloaded, or reconciled row can never accumulate a duplicate prefix (the stored text is never mutated).
- No `DateTime.Now`, no client receive time, no fabricated timestamps.

## 3. Changed files

| Commit | File | Change |
|---|---|---|
| `8967482` | `src/Chat.Client.Wpf/ConversationView.xaml.cs` | `ConversationLine.SystemEventText` computed property; `HandleLiveMessage` gains optional `createdAtUtc` parameter (push's persisted creation time) used for the row's `CreatedUtc`/`LocalDate` and headers instead of `DateTimeOffset.Now` |
| `76b9ab4` | `src/Chat.Client.Wpf/ConversationView.xaml` | SYSTEM-row template binds `SystemEventText` instead of raw `Text`; appearance untouched (centered, `#808080`, FontSize 12, SemiBold, Margin 4,2, MaxWidth 460, wrap) |
| `71c993e` | `src/Chat.Client.Wpf/ChatWindow.xaml.cs` | Both push call sites (`private.received`, `groups.received`) read `createdAtUtc` from the payload (new `ReadDateTimeOffset` helper) and pass it to `HandleLiveMessage` |
| *(this commit)* | `AgentReport/M7_03_SYSTEM_EVENT_TIMESTAMP.md` | Report |

## 4. Before / after

**Before** (SYSTEM template, ConversationView.xaml):

```xml
<TextBlock Text="{Binding Text}" HorizontalAlignment="Center" .../>
```

**After**:

```xml
<TextBlock Text="{Binding SystemEventText}" HorizontalAlignment="Center" .../>
```

**Before** (live push, ChatWindow.xaml.cs):

```csharp
Conversation.HandleLiveMessage(
    conversationId, messageId ?? 0,
    sender, text, messageType, senderDisplayName);
```

**After**:

```csharp
DateTimeOffset createdAtUtc =
    ReadDateTimeOffset(message.Payload, "createdAtUtc") ?? DateTimeOffset.Now;

Conversation.HandleLiveMessage(
    conversationId, messageId ?? 0,
    sender, text, messageType, senderDisplayName, createdAtUtc);
```

**Before** (live row time source, ConversationView.xaml.cs):

```csharp
string header = isSystem
    ? ""
    : isOwn
        ? DateTimeOffset.Now.ToString("HH:mm")
        : $"{ResolveDisplayName(senderDisplayName)} · {DateTimeOffset.Now:HH:mm}";
...
DateTimeOffset liveCreated = DateTimeOffset.Now;
```

**After**:

```csharp
string header = isSystem
    ? ""
    : isOwn
        ? createdAtUtc?.ToLocalTime().ToString("HH:mm")
            ?? DateTimeOffset.Now.ToString("HH:mm")
        : $"{ResolveDisplayName(senderDisplayName)} · {createdAtUtc?.ToLocalTime().ToString("HH:mm") ?? DateTimeOffset.Now.ToString("HH:mm")}";
...
DateTimeOffset liveCreated = createdAtUtc ?? DateTimeOffset.Now;
```

(The `?? DateTimeOffset.Now` fallback fires only if a payload ever lacks `createdAtUtc` — both current push types always carry it. It is a degraded receive-time fallback, never a fabricated event time.)

## 5. Targeted verification

**Unit tests: NOT RUN — discarded at user request.** A test file (`SystemEventTimestampTests.cs`, 8 tests covering T01–T05, T07, T08 over the real `ConversationLine` model) was drafted; the user instructed to skip the test file, so it was deleted and the test-project csproj change (net8.0-windows retarget + WPF reference it required) was reverted. No test code remains in the tree.

**Build** (the verification that ran):

```
dotnet build src/Chat.Client.Wpf/Chat.Client.Wpf.csproj -p:OutDir=...\wpfbuild9\ --nologo -v q
→ 0 Error(s), 5 Warning(s) (pre-existing CS8603/CS8625/CS8602, unrelated)
```

Built to a **temp OutDir** because running clients lock output DLLs. **The executable the user tests was NOT updated by this build** — close running clients and re-run `run-dev.ps1` to pick up M7-03.

**Manual GUI check list** (matrix T01–T08, for the user):

1. T01/T02 — system events show `HH:mm` prefix (e.g. `08:05 ima đã tạo nhóm`, `21:07 ...`), 24-hour, two digits.
2. T03 — old events (after history reload) show their original creation time.
3. T04 — a live system event shows the same format as history rows.
4. T05 — reopening/reloading a conversation never duplicates the prefix.
5. T06 — ordinary message bubble timestamps unchanged.
6. T07 — date separators ("Hôm nay"/"Hôm qua") unchanged.
7. T08 — system events remain centered, gray, and ineligible for selection/deletion/reactions.

## 6. Scope preservation

Unchanged: ordinary bubble timestamps, date separators, message ordering, recalled placeholders, selection indicators (M7-02), deletion behavior, reactions, emoji picker, composer UI, Light/Dark theme behavior, stored event text (database content untouched — prefix is presentation-only). System rows keep `IsSystem=true` and their real ids, so all existing eligibility rules still apply.

## 7. Remaining risks / notes

- No automated tests for this change (user's explicit instruction) — verification is build + manual GUI.
- User's uncommitted edits preserved and NOT staged: `ChatApp.sln`, `src/Chat.Client.Wpf/MainWindow.xaml`, `src/Chat.Protocol/EmojiCatalogData.cs`, `Tests/ManualDiagnostics/FullPickerCrashCheck/FullPickerCrashCheck.csproj`, `AgentReport/CODEBASE_EXPORT.md`, `CODEBASE_EXPORT.md`.
- No full regression. No merge, no push. M7-04 not started.
