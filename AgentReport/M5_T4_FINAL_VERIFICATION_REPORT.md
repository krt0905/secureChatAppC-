# M5-T4 Final Verification Report — Group Messaging E2E

**Milestone:** M5 — Task T4 (Group Messaging, P0 GROUP-02)
**Verification type:** End-to-end with real WPF clients, real Chat.Server, real PostgreSQL
**Date:** 2026-12-08
**Branch:** `userGUIdev` (HEAD at start: `31cf77c` "Add M5-T4 group messaging report")
**Verdict:** **PASS** — all 20 E2E steps pass, authorization matrix holds, no product bugs found, full regression 779/779 green.

---

## 1. Environment

| Component | Value |
|---|---|
| OS | Windows (x64) |
| .NET | .NET 8 SDK |
| PostgreSQL | local instance, database `securechat_test` (dev DB `securechat_dev` untouched) |
| Server | `src/Chat.Server` via `dotnet run --no-build`; TLS port 5000 (chat), 5001 (file) |
| TLS pinning | `CHATAPP_TLS_PIN_SHA256=BF7F848B…D80E8` — verified equal to the actual SHA-256 fingerprint of `certs/server.pfx`; clients launched with the same pin (fail-closed confirmed earlier: without the pin clients refuse to connect) |
| Clients | 3 × `Chat.Client.Wpf` real UI instances: A = `verifyA_m5t4` (ADMIN), B = `verifyB_m5t4` (MEMBER), C = `verifyC_m5t4` (NON-MEMBER) |
| UI automation | UIAutomationClient (ValuePattern/InvokePattern); DB checks via `psql` |
| Passwords | 17-char policy-compliant (`AuthValidation` requires 12–128) |

## 2. Group Messaging E2E Results (20 steps)

| # | Step | Result |
|---|---|---|
| 1 | A creates group "VerifyGroup M5T4" | **PASS** — conversation 7699, A = active ADMIN |
| 2 | A invites B | **PASS** — invitation 3587 PENDING |
| 3 | B accepts invitation | **PASS** — row moved to WAITING_APPROVAL (inbox list refresh is cosmetic; accept verified in DB) |
| 4 | A approves (GroupApprovalsWindow) | **PASS** — server log "Admin verifyA_m5t4 approved group invitation 3587"; membership row created in same transaction |
| 5 | B is active MEMBER | **PASS** — DB: role=MEMBER, left_at NULL |
| 6 | A opens Group Chat (GroupChatEntryWindow → GroupChatWindow) | **PASS** |
| 7 | A sends group message | **PASS** — message 8600, opId `2a41fe23-…`, ACK "Message sent." |
| 8 | B receives live push | **PASS** — server log "pushed to 1 online member(s)"; B's GroupMessagesList shows the line |
| 9 | B replies | **PASS** — message 8601, opId `2688f1d0-…` |
| 10 | A receives B's reply live | **PASS** — `[NHÓM VerifyGroup M5T4]` line in A's window |
| 11 | Both messages persist in PostgreSQL | **PASS** — rows 8600/8601 in conversation 7699 (see §3) |
| 12 | C (non-member) receives nothing | **PASS** — no group event in C's UI; no push logged to C |
| 13 | C cannot send to group | **PASS** — rejected `not_member` ("Only active group members can send messages.") |
| 14 | B goes offline; A sends | **PASS** — message 8602 persisted; no live push attempted to B (session removed on logout) |
| 15 | Persisted messages available for future Group History | **PASS** — all rows queryable by conversation_id; authorized history is the M5-T5 recovery path (per approved decision, offline recovery is NOT in T4 scope) |
| 16 | Duplicate operationId, same content → no duplicate row, no re-forward | **PASS** (automated tests; E2E confirmed fresh opId per WPF send) — `UX_messages_sender_operation UNIQUE (sender_account_id, operation_id)` verified in DB |
| 17 | Same operationId, different content → `operation_conflict` | **PASS** (automated tests, GroupMessageHandlerTests) |
| 18 | Invalid text (empty / >4000 chars) rejected | **PASS** — E2E: 4001 chars → "Tin nhắn tối đa 4000 ký tự."; DB count unchanged; whitespace-only is a client-side no-op |
| 19 | PRIVATE + Global Chat still work | **PASS** — Global: message 8605 (conversation_id NULL) delivered live; Private: B sent "Private hi tu B" → message 8606 in PRIVATE conversation 7700, A received live `[RIÊNG] verifyB_m5t4: Private hi tu B` |
| 20 | Full regression | **PASS** — 779/779 (see §7) |

