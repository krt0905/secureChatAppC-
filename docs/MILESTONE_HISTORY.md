# Milestone History

Record of every frozen milestone. Milestone branches are immutable snapshots — see the Milestone Freeze & Branching Rules in `AGENTS.md`.

| Milestone | Status | Branch | Commit hash | Freeze date | Build/test results |
|---|---|---|---|---|---|
| M0 (Audit) | FROZEN | `milestone0` | `054866b` | 2026-12-04 | Audit-only milestone; baseline state inspected by M0 audit (9/9 protocol tests passing at baseline). Boundary confirmed by user: `054866b` is the exact HEAD the M0 audit inspected. |
| M1 (Client Infrastructure) | FROZEN | `milestone1` | `4b1d567` | 2026-12-04 | Per M1-T5 report: 14 client + 50 server + 30 protocol tests passing. Manual WPF smoke test deferred to M2. |
| M2 (Auth + Persistence) | FROZEN | `milestone2` | `b5afb34` | 2026-12-04 | 201/201 tests passing (32 client + 30 protocol + 139 server). M2 final smoke test: all 10 steps passed (see `AgentReport/M2_FINAL_VERIFICATION_REPORT.md`). |
| M3 (Profile + Avatar + Theme) | FROZEN | `milestone3` | `da73e07` | 2026-12-06 | 381/381 automated tests passing (56 client + 49 protocol + 276 server); full solution build 0 errors. M3 final verification: 35/35 E2E scenarios passed, no product defects (see `AgentReport/M3_FINAL_VERIFICATION_REPORT.md`). |
| M4 (Private Messaging + Conversation List) | FROZEN | `milestone4` | `17c7e52` | 2026-12-07 | 607/607 automated tests passing (63 client + 49 protocol + 495 server); full solution build 0 errors. M4 final verification: 20/20 WPF E2E scenarios passed, 10/10 Conversation List rules passed, 6/6 security checks passed, no product bugs (see `AgentReport/M4_FINAL_VERIFICATION_REPORT.md`). |
| M5 (Group Chat) | FROZEN | `milestone5` | `e9a542f` | 2026-12-09 | Full solution build succeeded; 845/845 automated tests passed (63 client + 49 protocol + 733 server); 5 consecutive Server suite runs passed. M5 final verification: four-client WPF E2E completed (group lifecycle, invitations, messaging, history, management, security, regression), S4/O5 security verified, no open product defects (see `AgentReport/M5_FINAL_VERIFICATION_REPORT.md`). |

## Notes

- `milestone0` → `054866b` ("Merge pull request #1 from krt0905/main"): the exact HEAD of `userGUIdev` at the time the M0 audit was performed. Chosen over `380e564` (first commit containing `M0_AUDIT_REPORT.md`) because that commit also contains M1-T1/T2 and M1-T3.1/3.2 interim reports and is not a pure M0 snapshot. Boundary confirmed by user on 2026-12-04.
- `milestone1` → `4b1d567` ("Add M1-T5 client infrastructure report"): last M1 commit; the following commit (`6ef834b`) is the M2-T1 blocker report.
- `milestone2` → `b5afb34` ("Add M2 final verification report"): last M2 commit and HEAD of `userGUIdev` at freeze time.
- `milestone3` → `da73e07` ("Add M3 final verification report"): last M3 commit and HEAD of `userGUIdev` at freeze time (2026-12-06). M3 final verification approved by user before freeze.
- `milestone4` → `17c7e52` ("Add M4 final verification report"): last M4 commit and HEAD of `userGUIdev` at freeze time (2026-12-07). M4 final verification approved by user before freeze. Covers M4-T1 (User Search), M4-T2 (Friend Requests), M4-T3 (Friend List & Remove Friend), M4-T4 (Blocking & Unblocking), M4-T5 (Private Messaging), M4-T6 (Conversation List).
- `milestone5` → `e9a542f` ("Add M5 final verification report"): last M5 commit and HEAD of `userGUIdev` at freeze time (2026-12-09). M5 final verification approved by user before freeze. Covers M5-T1 (Group Creation), M5-T2 (Group Invitations), M5-T3 (Admin Approval & Membership), M5-T4 (Group Messaging), M5-T5 (Group History & Access Control), M5-T6 (Group Management).
- Milestone branches are local only; they are not pushed to remote automatically.
