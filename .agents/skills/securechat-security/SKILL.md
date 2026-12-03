---
name: securechat-security
description: Use for TLS, credentials, sessions, authorization, uploads and secrets.
---

# securechat-security

## When to use
Use for TLS, credentials, sessions, authorization, uploads and secrets.

## Procedure
No E2EE. Require valid TLS cert, no callback accepting all certificates. PBKDF2 compatible with existing hashes, in-memory single active session, server rate limit, no plaintext passwords/tokens in logs. Authorize every message/history/file request; check block direction and active group membership. Validate filenames/type/size; no public PostgreSQL.

## Completion checklist
- State requirement IDs and affected files.
- Do not edit before user approval of initial audit plan.
- Run relevant build/tests; report exact results.
- Keep documentation and migration risks current.
