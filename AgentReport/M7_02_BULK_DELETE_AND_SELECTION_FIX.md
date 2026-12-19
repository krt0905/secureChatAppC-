# M7-02 — Bulk Deletion SQL Fix and Selection Indicator Semantics Fix

**Task**: Two defects — (P0) server bulk "delete for me" SQL parameter-generation failure; (P1) selection indicator Visibility/IsChecked semantics.

**Status**: Both fixed, targeted tests green, builds 0 Errors. **GUI NOT VERIFIED** (user reported the bulk-delete fix works in their manual run; indicator semantics change needs re-test).

---

## 1. P0: Bulk deletion SQL — investigation

**File**: `src/Chat.Server.Infrastructure/EfMessageRepository.cs`, method `DeleteMessagesForMeAsync` (raw-SQL "for me" branch inside the explicit transaction).

**Defective construction** (before):

```csharp
var idParams = ids.Select((id, i) =>
    (Placeholder: FormattableString.Invariant($"{{{i}}}"), Value: id)).ToList();
var idPlaceholders = string.Join(", ", idParams.Select(p => p.Placeholder));

var sql = FormattableStringFactory.Create($@"
    INSERT INTO message_deletions (message_id, user_id, deleted_at)
    SELECT m.""Id"", {{0}}, {{1}}
    FROM messages m
    WHERE m.""Id"" IN ({idPlaceholders})
    ON CONFLICT (message_id, user_id) DO NOTHING",
    new object[2] { accountId, now }
        .Concat(idParams.Select(p => (object)p.Value))
        .ToArray());
```

**Root cause**: the format string contains `{0}`/`{1}` (accountId, now) **and** `{0}..{n-1}` from `idPlaceholders` — the same placeholder indexes are reused. In the user's four-message case the interpolated string became `IN ({0}, {1}, {2}, {3})`, so PostgreSQL bound:

- `@p0` = accountId (Int64) → treated as a message id
- `@p1` = now (DateTime) → treated as a message id → **`42883: operator does not exist: bigint = timestamp with time zone`**
- `@p2..@p5` = the real message ids — never referenced in the SQL text

This matches the user's captured EF SQL log exactly (`IN (@p0, @p1, @p2, @p3)` with `@p0=Int64, @p1=DateTime`).

**Exception capture**: reproduced via the isolated integration test `SQL03_DeleteForMe_FourMessages_TheUserFailureCase_Succeeds` against the pre-fix construction during development; SqlState **42883** (operator does not exist: bigint = timestamp with time zone). No sensitive data logging was enabled. (A separate transient `42703: column "recalled_at" does not exist` appeared only because the test database `securechat_test` was missing the M7-02 migration — resolved by applying `20261219185419_AddMessageRecalledAt` additively via `dotnet ef database update`; no reset.)

**Corrected construction** (after) — typed `bigint[]` + `= ANY(...)`:

```csharp
await context.Database.ExecuteSqlAsync($@"
    INSERT INTO message_deletions (message_id, user_id, deleted_at)
    SELECT m.""Id"", {accountId}, {now}
    FROM messages m
    WHERE m.""Id"" = ANY({ids.ToArray()})
    ON CONFLICT (message_id, user_id) DO NOTHING",
    cancellationToken);
```

- `ids.ToArray()` is a `long[]` → Npgsql binds one typed `bigint[]` parameter; EF generates distinct, correctly-typed parameters for `accountId` (bigint) and `now` (timestamptz).
- No placeholder-index arithmetic, no string concatenation of values.
- **Preserved**: authenticated actor resolution, conversation membership checks, message visibility authorization, batch validation, atomic transaction (single `CommitAsync` after the insert), idempotency (`ON CONFLICT DO NOTHING`), realtime notifications after commit — all untouched.
- **Delete for Everyone (recall) path checked**: it uses EF LINQ (`ids.Contains(...)`) which EF Core parameterizes correctly — no defect there. No unrelated deletion functionality redesigned.

