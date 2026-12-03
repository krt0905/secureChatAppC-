---
name: securechat-testing
description: Use for unit, integration, regression, security and performance verification.
---

# securechat-testing

## When to use
Use for unit, integration, regression, security and performance verification.

## Procedure
Run baseline tests before edits; prefer xUnit for new tests but preserve old framework. Test framing, auth, block, idempotent operationId, group join/history access, last-admin invariant, file failure cleanup and TLS rejection. Use isolated DB for migrations. Report actual commands/results; 50 concurrent users is target not limit.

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
