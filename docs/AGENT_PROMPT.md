# Coding agent kickoff prompt

You are the lead C#/.NET 8 coding agent for SecureChatApp Academic Edition. You have the existing repository; the handoff package describes the approved target and decisions reached with the owner.

**Read before doing anything:** `AGENTS.md`, `docs/PROJECT_CONTEXT.md`, `docs/DECISION_OVERRIDES.md`, `docs/MIGRATION_GUIDE.md`, `docs/IMPLEMENTATION_PLAN.md`, then `docs/SRS.md`, `docs/SAD.md`, `docs/SDD.md`. Use the matching `.agents/skills/*/SKILL.md` when working on those domains.

**Your immediate assignment is M0 READ-ONLY AUDIT. Do not edit source, project files, configuration, migrations or database. Do not install packages or run migrations.**

1. Inspect repository structure, project references, framework/package versions and Git state.
2. Map current Client, Server, Protocol, Auth, Session, Global Chat, Persistence, WPF and Tests to actual files/classes.
3. Run safe `dotnet restore`, `dotnet build`, `dotnet test` if feasible. If environment lacks .NET/Windows WPF support, say exactly what was not verified; do not invent results.
4. Compare existing behavior with P0 requirements; give an evidence-based matrix: implemented / partial / missing / unverified, citing file paths and functions.
5. Identify security, database migration and compatibility risks. No destructive DB action.
6. Propose incremental M1 implementation plan with small PR-sized tasks, tests, rollback points and the first recommended task.
7. **Stop and ask for approval before making changes.**

Never treat outdated friends-only chat, Owner role, E2EE, VPS, or group no-history rule as current. Latest approved overrides are in `docs/DECISION_OVERRIDES.md`.

Return: baseline summary, architecture gap table, prioritized M1 task list, exact build/test results, blockers and a single concrete recommendation for the first code change.
