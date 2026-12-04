---
name: securechat-architecture
description: Use when changing solution structure, DI, component boundaries, protocol organization or architectural decisions.
---

# securechat-architecture

## When to use
Use when changing solution structure, DI, component boundaries, protocol organization or architectural decisions.

## Procedure
Read docs/PROJECT_CONTEXT.md and DECISION_OVERRIDES.md. Enforce Client WPF->Core abstractions->Infrastructure, Server Host->Core abstractions->Infrastructure, shared Chat.Protocol. Feature folders inside layers. Refactor incrementally. Do not introduce microservices or E2EE. Identify affected project references and regression tests before edits.

## Completion checklist
- State requirement IDs and affected files.
- Do not edit before user approval of initial audit plan.
- Run relevant build/tests; report exact results.
- Keep documentation and migration risks current.

## Git rules (permanent)
- **One file per commit (mandatory)**: every created, modified, renamed, or deleted file must be committed separately. Exactly ONE changed file per commit; never combine multiple files into one commit.
- Stage files explicitly with `git add <file-path>`. For deleted files, stage only the specific path.
- Never use `git add .`, `git add -A`, or `git commit -am`.
- Complete implementation and testing before creating the final commits; verify the complete change set first (build + tests green), then commit each file separately.
- Before every commit: inspect `git status --short`, inspect the staged diff, and verify exactly one file is staged.
- Use short English commit messages (imperative mood).
- Do not push automatically.
- Do not amend, squash, rebase, or rewrite existing commits without explicit user approval.
- Reports must list every commit hash and its corresponding file.
- Never commit secrets, credentials, certificates, `bin/`, `obj/`, build artifacts, or temporary files.
- Do not include unrelated existing changes.

## Milestone Freeze & Branching Rules (permanent)
- Frozen milestones get a dedicated branch named `milestoneX` (e.g. `milestone0`, `milestone1`, `milestone2`) pointing to the exact approved final commit of that milestone.
- Milestone branches are immutable snapshots: never develop on, merge into, force-push, rebase, reset, or delete a milestone branch without explicit user approval.
- Continue development on the active development branch (currently `userGUIdev`), never on a milestone branch.
- Before freezing a milestone, verify: all milestone tasks approved, build and tests pass, all reports committed, working tree clean, and record the final commit hash.
- Record every frozen milestone in `docs/MILESTONE_HISTORY.md` with: Milestone, Status, Branch, Commit hash, Freeze date, Build/test results.
- Do not automatically push milestone branches to remote.

## Report rules (permanent)
- Store every task report in `AgentReport/` as `M{milestone}_T{task}_REPORT.md`.
- Reports must include changed files, implementation, build results, tests, every commit hash with its corresponding file, and remaining risks.
- Commit the report as its own separate commit (one file per commit).
