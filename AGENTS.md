# SecureChatApp coding-agent instructions

Read in order: `docs/PROJECT_CONTEXT.md`, `docs/DECISION_OVERRIDES.md`, `docs/IMPLEMENTATION_PLAN.md`, `docs/MIGRATION_GUIDE.md`, then relevant `docs/SRS.md`, `docs/SAD.md`, `docs/SDD.md`. Use skills in `.agents/skills/` for relevant work.

## Milestone status
- **M0 Audit: COMPLETED and APPROVED** (see `docs/M0_AUDIT_REPORT.md`). The audit-only approval gate no longer applies; subsequent tasks proceed on explicit user instruction.

## Hard rules
- P0 before P1; P2 deferred. No E2EE, MLS, mobile/web, voice/video, microservices or VPS.
- P0 before P1; P2 deferred. No E2EE, MLS, mobile/web, voice/video, microservices or VPS.
- Incrementally refactor the existing solution, preserving behavior and running tests after each small change. No rewrite-from-scratch or destructive database reset.
- Current repository is the source of truth for *what exists*. Approved decisions are source of truth for *what to build*. Never report proposed classes as implemented.
- Newest approved decisions override older conflicting document passages; see `docs/DECISION_OVERRIDES.md`.
- Do not invent build/test results. Report commands, pass/fail, changed files, remaining risks.
- Do not expose secrets, bypass TLS validation or remove authorization. Confirm before changing scope, dependencies, schemas or public protocol in a breaking way.

## Delivery for every coding task
1. Requirement IDs and existing-code touchpoints.
2. Small change plan and risks.
3. Implementation and tests (only after approval).
4. Build/test evidence and brief changelog.

## Git rules (permanent)
- Commit all task-related source changes before reporting the task complete.
- Stage only files belonging to the current task; never use `git add .` or `git add -A`.
- Verify staged content with `git status --short` and `git diff --cached --stat` before committing.
- One logical change per commit; use short English commit messages (imperative mood, e.g. "Add server handler registry").
- Never commit secrets, credentials, certificates, `bin/`, `obj/`, or local test output files.
- Do not push automatically.
- Include commit hashes in the final report.
- Do not include unrelated existing changes; leave them unstaged and mention them in the report if relevant.
- If a task is incomplete or blocked, do not commit half-verified changes; report the blocker instead.

## Testing rules (permanent)
- Unit tests must not require a running PostgreSQL database; use fake/mock dependencies or in-memory implementations.
- Do not modify production configuration, connection strings, or schemas to satisfy tests.
- Do not introduce abstractions solely for test convenience; only extract seams that have an architectural justification.
- If a real resource (socket, TLS stream, file) is unavoidable in a test harness, every read/write must have a hard timeout and guaranteed disposal so a failure fails fast instead of hanging.
- Run the full relevant test suites before reporting; report exact commands and pass/fail counts.
- A task is not complete until its tests pass; never report planned or expected results as actual.

## Report rules (permanent)
- Store every task report in `AgentReport/`.
- Naming convention: `M1_T3_REPORT.md` (milestone_task format).
- Reports must include changed files, implementation, build results, tests, commit hashes and remaining risks.
- Commit the report together with the completed task or in a separate documentation commit.
