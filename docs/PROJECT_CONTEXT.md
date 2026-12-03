# SecureChatApp: authoritative agent onboarding

## Mission
Evolve an existing partially implemented C# chat app into **SecureChatApp Academic Edition**. Preserve working behavior, finish P0 Core Release, then optionally P1. P2 deferred. Architecture should permit later P1 without prematurely implementing it. Do not rewrite from scratch.

## Product
Windows desktop real-time messaging via Internet/LAN. Register/login/logout, profiles, user search, friends and blocking, **direct private messaging to strangers**, group chat with approval, history, image/document upload/download, presence/unread, TLS, server-side authorization. No E2EE: server can read/store content. Not a commercial-scale service.

## Approved stack
- C#, .NET 8; WPF MVVM client; PostgreSQL; EF Core target (existing Npgsql may be retained during migration).
- Server: single executable, modular monolith + layers. Client: WPF + Core + Infrastructure. Feature-oriented folders within projects.
- TCP + TLS + UTF-8 JSON, 4-byte big-endian length-prefixed control messages; strongly typed DTOs; handler registry; one receive loop; requestId vs operationId.
- File streaming over a **separate authenticated TLS connection**, 100 MB maximum, Windows local file storage, metadata in PostgreSQL.
- Server-side in-memory sessions; PBKDF2-HMAC-SHA256; one active session per account; new login revokes old. Login rate limiting. No Core idle timeout; disconnect/logout revokes.
- Self-hosted Windows PC server, local PostgreSQL and file storage. Test localhost -> LAN -> Internet. Internet reachability/TLS requires explicit network setup.

## Scope by priority
**P0:** register/login/logout, salted password hash, session, rate limit; profile/display name/avatar, theme; user search/friend invite/accept/reject/remove/block/unblock; direct 1:1 messages (no friendship required), conversation list, timestamps, persist before ACK; group create/chat/invite/member approval/admin management/leave; history and keyset pagination; image/document send/preview/download/100MB limit; online status/in-app notification/unread; URL detection/copy/search conversations/auto-scroll/resizable UI; Internet connectivity, trusted TLS, offline history sync, timeouts/errors; logs/config/migrations.
**P1:** change password/account deletion, bio, privacy/notification settings, cancel friend request, delivered/read/typing/reply/forward/reaction/edit/delete/pin/search, group rename/avatar/mentions/search, video/audio/progress/gallery, history search/delete/archive/export, last seen/mute/Windows notifications, emoji/link preview/drag-drop/drafts, auto-reconnect/retry/heartbeat/domain, backup/monitoring/audit.
**P2/deferred:** 2FA, email recovery, multi-device, group invite links/announcements, voice recordings/calls, advanced admin, localization, etc. **Removed:** E2EE/MLS and related keys, group owner role, group ownership transfer.

## Crucial approved behavior
- **Any authenticated user can directly message another user** without friendship or Message Request; reject if recipient has blocked sender. Friendship is social only, not a messaging prerequisite.
- Private/group use unified conversations/messages and a common MessagingService. Save/commit -> ACK sender -> forward online; offline users sync history. operationId idempotency.
- Groups have only **ADMIN/MEMBER**; multiple equal admins; at least one admin remains. All members can invite; invited person accepts first; admin approves/rejects and selects `share_all_history` or new-only. Group join intervals retained. Leaving/removal denies further server history access; already downloaded content cannot be recalled.
- Friend request reverse direction does not auto-accept; explicit accept. Rejected request cooldown 24h.
- One reaction per (user,message); last-read cursor rather than per-message read rows; group soft delete; keyset history page 50; message length 4000 characters; group max 50 members.
- Settings hybrid: server stores privacy policy; client stores theme/window geometry/sound.
- Performance target: **50 concurrent connected users** in defined test environment, not hard cap.

## Approved design documents
`docs/SRS.md`, `docs/SAD.md`, `docs/SDD.md` are historical approved snapshots, **not yet synchronized with all later decisions**. Consult `docs/DECISION_OVERRIDES.md` first when contradictory. This handoff does not assert the existing repository already implements the target.

## Working method
Audit baseline, make migration plan, ask for approval, implement small P0 vertical slices, add tests and update docs. Preserve stable build. No large-scale rewrite or speculative P1 scaffolding.
