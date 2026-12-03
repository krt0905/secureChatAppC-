Software Detailed Design (SDD) v1.0 \| Academic Edition

Status: Approved design baseline \| Source: SRS v1.1, SAD v1.0 and approved SDD-001 to SDD-021

# 1. Purpose, scope and structure

Tài liệu mô tả các quyết định triển khai ở mức component, contracts, schema, workflows, error handling và testing. Các code snippets là minh họa thiết kế, chưa phải source code đã triển khai. Không có E2EE; TLS, authentication và server-side authorization là bắt buộc.

Solution: src/{Chat.Client.Wpf, Chat.Client.Core, Chat.Client.Infrastructure, Chat.Server, Chat.Server.Core, Chat.Server.Infrastructure, Chat.Protocol}; tests/{Chat.Client.Tests, Chat.Server.Tests, Chat.Protocol.Tests, Chat.Integration.Tests}; docs/{SRS,SAD,SDD}.

Tổ chức theo feature trong từng project, theo layer giữa các project. Core chỉ phụ thuộc abstractions; Infrastructure triển khai abstractions; executable WPF/Server chịu trách nhiệm dependency injection.

# 2. PostgreSQL Detailed Schema

| Table | Columns (logical baseline) |
|----|----|
| accounts | id bigint identity PK; username varchar(50) unique; password_hash text; status varchar(20); created_at timestamptz |
| user_profiles | user_id bigint PK/FK accounts; display_name varchar(100); avatar_path text null; bio text null |
| user_settings | user_id bigint PK/FK accounts; notifications_enabled bool; show_online_status bool; show_read_receipts bool; friend_request_visibility policy |
| friend_requests | id bigint PK; sender_id/receiver_id FK; status; created_at; updated_at; reviewed_at |
| friendships | user_id_1/user_id_2 bigint FK; PK(pair); created_at |
| blocked_users | blocker_id/blocked_id bigint FK; PK(pair); created_at |
| conversations | id bigint PK; type PRIVATE/GROUP; name; avatar_path; created_by FK; created_at; deleted_at |
| conversation_members | id bigint PK; conversation_id/user_id FK; role ADMIN/MEMBER; joined_at; left_at; history_access_from; last_read_message_id |
| group_join_requests | id bigint PK; conversation_id; target_user_id; requested_by; status; responded_at; reviewed_by; reviewed_at; share_all_history |
| messages | id bigint PK; conversation_id/sender_id FK; operation_id uuid; message_type TEXT/ATTACHMENT; content text null; reply_to_id; created_at; updated_at; deleted_at |
| message_deletions | message_id/user_id FK composite PK; deleted_at |
| message_reactions | message_id/user_id FK composite PK; emoji varchar(32); created_at |
| attachments | id bigint PK; message_id FK; original_name; storage_name unique; content_type; size_bytes; sha256; created_at |

## 2.1 Constraints and indexes

• Username unique, immutable. Register account, profile and settings in one transaction. UI theme, window size and notification sound stored locally, not in server user_settings.

• Friendship pair normalized: user_id_1 \< user_id_2. No self-friend/self-block. One pending friend request per unordered pair, including reverse direction.

• Friend request rejected: cooldown 24 hours from reviewed_at. Existing reverse request requires explicit acceptance, not automatic friendship.

• One PRIVATE conversation per unordered pair; use canonical pair uniqueness via pair columns or equivalent transactional unique mapping.

• conversation_members stores each join interval; unique active membership per (conversation_id,user_id) WHERE left_at IS NULL. Last admin cannot leave/be demoted without replacement.

• messages UNIQUE(sender_id,operation_id); reply_to_id must reference same conversation, validated in service/transaction.

• Indexes: messages(conversation_id,id DESC), conversation_members(user_id), friend_requests(receiver_id,status); add indexes on group requests and blocking for authorization.

• Keyset history: WHERE conversation_id=@id AND id\<@beforeId ORDER BY id DESC LIMIT 50; membership and visibility filters enforced on server.

## 2.2 Group membership and history

Invite -\> INVITED -\> invitee accepts -\> WAITING_APPROVAL -\> admin APPROVED or REJECTED; invitee can DECLINE; pending request can CANCEL. Admin selects share_all_history on approval. Transaction updates request and inserts membership; no duplicate active membership.

If history shared: history_access_from set to group creation timestamp. Otherwise set to join timestamp. On leave/remove, server denies any further history fetch even if past interval existed. Rejoin creates a new membership interval with fresh approval.

