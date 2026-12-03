Software Architecture Document (SAD) v1.0 \| Academic Edition

Status: Approved architecture baseline \| Based on SRS v1.1 and subsequent approved design changes

# 1. Purpose and Scope

SAD mô tả các thành phần, trách nhiệm, quan hệ, giao tiếp, lưu trữ và triển khai của SecureChatApp. Các quyết định được thảo luận và phê duyệt trước khi lập tài liệu. SDD sẽ xác định class, API, database constraints và thuật toán cụ thể.

Mục tiêu: desktop chat chạy trên Windows, giao tiếp qua Internet/LAN, có authentication, private/group chat, contacts, history, file transfer và notification. Không có E2EE; TLS bảo vệ dữ liệu trên đường truyền.

# 2. Overall System Architecture

Windows WPF Clients -\> TCP/TLS Internet/LAN -\> self-hosted Windows Chat.Server -\> PostgreSQL + Windows file storage. Server là một modular monolith, không dùng microservices. Client và server cùng dùng Chat.Protocol.

| Component | Responsibility |
|----|----|
| Client | Windows WPF UI, application workflows, networking |
| Chat Server | TLS listener, authentication, authorization, message routing, group management |
| PostgreSQL | Accounts, relationships, conversations, messages, metadata |
| File Storage | Avatar and attachment files stored under server-managed paths |

# 3. Client Architecture

MVVM + Layered Architecture. Presentation không xử lý TCP trực tiếp; Core chứa use-case/application interfaces; Infrastructure cung cấp networking, local preferences và file transfer.

| Project | Responsibility |
|----|----|
| Chat.Client.Wpf | Views, ViewModels, UI navigation, theme |
| Chat.Client.Core | Application services, models, interfaces |
| Chat.Client.Infrastructure | TCP/TLS client, framing, local storage, file transfer |
| Chat.Protocol | Shared message contracts, versioning, framing types |

Dependency principle: Core defines abstractions; Infrastructure implements them; WPF composes dependencies. Existing WPF-specific networking is migrated gradually into Infrastructure. Console Chat.Client may remain a development test client.

# 4. Server Architecture

Modular Monolith + Layered Architecture. Only one deployable Chat.Server executable.

| Project | Responsibility |
|----|----|
| Chat.Server | Hosting, TLS listeners, connection manager, dispatcher, DI composition |
| Chat.Server.Core | Authentication, friends, profiles, conversations, messaging, groups, authorization, interfaces |
| Chat.Server.Infrastructure | PostgreSQL repositories, file storage, logging, migrations |
| Chat.Protocol | Shared protocol contracts |

Core should not depend on PostgreSQL implementation. Server entry point wires interfaces to Infrastructure implementations.

# 5. Communication Architecture

| Concern             | Decision                                             |
|---------------------|------------------------------------------------------|
| Transport           | TCP + TLS                                            |
| Serialization       | UTF-8 JSON                                           |
| Framing             | 4-byte big-endian length prefix for control messages |
| Patterns            | Request/Response and Server Push                     |
| Control frame limit | 1 MiB existing protocol baseline                     |
| File transfer       | Separate authenticated TLS connection; streaming     |
| Reliability         | Request ID, Operation ID, durable ACK, timeout, sync |
| Automatic reconnect | P1 enhancement                                       |

requestId correlates a response to a request. operationId identifies the logical send operation across retries; unique constraint prevents duplicate messages. Protocol messages include version, type, requestId and payload; specific schemas belong to SDD.

# 6. Authentication and Session

Server-side sessions, PBKDF2-HMAC-SHA256 password hashing, login rate limiting. Only one active session per account; successful new login invalidates old session. No JWT requirement. 2FA, email recovery and advanced resume tokens deferred. File connection must authenticate and authorize independently or bind securely to existing session.

Authentication workflow: TLS connect -\> validate credentials/rate limit -\> session creation -\> authenticated requests. Authorization always enforced on server, not only UI.

# 7. Database Architecture

Unified Conversation Model: PRIVATE and GROUP share conversations, conversation_members, messages. Membership history records each join interval; group history access is controlled by approval policy. Database tables below are logical design; constraints and migrations belong to SDD.

| Domain       | Tables                                                   |
|--------------|----------------------------------------------------------|
| Account      | accounts, user_profiles, user_settings                   |
| Contacts     | friend_requests, friendships, blocked_users              |
| Conversation | conversations, conversation_members, group_join_requests |
| Messaging    | messages, message_deletions, message_reactions           |
| Media        | attachments                                              |

## 7.1 Core relationships

accounts 1:1 user_profiles; accounts 1:1 user_settings. friendships connect two accounts with one canonical pair. conversations 1:N conversation_members and messages; messages 1:N attachments; message_deletions and reactions reference message and user.

## 7.2 Membership history and read state

Each group join creates membership_id, conversation_id, user_id, role, joined_at, left_at, history_access_from and last_read_message_id. Only one active membership per user per group. last_read_message_id represents the read cursor, not per-message read rows. Read cursor must not regress; message ID order and membership access rules are validated on server.

Admin approval chooses Share All History or New History Only. If the user leaves/is removed, server denies further history access. Rejoining creates a new membership record and requires new approval. Historic access policy is enforced in SQL/service queries, not only UI.

## 7.3 Messages and reactions

messages include id, conversation_id, sender_id, message_type, content, reply_to_id, created_at, updated_at, deleted_at and operation_id. attachments contain message_id, storage_name, original_name, content_type, size_bytes. message_deletions implements Delete for Me. message_reactions has primary key (message_id,user_id), so one reaction per user/message; changing emoji replaces reaction and toggling the same emoji removes it.

