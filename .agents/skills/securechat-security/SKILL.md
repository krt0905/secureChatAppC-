---
name: securechat-security
description: Use for TLS, credentials, sessions, authorization, uploads and secrets.
---

# securechat-security

## When to use
Use for TLS, credentials, sessions, authorization, uploads and secrets.

## Procedure
No E2EE. Require valid TLS cert, no callback accepting all certificates. PBKDF2 compatible with existing hashes, in-memory single active session, server rate limit, no plaintext passwords/tokens in logs. Authorize every message/history/file request; check block direction and active group membership. Validate filenames/type/size; no public PostgreSQL.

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