## 2.3 Message/media decisions

Message types: TEXT and ATTACHMENT only. MIME type in attachment metadata determines image/video/audio/document rendering. Message reactions: one emoji per (message,user); selecting same emoji removes it, selecting another replaces it. Read cursor: last_read_message_id per active membership; no per-message read rows in Core.

# 3. Protocol & Networking

Control channel uses TCP + TLS, UTF-8 JSON and 4-byte big-endian length prefix; existing maximum control frame 1 MiB. Request/response and server-push events share a single client receive loop. Protocol version required.

| Contract | Fields / intent |
|----|----|
| Envelope | version:int, type:string, requestId:string?, payload:object |
| SendMessageRequest | conversationId:long, operationId:Guid, text:string |
| SendMessageResult | messageId:long, conversationId:long, status:SENT |
| ChatReceivedEvent | messageId, conversationId, senderId, text, createdAt |
| ErrorResponse | code, message, requestId |
| File control | Upload authorization and attachment metadata; bytes transferred separately |

Use strongly typed DTOs per message type. Dispatcher handler registry maps type to handler; avoid monolithic switch-case. A single ReceiveLoop routes responses by requestId to pending TaskCompletionSource and unsolicited events to application subscribers. Serialize writes to SslStream per connection to prevent frame interleaving.

## 3.1 Protocol message families

auth.\*, users.\*, friends.\*, groups.\*, conversations.\*, chat.\*, history.\*, presence.\*, notifications.\*, file.\*. The final exact command names and payload versions are maintained in Chat.Protocol and covered by protocol tests.

# 4. Authentication & Sessions

| Component | Operations |
|----|----|
| AuthenticationService | RegisterAsync, LoginAsync, LogoutAsync |
| PasswordHasher | Hash, Verify; PBKDF2-HMAC-SHA256; versioned hash format |
| SessionManager | Create, Validate, Revoke, ReplaceByUser |
| RateLimiter | Throttle failed login attempts |
| AccountRepository | Read/create account, update status |

Sessions are in-memory in a thread-safe dictionary, one active per account. Successful new login revokes previous session/connection. Session lives until logout/disconnect (no Core idle timeout); clean up disconnected clients. Server restart requires re-login. 2FA and email recovery deferred.

Registration transaction inserts accounts + user_profiles + user_settings atomically. Never store plaintext password or write credentials/session secrets to logs.

# 5. User Profile & Friends

| Component | Operations |
|----|----|
| UserProfileService | GetProfileAsync, UpdateDisplayNameAsync, UpdateBioAsync, UpdateAvatarAsync |
| FriendService | SearchUsersAsync, SendRequestAsync, AcceptRequestAsync, RejectRequestAsync, CancelRequestAsync, GetFriendsAsync, RemoveFriendAsync, BlockUserAsync, UnblockUserAsync |
| UserSearch | Partial search on username/display name, capped at 20 results/request |
| LocalPreferences | Theme, window geometry and notification sound in client local settings |

Profile owner only may edit; avatar max 5 MB. Blocking is directional, removes friendship and prevents direct messages from blocked user. Direct messages do NOT require friendship. Friend request acceptance and friendship insert occur in one transaction.

# 6. Messaging & Groups

| Component | Operations |
|----|----|
| MessagingService | SendMessageAsync, EditMessageAsync, DeleteMessageAsync, ReactToMessageAsync |
| ConversationService | FindOrCreatePrivateAsync, GetConversationsAsync |
| GroupService | CreateGroupAsync, InviteUserAsync, AcceptInvitationAsync, ApproveJoinAsync, RejectJoinAsync, RemoveMemberAsync, LeaveGroupAsync, AssignAdminAsync, DeleteGroupAsync |
| MessageRepository | Insert/GetByOperationId, Update, QueryByCursor |
| ConnectionManager | Track online authenticated sessions and route push events |

Send path: validate session -\> for PRIVATE check block direction and find/create unique conversation; for GROUP verify active membership -\> validate max 4,000 characters -\> persist message -\> commit -\> ACK -\> forward to online recipients. If recipient offline, history/sync recovers message. Same operationId retry returns original message.

Group size max 50 members. Two roles: ADMIN/MEMBER, equal admins. All members can invite; invitee accepts first; admin approves/rejects and sets history visibility. Soft delete group via conversations.deleted_at, rejecting new operations after deletion.

# 7. History, Presence & Notifications

