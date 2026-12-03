---
name: securechat-database
description: Use for PostgreSQL, EF Core, repositories, migrations, constraints and history queries.
---

# securechat-database

## When to use
Use for PostgreSQL, EF Core, repositories, migrations, constraints and history queries.

## Procedure
Inspect existing schema and Npgsql first; no destructive reset. Add EF Core baseline with tested migrations. 13 logical tables; canonical private pair, partial unique active memberships, operationId uniqueness, 24h friend cooldown, last-read cursor, history access bounds, one reaction/user/message. Use transactions for membership approval and friendship. Test rollback and races.

## Completion checklist
- State requirement IDs and affected files.
- Do not edit before user approval of initial audit plan.
- Run relevant build/tests; report exact results.
- Keep documentation and migration risks current.
