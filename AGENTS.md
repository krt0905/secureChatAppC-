# SecureChatApp coding-agent instructions

Read in order: `docs/PROJECT_CONTEXT.md`, `docs/DECISION_OVERRIDES.md`, `docs/IMPLEMENTATION_PLAN.md`, `docs/MIGRATION_GUIDE.md`, then relevant `docs/SRS.md`, `docs/SAD.md`, `docs/SDD.md`. Use skills in `.agents/skills/` for relevant work.

## Milestone status
- **M0 Audit: COMPLETED and APPROVED** (see `AgentReport/M0_AUDIT_REPORT.md`). The audit-only approval gate no longer applies; subsequent tasks proceed on explicit user instruction.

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
- **One file per commit (mandatory)**: every created, modified, renamed, or deleted file must be committed separately. Exactly ONE changed file per commit; never combine multiple files into one commit.
- Stage files explicitly with `git add <file-path>`. For deleted files, stage only the specific path (`git rm <file-path>` or `git add <deleted-path>`).
- Never use `git add .`, `git add -A`, or `git commit -am`.
- Complete implementation and testing before creating the final commits. If multiple files are required for one feature, verify the complete change set first (build + tests green), then commit each file separately.
- Before every commit: inspect `git status --short`, inspect the staged diff (`git diff --cached`), and verify exactly one file is staged.
- Use short English commit messages (imperative mood, e.g. "Add server handler registry").
- Do not push automatically.
- Do not amend, squash, rebase, or rewrite existing commits without explicit user approval. Never rewrite previous Git history.
- Reports must list every commit hash and its corresponding file.
- Agent reports are stored in `AgentReport/` and committed separately (one report file = one commit).
- Never commit secrets, credentials, certificates, `bin/`, `obj/`, build artifacts, or temporary files.
- Do not include unrelated existing changes; leave them unstaged and mention them in the report if relevant.
- If a task is incomplete or blocked, do not commit half-verified changes; report the blocker instead.

## Milestone Freeze & Branching Rules
- Frozen milestones get a dedicated branch named `milestoneX` (e.g. `milestone0`, `milestone1`, `milestone2`) pointing to the exact approved final commit of that milestone.
- Milestone branches are immutable snapshots: never develop on, merge into, force-push, rebase, reset, or delete a milestone branch without explicit user approval.
- Continue development on the active development branch (currently `userGUIdev`), never on a milestone branch.
- Before freezing a milestone, verify: all milestone tasks approved, build and tests pass, all reports committed, working tree clean, and record the final commit hash.
- Record every frozen milestone in `docs/MILESTONE_HISTORY.md` with: Milestone, Status, Branch, Commit hash, Freeze date, Build/test results.
- Do not automatically push milestone branches to remote.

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
- Reports must include changed files, implementation, build results, tests, every commit hash with its corresponding file, and remaining risks.
- Commit the report as its own separate commit (one file per commit).
