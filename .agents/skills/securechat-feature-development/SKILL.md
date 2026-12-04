---
name: securechat-feature-development
description: Use for implementing any P0/P1 feature or extending chat workflows.
---

# securechat-feature-development

## When to use
Use for implementing any P0/P1 feature or extending chat workflows.

## Procedure
Find SRS requirement IDs and latest overrides, inspect existing code, define acceptance tests, implement smallest vertical slice after approval. P0 before P1. Direct stranger chat permitted unless blocked; save->ACK->forward; group invitee accepts then admin approves. Update docs and report changed files and tests.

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

## Report rules (permanent)
- Store every task report in `AgentReport/` as `M{milestone}_T{task}_REPORT.md`.
- Reports must include changed files, implementation, build results, tests, every commit hash with its corresponding file, and remaining risks.
- Commit the report as its own separate commit (one file per commit).