## 3. PostgreSQL Verification

Final state in `securechat_test` (checked via psql):

**Messages created during this verification (all TEXT):**

| Id | conversation_id | content | sender |
|---|---|---|---|
| 8600 | 7699 (GROUP) | Xin chao nhom - tu A | A (34820), opId 2a41fe23-9934-499f-9073-93210adcf485 |
| 8601 | 7699 (GROUP) | Tra loi tu B - xin chao A | B (34821), opId 2688f1d0-62e7-4734-80ed-122a711eccc7 |
| 8602 | 7699 (GROUP) | Tin nhan khi B offline | A, opId 40242bfc-… |
| 8603 | 7699 (GROUP) | Tin nhan khi B offline | A, opId e668edd2-… (duplicate text, NEW opId → new row: correct) |
| 8604 | 7699 (GROUP) | Tin nhan global chat check | A |
| 8605 | NULL (Global) | Global chat tin nhan kiem tra | A |
| 8606 | 7700 (PRIVATE) | Private hi tu B | B (34821), opId e45bff89-8c95-411c-8f42-084369fe48b2 |

**Conversations:** 7699 GROUP "VerifyGroup M5T4" created_by 34820; 7700 PRIVATE user_low_id=34820, user_high_id=34821, created_by 34821.

**Membership:** conversation_members for 7699: verifyA_m5t4 = ADMIN (left_at NULL), verifyB_m5t4 = MEMBER (left_at NULL).

**Idempotency index:** `UX_messages_sender_operation UNIQUE (sender_account_id, operation_id)` confirmed present.

**Group join request:** 3587 → APPROVED, reviewed_by A, target B.

## 4. Authorization Results

| Scenario | Result |
|---|---|
| Unauthenticated send | **PASS** — `unauthorized` (handler checks `context.IsAuthenticated` first; sender id always resolved from authenticated identity, never client-supplied) |
| Non-member (C) send | **PASS** — generic `not_member`, no enumeration |
| Former member (left_at != NULL) send | **PASS** (automated tests) — `GetActiveMemberRoleAsync` returns null → `not_member` |
| Soft-deleted conversation send | **PASS** (automated tests) — `FindGroupByIdAsync` filters `deleted_at IS NULL` → generic `group_not_found` |
| PRIVATE conversation targeted by groups.send | **PASS** (automated tests) — same generic `group_not_found` |
| Only active members receive live events | **PASS** — `GetActiveMemberUsernamesAsync` filters `left_at IS NULL`; former members never in the push list |
| No global broadcast | **PASS** — push loop is per-recipient `SessionManager.Get(username)` + `TrySend`; sender skipped (no duplicate push to sender) |
| Offline member gets no live push | **PASS** — session removed on logout/disconnect → `Get` returns null |

## 5. Concurrency Findings (analysis only — no code changes)

**Flow inspected:** `GroupSendMessageHandler` → `SavePrivateAsync` (committed) → `GetActiveMemberUsernamesAsync` (EF `AsNoTracking` snapshot, `left_at IS NULL`) → `SessionManager.Get` (`ConcurrentDictionary`, case-insensitive) → `TrySend` per member.

**Race analyzed:** persist → read member list → member leaves/removed → forward.

- There is a theoretical window between the member-list snapshot and the push loop in which a member could lose membership and still receive one in-flight push, **if** their session is still registered in `SessionManager`.
- **Currently unreachable in production:** no production code path writes `left_at` (grep over `src/`: only creation and invitation-approval insert `LeftAt = null`; there is no leave/remove-member handler yet — that arrives with Group Management, M5-T5+). `left_at` is only set by tests today.
- Existing mitigations: `SessionManager` removes sessions on logout/disconnect and `Replace` revokes the old identity on re-login; the push is best-effort **after** commit, so a delivery-list failure never fails the persisted operation; duplicates are never re-forwarded.
- **Conclusion:** worst case, a just-removed-but-still-connected member could receive at most one in-flight message after losing membership. This is a transient, self-limiting delivery artifact, not a security defect (the message content was already visible to them as a member, and history authorization is enforced separately at read time). Acceptable before Group Management; the natural fix (re-check membership per recipient, or push from the same transaction boundary as the membership mutation) belongs to the M5-T5 leave/remove feature.
- Per instructions, **no speculative locking was implemented** and no security defect was demonstrated.