## 2. P0: PostgreSQL integration tests (real DB, not InMemory)

**File**: `Tests/IntegrationTests/Chat.Server.Tests/MessageDeletionSqlIntegrationTests.cs` — executes the actual `EfMessageRepository` SQL against PostgreSQL (`securechat_test` via `CHATAPP_TEST_DB`), inspects persisted rows after each operation.

| Test | Scenario | Result |
|---|---|---|
| SQL01 | Delete for me, one message → one row | PASS |
| SQL02 | Delete for me, two messages → two rows | PASS |
| SQL03 | **Four messages (the user's exact failure case)** → succeeds, 4 rows | PASS |
| SQL04 | Mixed message owners → all hidden for caller only | PASS |
| SQL05 | Duplicate message IDs → single row per (message, user) pair | PASS |
| SQL06 | Repeating an authorized deletion → idempotent, no duplicate rows | PASS |
| SQL07 | Invalid/inaccessible target → whole batch rejected atomically, zero rows | PASS |
| SQL08 | Only requested IDs receive deletion records | PASS |
| SQL09 | Other users retain access after caller hides | PASS |
| SQL10 | Bulk Delete for Everyone, all own messages → recalled | PASS |
| SQL11 | Mixed-owner recall batch → rejected atomically | PASS |
| SQL12 | **Actor-id collision**: unrelated message whose Id equals the actor's account id is NOT hidden | PASS |

**12/12 PASS** (`dotnet test --filter FullyQualifiedName~MessageDeletionSqlIntegrationTests` → `Passed! 12, Failed: 0`). SQL03 specifically demonstrates the user's four-message failure now succeeds; SQL12 proves the old `@p0`-as-message-id bug class cannot recur.

## 3. P1: Selection indicator semantics

**Approved behavior** (no longer an open design decision): circle visible for every eligible row while in selection mode; dot only when selected; deselect clears the dot but keeps the circle; exit collapses everything.

**`src/Chat.Client.Wpf/ConversationView.xaml.cs`** (commit `97f8ba0`):

- `ConversationLine` gains a second init-only mirror: `public bool IsSelectionIndicatorVisible { get; init; }`.
- `RefreshSelectionVisuals()` now computes two INDEPENDENT mirrors per row:

```csharp
bool eligible = _selectionMode &&
    !row.IsDateSeparator && !row.IsSystem &&
    !row.IsRecalled && row.Id > 0;

bool indicatorVisible = eligible;                                   // A ∧ B
bool selected = eligible && _selectedMessageIds.Contains(row.Id);   // A ∧ B ∧ C

if (row.IsSelectionIndicatorVisible != indicatorVisible ||
    row.IsSelected != selected)
{
    _messages[i] = row with
    {
        IsSelectionIndicatorVisible = indicatorVisible,
        IsSelected = selected,
    };
}
```

- Reuses the existing `_selectionMode` flag and `_selectedMessageIds` set — no new selection-mode flag, no new selected-message collection. Lines are replaced (never mutated) so WPF re-renders; newly loaded history and incoming live messages get both mirrors on their next `RefreshSelectionVisuals()` pass.

**`src/Chat.Client.Wpf/ConversationView.xaml`** (commit `9c263e7`):

- `CheckBox.Visibility` DataTrigger now binds **`IsSelectionIndicatorVisible`** (no longer `IsSelected`).
- `CheckBox.IsChecked` stays OneWay-bound to `IsSelected`.
- DP-precedence correction preserved: default `Collapsed` lives in a `Style.Setter` (not a local attribute), overridden by the `StyleTrigger` — no conflicting local Visibility value.

## 4. P1: Corrected diagnostic

**`Tests/ManualDiagnostics/PickerScrollBarLayoutCheck/IndicatorVisibilityCheck.cs`** (commit `8db974a`) — rewritten. The previous version wrongly accepted `Deselected | Collapsed | False` as PASS; that state is a spec failure.

The corrected diagnostic exercises the **real `ConversationView.ConversationLine`** model (from `Chat.Client.Wpf`, via the production eligibility rule) through real state transitions, hosted in a CheckBox with the production Style shape, asserting with `DependencyPropertyHelper.GetValueSource`:

| State | Visibility | Source | IsChecked | Result |
|---|---|---|---|---|
| Normal mode | Collapsed | Style setter | False | PASS |
| Selection, unchecked | Visible | **StyleTrigger** | False | PASS |
| Selection, checked | Visible | StyleTrigger | True | PASS |
| After deselection | **Visible** | StyleTrigger | **False** | PASS |
| Exit selection mode | Collapsed | Style setter | False | PASS |
| Ineligible row (Id=0 / separator / SYSTEM / recalled) | Collapsed | — | False | PASS |

**21/21 checks PASS** (`dotnet run --project Tests/ManualDiagnostics/PickerScrollBarLayoutCheck`).

## 5. Builds

```
dotnet build src/Chat.Client.Wpf/Chat.Client.Wpf.csproj -p:OutDir=...\wpfbuild8\ → 0 Error(s), 5 Warning(s) (pre-existing CS8603)
Server project built as part of the test run (testhost compiled from current sources) → 0 Errors
```

WPF built to a **temp OutDir** because running clients lock output DLLs. **The executable the user tests was NOT updated by this build** — close running clients and re-run `run-dev.ps1` to pick up the P1 indicator change. (The P0 server fix was already in the binary the user manually tested successfully.)

## 6. Commits (one file per commit)

| Commit | File |
|---|---|
| `14636d5` | `src/Chat.Server.Infrastructure/EfMessageRepository.cs` |
| `0eb17a0` | `Tests/IntegrationTests/Chat.Server.Tests/MessageDeletionSqlIntegrationTests.cs` |
| `97f8ba0` | `src/Chat.Client.Wpf/ConversationView.xaml.cs` |
| `9c263e7` | `src/Chat.Client.Wpf/ConversationView.xaml` |
| `8db974a` | `Tests/ManualDiagnostics/PickerScrollBarLayoutCheck/IndicatorVisibilityCheck.cs` |
| *(this commit)* | `AgentReport/M7_02_BULK_DELETE_AND_SELECTION_FIX.md` |

## 7. GUI verification status

**NOT VERIFIED by the agent.** The user manually confirmed the bulk-delete fix works in their running client ("I try to run the new code and it's fixed"). The P1 indicator semantics change (circle persists after deselect) has NOT been GUI-tested. Manual check list:

1. Enter selection mode → every eligible message shows an empty circle.
2. Click a message → blue dot fills; counter matches selection.
3. Click again → dot clears, **circle stays visible**.
4. Exit selection mode → all circles collapse.
5. Bulk delete 4+ messages → succeeds (already user-confirmed).

## 8. Remaining risks / notes

- Test DB `securechat_test` was missing the M7-02 `recalled_at` migration; applied additively (`dotnet ef database update`, no reset). Dev DB already had it.
- Pre-existing unrelated failures unchanged: `CatalogReaction_SkinToneVariant_IsAccepted`, `SkinToneVariants_AreDistinctReactions` (user's catalog edit removed skin tones).
- User's uncommitted edits preserved and NOT staged: `ChatApp.sln`, `src/Chat.Client.Wpf/MainWindow.xaml`, `src/Chat.Protocol/EmojiCatalogData.cs`, `Tests/ManualDiagnostics/FullPickerCrashCheck/FullPickerCrashCheck.csproj`, `AgentReport/CODEBASE_EXPORT.md`, `CODEBASE_EXPORT.md`.
- Only targeted tests run per task §4 — no full regression. No merge, no push, no DB reset, M7-03 not started.
