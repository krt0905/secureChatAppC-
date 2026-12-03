# SecureChatApp implementation plan

**Gate:** M0 audit is read-only; user approves migration plan before code changes. P0 first, P1 later. Every milestone ends with build, tests, demo and documentation update.

| Milestone | Goal | Key tasks | Exit criteria |
|---|---|---|---|
| M0 | Baseline audit | Inspect repo, run restore/build/test, map existing code, DB, TLS and tests | Evidence-based gap report + prioritized change plan, no edits |
| M1 | Architecture stabilization | Typed protocol, single receive loop, server handler extraction, Core/Infrastructure boundaries, DI | Old register/login/global chat/history still pass regression |
| M2 | Persistence foundation | EF Core baseline, 13-table target schema in additive migrations, indexes, rollback/test DB | Existing data retained, migration tests pass |
| M3 | Accounts and profile | Single session, rate limit, profile/avatar/theme, auth tests | P0 AUTH/USER acceptance verified |
| M4 | Contacts and private chat | Search, friend requests/cooldown, block, direct stranger messaging, idempotent send, conversations | Two users can message over TLS without friendship; block works |
| M5 | Groups and history | Admin/member, invitee accept -> admin approve, history access choice, pagination, offline sync | Membership/history permission tests pass |
| M6 | Files and presence | Separate TLS file channel, 100MB streaming, avatar/attachment, unread, in-app notifications | Upload/download permission and offline/presence tests pass |
| M7 | Core release | Windows localhost/LAN/Internet demo, TLS certs, 50-user load test, docs | Core system acceptance criteria pass; issues documented |
| P1 | Optional enhancements | Read receipts, reactions, edits, search, reconnect, export, privacy, etc. | Implement only after P0 stable and user prioritizes |

## Per-task template
- Requirement IDs, affected existing files, intended new files.
- Expected user behavior and authorization rules.
- Smallest safe implementation steps and compatibility strategy.
- Unit/integration/security regression tests and commands.
- Rollback/backup plan if database or protocol changes.
- Exit criteria and unresolved risks.

## Priority P0 pitfalls
Direct messaging does **not** require friendship. Admin and Member are the only group roles. Group approval follows invitee acceptance and history sharing decision. No E2EE. Automatic reconnection is P1, but offline sync on login is P0.
