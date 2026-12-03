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