## 6. Bugs Found and Fixes

**Product bugs: none.** All failures encountered were test-harness/UIA issues:

1. **UIA tree-scope artifact** — B's `GroupMessagesList` appeared empty under one query scope while the server log confirmed the push and A received B's reply live. Not a product bug.
2. **Private chat window discovery** — the window's XAML `Title` is "Trò chuyện riêng" but its header text is "Trò chuyện với {user}"; also, owned windows are not always visible in the top-level UIA Children scope. Resolved by searching the owner's **Descendants** scope for name "Trò chuyện riêng". The `PrivateChatButton` (AutomationId) click works reliably; an earlier failure was a UIA invocation artifact, not a product defect.
3. **Invitation inbox refresh** — B's inbox showed "no invitations" immediately after Accept because the list refreshed; the DB row had already moved to WAITING_APPROVAL. Cosmetic only.
4. **Transient integration-test failure** — `ExistingAccountsAndConversations_Unchanged_AfterMigration` failed once with "conversation 7814 references missing creator 35171". Investigation: conversation 7814 no longer exists in the DB and account 35171 is gone — leftover rows from a concurrent/earlier test run were cleaned up between runs (the test DB is shared and tests create/delete accounts). The test passed on immediate re-run and the **full suite passed 667/667 on re-run**. Not a product defect; noted as a known flakiness risk of shared-DB integration tests (see §10).

## 7. Build / Test Results

| Command | Result |
|---|---|
| `dotnet build ChatApp.sln -p:EnableWindowsTargeting=true --nologo -v q` | **Build succeeded** (NU1900 NuGet-vulnerability-feed warnings only — offline feed, benign) |
| `dotnet test Tests/UnitTests/Chat.Protocol.Tests/Chat.Protocol.Test.csproj --no-build --nologo` | **Passed: 49/49** |
| `dotnet test Tests/UnitTests/Chat.Client.Tests/Chat.Client.Tests.csproj --no-build --nologo` | **Passed: 63/63** |
| `$env:CHATAPP_TEST_DB=…; dotnet test Tests/IntegrationTests/Chat.Server.Tests/Chat.Server.Tests.csproj --no-build --nologo` | First run 666/667 (1 transient failure, §6.4); **re-run: 667/667 Passed** |
| **Total** | **779/779 passed** |

## 8. Files Changed

**None.** This was a verification-only task: no source, test, config, schema, or dependency files were modified. The only artifact is this report.

## 9. Commits

| Commit | File |
|---|---|
| *(this commit)* | `AgentReport/M5_T4_FINAL_VERIFICATION_REPORT.md` |

(To be filled with the actual hash after committing the report; one file per commit per AGENTS.md.)

## 10. Remaining Risks

1. **In-flight push race (documented, not fixed by design):** once M5-T5 introduces leave/remove-member, a just-removed member with a live session could receive at most one in-flight group push. Smallest safe correction when that feature lands: re-verify active membership per recipient before push, or resolve the delivery list inside the same transaction that mutates membership.
2. **Shared test DB flakiness:** `ExistingAccountsAndConversations_Unchanged_AfterMigration` asserts global FK integrity over ALL rows in `securechat_test`, so leftover rows from concurrent/aborted runs can fail it spuriously (observed once this session; passed on re-run). Consider scoping that assertion to rows the test run owns.
3. **Group History (M5-T5) not yet implemented:** offline members currently recover messages only via the authorized history endpoint once T5 lands; T4 correctly leaves this out of scope.
4. **UIA-only observations:** live-push verification relies on UIA tree queries that occasionally miss freshly updated lists (scope artifact); server logs + DB rows were used as the authoritative evidence in every such case.

---

**Scope discipline:** no code changes, no schema changes, no dependency changes, `securechat_dev` untouched, no secrets committed, no push performed. **Not proceeding to M5-T5; not freezing M5** (per instruction).
