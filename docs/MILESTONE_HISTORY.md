# Milestone History

Record of every frozen milestone. Milestone branches are immutable snapshots — see the Milestone Freeze & Branching Rules in `AGENTS.md`.

| Milestone | Status | Branch | Commit hash | Freeze date | Build/test results |
|---|---|---|---|---|---|
| M0 (Audit) | FROZEN | `milestone0` | `054866b` | 2026-12-04 | Audit-only milestone; baseline state inspected by M0 audit (9/9 protocol tests passing at baseline). Boundary confirmed by user: `054866b` is the exact HEAD the M0 audit inspected. |
| M1 (Client Infrastructure) | FROZEN | `milestone1` | `4b1d567` | 2026-12-04 | Per M1-T5 report: 14 client + 50 server + 30 protocol tests passing. Manual WPF smoke test deferred to M2. |
| M2 (Auth + Persistence) | FROZEN | `milestone2` | `b5afb34` | 2026-12-04 | 201/201 tests passing (32 client + 30 protocol + 139 server). M2 final smoke test: all 10 steps passed (see `AgentReport/M2_FINAL_VERIFICATION_REPORT.md`). |

## Notes

- `milestone0` → `054866b` ("Merge pull request #1 from krt0905/main"): the exact HEAD of `userGUIdev` at the time the M0 audit was performed. Chosen over `380e564` (first commit containing `M0_AUDIT_REPORT.md`) because that commit also contains M1-T1/T2 and M1-T3.1/3.2 interim reports and is not a pure M0 snapshot. Boundary confirmed by user on 2026-12-04.
- `milestone1` → `4b1d567` ("Add M1-T5 client infrastructure report"): last M1 commit; the following commit (`6ef834b`) is the M2-T1 blocker report.
- `milestone2` → `b5afb34` ("Add M2 final verification report"): last M2 commit and HEAD of `userGUIdev` at freeze time.
- Milestone branches are local only; they are not pushed to remote automatically.
