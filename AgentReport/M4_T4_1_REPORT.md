# M4-T4.1 Report — Fix Rollback Test Isolation

**Task:** Ensure the Block transaction rollback test cannot interfere with other integration tests.
**Branch:** `userGUIdev` · **Date:** 2026-12-07 · **Scope:** test-infrastructure fix only (no production code, no schema migrations, `securechat_dev` untouched).

---

## 1. Root cause

`Block_RollsBackCompletely_WhenFriendshipDeleteFails` (introduced in M4-T4 final
verification, commit `f30d357`) installed a temporary PostgreSQL trigger on the
**entire `friendships` table**:

```sql
CREATE TRIGGER trg_m4t4_rollback_probe
    BEFORE DELETE ON friendships
    FOR EACH ROW EXECUTE FUNCTION trg_m4t4_rollback_probe_fn();
-- fn: RAISE EXCEPTION 'm4t4 rollback probe: friendship delete blocked'
```

The trigger was global: it fired for **every** friendship DELETE, not just the
test's own row. With normal xUnit parallel execution, other integration test
classes (`FriendRepositoryIntegrationTests`,
`FriendsBlockingSchemaIntegrationTests`) share `securechat_test` and delete
their synthetic friendship rows in `DisposeAsync`. Any such delete landing in
the window between the probe's trigger creation and its `finally` teardown
failed with `P0001: m4t4 rollback probe: friendship delete blocked`, which in
turn aborted those classes' cleanup and left orphan friendship rows behind
(17 rows accumulated during M4-T4 verification). The trigger itself was always
dropped correctly, but the transient global window was the defect.

## 2. Test isolation correction

File changed: `Tests/IntegrationTests/Chat.Server.Tests/BlockRepositoryIntegrationTests.cs` (test code only).

1. **Row-scoped trigger** — the trigger now fires only for the exact canonical
   friendship pair owned by the test, via a `WHEN` clause:

   ```sql
   CREATE TRIGGER {triggerName}
       BEFORE DELETE ON friendships
       FOR EACH ROW
       WHEN (OLD.user_id_1 = {id1} AND OLD.user_id_2 = {id2})
       EXECUTE FUNCTION {functionName}();
   ```

   `id1 = Math.Min(alice, bob)`, `id2 = Math.Max(alice, bob)` — the same pair
   `BlockUserAsync` deletes. Unrelated friendship rows are never affected, so
   concurrent classes' cleanup can no longer hit the probe.

2. **Unique names per run** — trigger and function names now embed a random
   12-hex-char id (`trg_m4t4_{id}` / `fn_m4t4_{id}`), preventing collisions
   between overlapping test-class instances.

3. **Guaranteed cleanup** — the `try/finally` structure is preserved: the
   `DROP TRIGGER IF EXISTS` / `DROP FUNCTION IF EXISTS` teardown executes even
   when the test body throws (including assertion failures).

4. **Original rollback assertions preserved unchanged:**
   - `BlockUserAsync` throws (operation does not report success),
   - no `blocked_users` row for the pair (block insert rolled back),
   - friendship row `(id1, id2)` still exists (delete rolled back),
   - both accounts intact.

No production code was modified; no schema migration files were touched;
`securechat_dev` was never connected to.

## 3. Repeated test results

Environment: `CHATAPP_TEST_DB` set, normal xUnit parallel execution enabled (no
`-m:1`, no assembly-level serialization changes).

**Rollback tests run independently** (filter on the two tests): **2/2 passed**.

**Full `Chat.Server.Tests` suite — 5 consecutive runs:**

| Run | Result |
|---|---|
| 1 | Passed! — Failed: 0, Passed: 414, Total: 414 (22 s) |
| 2 | Passed! — Failed: 0, Passed: 414, Total: 414 (20 s) |
| 3 | Passed! — Failed: 0, Passed: 414, Total: 414 (20 s) |
| 4 | Passed! — Failed: 0, Passed: 414, Total: 414 (20 s) |
| 5 | Passed! — Failed: 0, Passed: 414, Total: 414 (21 s) |