HistoryService.GetHistoryAsync(conversationId,beforeMessageId,limit=50) uses keyset pagination and server-side authorization; messages deleted-for-me are filtered. MarkAsReadAsync advances last_read_message_id monotonically. Unread count computed from authorized messages after read cursor, excluding sender own messages.

PresenceService tracks online/offline state from authenticated connections. NotificationService emits in-app new-message, friend-request and group-invite events. Windows toast, delivered/read receipts and mute are P1. No automatic reconnect required for Core; offline sync occurs at login.

# 8. File Transfer

Separate authenticated TLS connection. Max file 100 MB. Stream directly to temporary file without loading all bytes in RAM; validate size/type and access, compute SHA-256, move to partitioned permanent storage by storage ID prefix, persist metadata and create attachment message. On failed upload, delete temp; on metadata failure, cleanup or reconcile orphan file.

Download validates conversation permission and streams bytes over TLS. SHA-256 is an integrity check, not authentication; TLS and authorization remain required. Upload resume/chunk-state deferred.

# 9. Error Handling & Logging

| Error code      | Meaning                   |
|-----------------|---------------------------|
| INVALID_REQUEST | Bad payload/validation    |
| UNAUTHENTICATED | No valid session          |
| NOT_AUTHORIZED  | No permission             |
| NOT_FOUND       | Missing resource          |
| ALREADY_EXISTS  | Duplicate entity/request  |
| RATE_LIMITED    | Too many requests         |
| FILE_TOO_LARGE  | Over 100 MB               |
| INTERNAL_ERROR  | Unexpected server failure |

Use Microsoft.Extensions.Logging; structured logs with correlation IDs. Log lifecycle, authentication outcomes, DB/file errors and exceptions, but never plaintext passwords, tokens or private message content. Unexpected exceptions return safe generic error to client.

# 10. Testing Design

| Type | Coverage |
|----|----|
| Unit | AuthenticationService, FriendService, MessagingService, GroupService, HistoryService, FileTransferService |
| Protocol | Framing, length limits, typed serialization, request correlation, error contracts |
| Integration | PostgreSQL transactions, unique constraints, TLS client/server, file transfer, offline sync |
| Security | Certificate rejection, authorization, blocking, rate limits, unsafe file handling |
| Load | 50 concurrent connected users; message delivery target \<=1 s on defined stable test network |

Testing framework: xUnit for new tests, but preserve existing tests if another framework is already in use. Use fakes/mocks for Core dependencies; real PostgreSQL in integration tests. Definition of Done: implemented, tested, documented and demonstrated.

# 11. Approved design decisions

| ID      | Approved decision                                  | Choice |
|---------|----------------------------------------------------|--------|
| SDD-001 | Feature-based organization inside layered projects | B      |
| SDD-002 | Hybrid settings storage                            | B      |
| SDD-003 | Friend request cooldown 24 hours                   | B      |
| SDD-004 | Invitee accepts before admin approval              | B      |
| SDD-005 | TEXT / ATTACHMENT types                            | B      |
| SDD-006 | Entity Framework Core                              | A      |
| SDD-007 | Strongly typed protocol contracts                  | B      |
| SDD-008 | Handler registry dispatcher                        | B      |
| SDD-009 | Single client receive loop                         | B      |
| SDD-010 | In-memory sessions                                 | A      |
| SDD-011 | Session until logout/disconnect                    | A      |
| SDD-012 | Partial user search                                | B      |
| SDD-013 | 4,000-character message limit                      | B      |
| SDD-014 | 50 group members                                   | A      |
| SDD-015 | Soft delete group                                  | B      |
| SDD-016 | Keyset pagination                                  | B      |
| SDD-017 | Unread derived from last-read cursor               | B      |
| SDD-018 | Size + SHA-256 file integrity                      | B      |
| SDD-019 | Partitioned storage directories                    | B      |
| SDD-020 | Built-in .NET logging                              | A      |
| SDD-021 | xUnit new tests                                    | A      |

# 12. Implementation sequencing and design cautions

• First stabilize current build, schema, TLS and existing tests; then introduce projects and dependency boundaries incrementally.

• EF Core adoption requires migration baseline from existing Npgsql schema without deleting user data.

• SRS v1.1 and SAD v1.0 predate later approved changes: direct stranger messaging, group invitation approval/history policy, and hybrid local settings. Treat those later decisions as superseding conflicting older text; synchronize source documents in the next documentation maintenance pass.

• Private conversation uniqueness, group last-admin rule and file/database consistency need transactional implementation and race-condition tests.

• Review P0 vs P1 before coding each feature. No E2EE or MLS.
