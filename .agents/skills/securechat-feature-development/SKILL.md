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
- Commit all task-related source changes.
- Stage only files belonging to the current task; never use `git add .`.
- Use short English commit messages.
- Do not push automatically.
- Include commit hashes in the final report.
- Do not include unrelated existing changes.

## Report rules (permanent)
- Store every task report in `AgentReport/` as `M{milestone}_T{task}_REPORT.md`.
- Reports must include changed files, implementation, build results, tests, commit hashes and remaining risks.
- Commit the report together with the completed task or in a separate documentation commit.
