---
name: securechat-database
description: Use for PostgreSQL, EF Core, repositories, migrations, constraints and history queries.
---

# securechat-database

## When to use
Use for PostgreSQL, EF Core, repositories, migrations, constraints and history queries.

## Procedure
Inspect existing schema and Npgsql first; no destructive reset. Add EF Core baseline with tested migrations. 13 logical tables; canonical private pair, partial unique active memberships, operationId uniqueness, 24h friend cooldown, last-read cursor, history access bounds, one reaction/user/message. Use transactions for membership approval and friendship. Test rollback and races.

## Completion checklist
- State requirement IDs and affected files.
- Do not edit before user approval of initial audit plan.
- Run relevant build/tests; report exact results.
- Keep documentation and migration risks current.

## Milestone Freeze & Branching Rules (permanent)
- Frozen milestones get a dedicated branch named `milestoneX` (e.g. `milestone0`, `milestone1`, `milestone2`) pointing to the exact approved final commit of that milestone.
- Milestone branches are immutable snapshots: never develop on, merge into, force-push, rebase, reset, or delete a milestone branch without explicit user approval.
- Continue development on the active development branch (currently `userGUIdev`), never on a milestone branch.
- Before freezing a milestone, verify: all milestone tasks approved, build and tests pass, all reports committed, working tree clean, and record the final commit hash.
- Record every frozen milestone in `docs/MILESTONE_HISTORY.md` with: Milestone, Status, Branch, Commit hash, Freeze date, Build/test results.
- Do not automatically push milestone branches to remote.