# 8. Private Messaging

Direct messaging between any two accounts; friendship is not required and there is no Message Request. Server checks authenticated session and blocking, finds/creates a unique PRIVATE conversation for the pair, saves message, returns ACK and forwards to online recipient. Offline recipient retrieves messages via history/sync.

Save First, Then Forward: validate -\> authorize -\> database commit -\> ACK -\> push. A delivery failure after commit does not lose the message. Duplicate operationId returns existing message instead of inserting another.

# 9. Group Messaging

Two roles only: ADMIN and MEMBER. Multiple admins have equal rights. Creator starts as admin. Every member may invite a user; only admins approve/reject join requests. Invitee must consent to join. On approval, admin selects whether to share all prior history or only new history.

| Permission | Admin | Member |
|----|----|----|
| Send/view authorized messages | Yes | Yes |
| Invite users | Yes | Yes |
| Approve/reject join requests | Yes | No |
| Remove members | Yes | No |
| Assign/remove admin | Yes | No |
| Rename/change avatar | Yes | No |
| Delete group | Yes | No |
| Leave group | Yes, except last admin without replacement | Yes |

At least one admin must remain. Removed/left users cannot send, receive new messages or fetch more history from server. Data already downloaded to a device cannot be retroactively removed.

Group messaging reuses MessagingService; group authorization checks active membership. Message routing broadcasts to active members after persistence. Group member join history policy is checked when loading messages.

# 10. File Transfer

Separate TLS connection for file streaming; 100 MB per file. Upload request validates session, conversation authorization, size and allowed type. Stream into temporary file, validate completion, move to permanent server storage, persist metadata and create attachment message. Interrupted upload cleans temporary data. File storage is not directly public.

Download validates authenticated user and conversation access before streaming. Original filename is metadata only; physical storage uses server-generated random IDs. Do not load full file into RAM. No resumable/chunk-state upload in Core.

# 11. Presence, History and Notifications

Server tracks online sessions; on login/disconnect updates presence. Unread count derives from last_read_message_id and authorized messages. History uses pagination, group access boundaries and deduplication. In-app new message notifications are Core; read receipts, mute and Windows notifications are P1.

# 12. Deployment Architecture

Self-hosted Windows PC runs Chat.Server (.NET 8), PostgreSQL and local file storage. Windows WPF clients connect via localhost, LAN, then Internet. No VPS or virtual machine.

| Environment | Plan |
|----|----|
| Development | Client and Server on same Windows PC; localhost |
| LAN demo | Other Windows PCs connect via LAN IP; Windows Firewall rules |
| Internet demo | Public reachability via suitable router/forwarding or approved tunnel; CGNAT may block direct inbound |
| TLS | Trusted certificate with identity matching client endpoint; no validation bypass |
| Database | PostgreSQL bound to local/private interface, not exposed publicly |
| Operations | Start/stop server, configuration, logs, migrations, persistence |

Personal PC must stay powered on for server availability. Performance target: 50 concurrent users in defined load test; not a hard connection cap.

# 13. Security and Quality Attributes

TLS protects transport only. Server can read messages and attachments; storage/database must be access-controlled. Password hashes never stored plaintext. Never log credentials, tokens or private content. Every protected operation checks server-side permissions. Validate file uploads and safe paths.

| Attribute | Response |
|----|----|
| Performance | 50 concurrent users, \<=1s delivery on stable test network (target) |
| Reliability | Durable ACK, idempotent operations, history sync, controlled network failures |
| Maintainability | Layered projects, shared protocol, migrations, unit/integration tests |
| Usability | Responsive WPF UI, clear connection/error states, dark/light mode |

# 14. Traceability to SRS

| SRS IDs        | Architecture mapping                                     |
|----------------|----------------------------------------------------------|
| AUTH-01/02/09  | AuthenticationService + SessionManager                   |
| FRIEND-01..09  | FriendService + relationship repositories                |
| CHAT-01/02     | MessagingService + ConversationRepository                |
| GROUP-01..09   | GroupService + JoinApproval + membership history         |
| MEDIA-01/02/08 | FileTransferService + AttachmentRepository               |
| HIST-01..04    | HistoryService + pagination and membership authorization |
| NET-01/08/09   | TLS transport + message sync                             |
| NOTI-01/03/04  | Presence + notification/read cursor                      |

# 15. Architecture Decisions and Remaining SDD Tasks

| Decision | Summary | Status |
|----|----|----|
| ADR-001..005 | Client/server layered modular monolith; TCP/TLS/JSON; server sessions | Approved |
| ADR-010 | Unified conversations | Approved |
| ADR-011 | Group join approval and history access | Approved |
| ADR-012 | Opposite-direction friend request requires explicit accept | Approved |
| ADR-013 | Separate accounts/profiles/settings | Approved |
| ADR-014 | Last read message cursor | Approved |
| ADR-015 | One reaction per user per message | Approved |
| ADR-016 | Direct messaging to strangers; no request | Approved |
| ADR-017 | Save first, then forward | Approved |
| ADR-018 | Unified MessagingService | Approved |
| ADR-019 | Single-pass streaming upload | Approved |
| ADR-020 | Self-hosted Windows PC deployment | Approved |

SDD must detail: SQL keys/indexes and migrations; private pair uniqueness; membership access queries and admin transactions; session invalidation; protocol contracts; file-upload cleanup and consistency; read cursor and sync; TLS certificate and Internet reachability setup.