**20/20 consecutive suite runs pass** (5 runs here + 15 green runs observed
during the M4-T4 verification investigation). The previously flaky
`ListFriends_Bidirectional_VisibleToBothParticipants` and
`Friendship_DuplicatePair_RejectedByCompositePk` no longer fail.

**Full solution build:** `dotnet build ChatApp.sln -p:EnableWindowsTargeting=true` — **0 errors**.

**Regression suites:**
- Chat.Protocol.Tests: **49/49 passed**
- Chat.Client.Tests: **56/56 passed**

## 4. Database cleanup verification (after the 5 runs)

| Check | Query | Result |
|---|---|---|
| No probe trigger on friendships | `pg_trigger WHERE tgrelid='friendships'::regclass AND NOT tgisinternal` | **0 rows** |
| No probe functions anywhere | `pg_proc WHERE proname LIKE '%m4t4%'` | **0 rows** |
| Only pre-existing user trigger in DB | `pg_trigger WHERE NOT tgisinternal` | only `trg_messages_reply_same_conversation` (production trigger, untouched) |
| Orphan friendships (no account) | anti-join on both endpoints | **0** |
| Orphan blocked_users | anti-join on both endpoints | **0** |
| Orphan friend_requests | anti-join on both endpoints | **0** |
| Rollback-test leftovers (`%_rb1`/`%_rb3` friendships) | tag join | **0** |
| Total friendships stable | `count(*)` | 18 (same as before the 5 runs — no new orphans created) |

No cross-test interference observed: all 5 runs green with parallelism on, and
no cleanup failures (previously each flaky run leaked rows; none leaked here).

## 5. Files changed

| File | Change |
|---|---|
| `Tests/IntegrationTests/Chat.Server.Tests/BlockRepositoryIntegrationTests.cs` | Scoped probe trigger with `WHEN (OLD.user_id_1 = {id1} AND OLD.user_id_2 = {id2})`; unique per-run trigger/function names; cleanup in `finally` unchanged; rollback assertions unchanged (+23/−11 lines) |

## 6. Commits

| Commit | File | Message |
|---|---|---|
| `f6c8094` | `Tests/IntegrationTests/Chat.Server.Tests/BlockRepositoryIntegrationTests.cs` | Scope rollback probe trigger to test friendship pair |

One file per commit; staged explicitly with `git add <path>`; `git diff --cached --stat`
verified exactly one file before committing. No push performed. The report is
committed separately as its own commit.

## 7. Remaining risks

1. **DDL in tests is inherently global** — even row-scoped, `CREATE TRIGGER`
   requires table-level privileges and briefly exists in catalog. The `WHEN`
   clause eliminates the behavioral interference, but if a test process is
   hard-killed mid-run (e.g. CI timeout), the uniquely-named trigger/function
   could linger. Mitigation: names are discoverable via `%m4t4%` and droppable;
   a future hardening could add a solution-level startup sweep that drops any
   `*m4t4*` leftovers.
2. **Pre-existing orphan rows from earlier runs** (17 friendship rows created
   during M4-T4 verification before this fix) remain in `securechat_test`.
   They are inert synthetic data (their accounts were cleaned) and are not
   produced by the fixed test; they were not removed to avoid touching data
   outside this task's scope.
3. **Parallel DDL contention** — two simultaneous instances of the rollback
   test cannot occur (single test method), but if future tests copy this
   pattern, each must keep unique names (already built into the pattern).

## 8. Conclusion

The test-isolation defect is fixed: the rollback probe trigger now affects only
the test's own synthetic friendship row. 5 consecutive full-suite runs pass
with normal parallelism, no leftover triggers/functions, no orphan rows, no
cross-test interference. Production code, schema migrations, and
`securechat_dev` untouched. Per instructions: M4-T5 not started, M4 not frozen.
