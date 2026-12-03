Software Requirements Specification (SRS) v1.1 \| Academic Edition

Status: Approved baseline \| Platform: Windows desktop \| Source: jointly reviewed requirements

# 1. Introduction

## 1.1 Purpose

Tài liệu xác định functional và non-functional requirements làm cơ sở cho Software Architecture, Detailed Design, implementation, testing và đánh giá đồ án.

## 1.2 Project overview

SecureChatApp là ứng dụng nhắn tin desktop C#/.NET 8/WPF theo mô hình Client-Server, hoạt động qua Internet, hỗ trợ tài khoản, bạn bè, private/group chat, file sharing, lịch sử, presence, notifications và settings. TLS bảo vệ dữ liệu khi truyền. Không triển khai End-to-End Encryption (E2EE).

## 1.3 Objectives

| ID     | Objective                             |
|--------|---------------------------------------|
| OBJ-01 | Real-time messaging                   |
| OBJ-02 | Private and group chat                |
| OBJ-03 | Authentication and account management |
| OBJ-04 | Friends and blocking                  |
| OBJ-05 | File sharing                          |
| OBJ-06 | Persistent history                    |
| OBJ-07 | Internet operation                    |
| OBJ-08 | TLS transport security                |
| OBJ-09 | Maintainable architecture             |
| OBJ-10 | Tests and documentation               |

## 1.4 Scope and priorities

| Priority | Meaning                                         |
|----------|-------------------------------------------------|
| P0       | Bắt buộc trong Core Release                     |
| P1       | Enhancements sau Core                           |
| P2       | Deferred, ngoài phạm vi đồ án                   |
| Removed  | E2EE, MLS, advanced cryptographic key lifecycle |

Không phát triển mobile/web client, multi-device, voice/video calls hoặc commercial-scale infrastructure.

## 1.5 Technology constraints

| Component | Choice |
|----|----|
| Language / runtime | C# / .NET 8 |
| Desktop | WPF, Windows |
| Architecture | Client-Server; MVVM + Layered Client; Modular Monolith Server |
| Communication | TCP + TLS + JSON, length-prefixed control messages |
| Database | PostgreSQL |
| File storage | Server file system; separate TLS file-transfer connection |

## 1.6 Intended users

Regular User: account/profile, friends, messaging, groups, media, history and preferences. System Operator: configuration, logging, migrations and basic troubleshooting. No admin dashboard required.

# 2. System Overview

Client UI interacts with a centralized Chat Server over TLS. Server authenticates sessions, authorizes every protected operation, stores messages and metadata in PostgreSQL, routes real-time events and handles file upload/download to server file storage.

| Component | Responsibility |
|----|----|
| Client | WPF UI, network client, local preferences |
| Chat Server | Authentication, authorization, message/group routing, presence, file operations |
| PostgreSQL | Accounts, relationships, conversations, messages and metadata |
| File Storage | Images, documents and attachments |

## 2.1 Subsystems

| ID     | Subsystem               |
|--------|-------------------------|
| SYS-01 | Authentication          |
| SYS-02 | User Management         |
| SYS-03 | Messaging               |
| SYS-04 | File Management         |
| SYS-05 | Notifications/Presence  |
| SYS-06 | Network Communication   |
| SYS-07 | Data Management         |
| SYS-08 | Configuration & Logging |

## 2.2 Main workflows

• Authentication: TLS connect -\> auth request -\> verify credentials -\> create server-side session -\> response.

• Messaging: authenticate -\> check friendship or group membership -\> save message -\> ACK -\> forward to online recipients; offline users fetch history on login.

• File transfer: request upload -\> server validates session, permission, size/type -\> stream file over separate TLS connection -\> store file and metadata -\> publish attachment message.

• History: authenticated request -\> authorize conversation and group membership/time bounds -\> query PostgreSQL -\> return paginated results.

## 2.3 Security boundary

TLS protects transmission; server can read message/file contents and may store messages as plaintext. Database and storage permissions, server-side authorization, password hashing and safe logging are mandatory. No E2EE or MLS.

# 3. Functional Requirements

## 3.1 Authentication & Account Management

| ID      | Functional requirement                             | Priority |
|---------|----------------------------------------------------|----------|
| AUTH-01 | Register                                           | P0       |
| AUTH-02 | Login                                              | P0       |
| AUTH-03 | Logout                                             | P0       |
| AUTH-04 | Password hashing                                   | P0       |
| AUTH-05 | Change password                                    | P1       |
| AUTH-06 | Forgot password                                    | P2       |
| AUTH-07 | Email verification                                 | P2       |
| AUTH-08 | Multi-device login                                 | P2       |
| AUTH-09 | Server-side session management; one active session | P0       |
| AUTH-10 | Login rate limiting                                | P0       |
| AUTH-11 | Two-factor authentication                          | P2       |
| AUTH-12 | Account deletion                                   | P1       |
| AUTH-13 | Device management                                  | P2       |

## 3.2 Security & Privacy

| ID     | Functional requirement           | Priority |
|--------|----------------------------------|----------|
| SEC-01 | TLS encryption                   | P0       |
| SEC-02 | Certificate validation           | P0       |
| SEC-03 | Authentication and authorization | P0       |
| SEC-04 | TLS-secured file transfer        | P0       |
| SEC-05 | Transport message integrity      | P0       |
| SEC-06 | Advanced replay protection       | P2       |
| SEC-07 | E2EE private/group chat          | Removed  |
| SEC-08 | E2EE key management              | Removed  |
| SEC-09 | E2EE key rotation                | Removed  |
| SEC-10 | E2EE local key storage           | Removed  |
| SEC-11 | Secure E2EE key backup           | Removed  |
| SEC-12 | E2EE identity verification       | Removed  |
| SEC-13 | Block user                       | P0       |
| SEC-14 | Privacy settings                 | P1       |
| SEC-15 | Hide online status               | P1       |
| SEC-16 | Hide read receipts               | P1       |
| SEC-17 | Disappearing messages            | P2       |
| SEC-18 | Personal data export             | P1       |

## 3.3 User Profile & Settings

| ID      | Functional requirement                            | Priority |
|---------|---------------------------------------------------|----------|
| USER-01 | View profile                                      | P0       |
| USER-02 | Change display name                               | P0       |
| USER-03 | Avatar upload/change/delete, JPG/PNG/WebP \<=5 MB | P0       |
| USER-04 | Edit bio                                          | P1       |
| USER-05 | Change password                                   | P1       |
| USER-06 | Dark/light theme                                  | P0       |
| USER-07 | Multilanguage                                     | P2       |
| USER-08 | Notification settings                             | P1       |
| USER-09 | Privacy settings                                  | P1       |
| USER-10 | Account settings                                  | P0       |

## 3.4 Friends & Contacts

| ID        | Functional requirement | Priority |
|-----------|------------------------|----------|
| FRIEND-01 | Search users           | P0       |
| FRIEND-02 | Send friend request    | P0       |
| FRIEND-03 | Accept request         | P0       |
| FRIEND-04 | Reject request         | P0       |
| FRIEND-05 | Cancel pending request | P1       |
| FRIEND-06 | View friends           | P0       |
| FRIEND-07 | Remove friend          | P0       |
| FRIEND-08 | Block user             | P0       |
| FRIEND-09 | Unblock user           | P0       |
| FRIEND-10 | Friend suggestions     | P2       |

## 3.5 Private Messaging

| ID      | Functional requirement                                   | Priority |
|---------|----------------------------------------------------------|----------|
| CHAT-01 | Private 1-1 chat between friends                         | P0       |
| CHAT-02 | Real-time messaging                                      | P0       |
| CHAT-03 | Conversation list                                        | P0       |
| CHAT-04 | Message timestamps                                       | P0       |
| CHAT-05 | Delivered/read status (sending/sent part of P0 workflow) | P1       |
| CHAT-06 | Typing indicator                                         | P1       |
| CHAT-07 | Reply                                                    | P1       |
| CHAT-08 | Forward                                                  | P1       |
| CHAT-09 | Reactions                                                | P1       |
| CHAT-10 | Edit own message                                         | P1       |
| CHAT-11 | Delete message                                           | P1       |
| CHAT-12 | Pin message                                              | P1       |
| CHAT-13 | Search messages                                          | P1       |

## 3.6 Group Messaging

| ID       | Functional requirement             | Priority |
|----------|------------------------------------|----------|
| GROUP-01 | Create group                       | P0       |
| GROUP-02 | Group chat                         | P0       |
| GROUP-03 | Admin adds members                 | P0       |
| GROUP-04 | Admin removes members              | P0       |
| GROUP-05 | Leave group                        | P0       |
| GROUP-06 | Admin management                   | P0       |
| GROUP-07 | Rename group                       | P1       |
| GROUP-08 | Group avatar                       | P1       |
| GROUP-09 | Admin/member permissions           | P0       |
| GROUP-10 | Invite link                        | P2       |
| GROUP-11 | Group announcement                 | P2       |
| GROUP-12 | Mentions                           | P1       |
| GROUP-13 | Group search                       | P1       |
| GROUP-14 | Ownership transfer (no owner role) | Removed  |

## 3.7 Media & File Sharing

| ID       | Functional requirement     | Priority |
|----------|----------------------------|----------|
| MEDIA-01 | Send images                | P0       |
| MEDIA-02 | Send files/documents       | P0       |
| MEDIA-03 | Send video                 | P1       |
| MEDIA-04 | Send audio files           | P1       |
| MEDIA-05 | Image preview              | P0       |
| MEDIA-06 | File download              | P0       |
| MEDIA-07 | File metadata              | P0       |
| MEDIA-08 | 100 MB file limit          | P0       |
| MEDIA-09 | Upload progress            | P1       |
| MEDIA-10 | Download progress          | P1       |
| MEDIA-11 | Media gallery              | P1       |
| MEDIA-12 | Voice recording            | P2       |
| MEDIA-13 | End-to-end file encryption | Removed  |

## 3.8 Message History & Management

| ID      | Functional requirement         | Priority |
|---------|--------------------------------|----------|
| HIST-01 | Message persistence            | P0       |
| HIST-02 | Load history                   | P0       |
| HIST-03 | Pagination                     | P0       |
| HIST-04 | Per-conversation history       | P0       |
| HIST-05 | Search history                 | P1       |
| HIST-06 | Delete for me                  | P1       |
| HIST-07 | Delete for everyone            | P1       |
| HIST-08 | Archive conversation           | P1       |
| HIST-09 | Export chat history via SEC-18 | P1       |
| HIST-10 | Advanced retention policy      | P2       |

## 3.9 Notifications & Presence

| ID      | Functional requirement          | Priority |
|---------|---------------------------------|----------|
| NOTI-01 | Online/offline status           | P0       |
| NOTI-02 | Last seen                       | P1       |
| NOTI-03 | In-app new message notification | P0       |
| NOTI-04 | Unread count                    | P0       |
| NOTI-05 | Read receipts                   | P1       |
| NOTI-06 | Delivery status                 | P1       |
| NOTI-07 | Mute conversation               | P1       |
| NOTI-08 | Windows desktop notification    | P1       |
| NOTI-09 | Mention notification            | P1       |
| NOTI-10 | Do not disturb                  | P2       |

## 3.10 Utilities & UX

| ID      | Functional requirement          | Priority |
|---------|---------------------------------|----------|
| UTIL-01 | Emoji picker                    | P1       |
| UTIL-02 | Link detection                  | P0       |
| UTIL-03 | Link preview                    | P1       |
| UTIL-04 | Copy message                    | P0       |
| UTIL-05 | Copy file link                  | P1       |
| UTIL-06 | Drag-and-drop file              | P1       |
| UTIL-07 | Keyboard shortcuts              | P1       |
| UTIL-08 | Pin conversation                | P1       |
| UTIL-09 | Search conversations            | P0       |
| UTIL-10 | Context-aware auto scroll       | P0       |
| UTIL-11 | Resizable responsive desktop UI | P0       |
| UTIL-12 | Dark/light theme                | P0       |
| UTIL-13 | Message draft                   | P1       |
| UTIL-14 | Stickers/GIFs                   | P2       |

## 3.11 Network & Connectivity

| ID     | Functional requirement   | Priority |
|--------|--------------------------|----------|
| NET-01 | Internet connectivity    | P0       |
| NET-02 | Public server deployment | P0       |
| NET-03 | Domain configuration     | P1       |
| NET-04 | Trusted TLS certificate  | P0       |
| NET-05 | Automatic reconnection   | P1       |
| NET-06 | Connection timeout       | P0       |
| NET-07 | Heartbeat                | P1       |
| NET-08 | Offline message delivery | P0       |
| NET-09 | Message synchronization  | P0       |
| NET-10 | Retry mechanism          | P1       |
| NET-11 | Network error handling   | P0       |
| NET-12 | Multi-device sync        | P2       |

## 3.12 Administration & Maintenance

| ID       | Functional requirement   | Priority |
|----------|--------------------------|----------|
| ADMIN-01 | Server logging           | P0       |
| ADMIN-02 | Error handling           | P0       |
| ADMIN-03 | Database migration       | P0       |
| ADMIN-04 | Database backup          | P1       |
| ADMIN-05 | Configuration management | P0       |
| ADMIN-06 | Health monitoring        | P1       |
| ADMIN-07 | User reports             | P2       |
| ADMIN-08 | Admin dashboard          | P2       |
| ADMIN-09 | Account suspension       | P2       |
| ADMIN-10 | Audit logging            | P1       |
| ADMIN-11 | Automatic update         | P2       |
| ADMIN-12 | Crash reporting          | P2       |

## 3.13 Cross-cutting Business Rules

• Username unique and immutable; display name editable. Only account owner edits profile.

• Friend requests cannot target self, duplicate pending, existing friends or blocked users. Friendship is mutual. Only friends can exchange private messages; removing friendship retains history.

• Each group has at least one Admin; creator becomes Admin. Admins have equal permissions and may appoint/remove admins, remove members and delete group. Last admin cannot leave or be demoted without replacement. Members may send/read/leave.

• New group members see history only from joining; removed members cannot retrieve further group history. All history access is server-authorized.

• Server persists message before ACK; duplicate retry must not create duplicate messages. Sending/sent in Core; delivered/read in P1.

• Delete for me only hides locally for that account; recall changes shared message state but cannot erase external copies.

• Attachments: separate TLS connection, server filesystem blobs, PostgreSQL metadata, max 100 MB; validate file type/size and safe filename, enforce conversation authorization.

• Presence and unread state are server-maintained. Notification settings affect alerts, not delivery.

• Data export includes only authorized personal data and history; no E2EE decryption needed.

# 4. Security Requirements

| ID    | Requirement                                        | Priority |
|-------|----------------------------------------------------|----------|
| SR-01 | TLS transport security                             | P0       |
| SR-02 | Server certificate validation                      | P0       |
| SR-03 | Authenticated access                               | P0       |
| SR-04 | Server-side authorization for protected operations | P0       |
| SR-05 | Secure salted password hashing                     | P0       |
| SR-06 | Login rate limiting                                | P0       |
| SR-07 | Server-side session management                     | P0       |
| SR-08 | Safe upload validation and limits                  | P0       |
| SR-09 | No secrets/passwords in logs                       | P0       |
| SR-10 | Protect database credentials                       | P0       |
| SR-11 | Protect database backups                           | P1       |
| SR-12 | Audit sensitive operations                         | P1       |

No E2EE. Server may access message plaintext; TLS protects transport, not database contents. Least-privilege database access, protected storage and no secret leakage in logs remain mandatory.

# 5. Non-functional Requirements

| ID          | Requirement                                              |
|-------------|----------------------------------------------------------|
| NFR-PERF-01 | Message delivery \<=1 s on stable test network           |
| NFR-PERF-02 | Login response \<=3 s                                    |
| NFR-PERF-03 | 50 history messages load \<=2 s                          |
| NFR-PERF-04 | Support 50 concurrent users in defined demo environment  |
| NFR-PERF-05 | UI must not block on network operations                  |
| NFR-PERF-06 | Max attachment 100 MB                                    |
| NFR-REL-01  | Persisted messages survive server restart                |
| NFR-REL-02  | No crash on ordinary network failures                    |
| NFR-REL-03  | No duplicate messages during sync                        |
| NFR-REL-04  | Controlled file/database/disconnect errors               |
| NFR-USE-01  | Clear UI, errors, connection status and themes           |
| NFR-MAIN-01 | MVVM Client; Modular Monolith Server; layered separation |
| NFR-MAIN-02 | Unit tests, database migrations, README, SRS/SAD/SDD     |
| NFR-COMP-01 | Windows WPF/.NET 8 client; .NET 8 server; PostgreSQL     |

Performance figures are acceptance targets for a defined test environment, not universal Internet guarantees.

# 6. System Constraints

| ID     | Constraint                                          |
|--------|-----------------------------------------------------|
| CON-01 | Windows Desktop only                                |
| CON-02 | No mobile or web client                             |
| CON-03 | No multi-device login                               |
| CON-04 | No E2EE / MLS                                       |
| CON-05 | No voice/video calls                                |
| CON-06 | No commercial-scale deployment requirement          |
| CON-07 | P0 required for Core Release; P1 later; P2 deferred |
| CON-08 | C#/.NET 8, WPF, TCP/TLS/JSON, PostgreSQL            |
| CON-09 | Server file storage and separate TLS file transfer  |
| CON-10 | Reuse existing codebase where practical             |

# 7. Acceptance Criteria & Verification

| ID        | Core acceptance criterion                         |
|-----------|---------------------------------------------------|
| AC-SYS-01 | Register and login successfully                   |
| AC-SYS-02 | Two Windows clients connect via Internet          |
| AC-SYS-03 | Search and add friends                            |
| AC-SYS-04 | Friends exchange private messages                 |
| AC-SYS-05 | Create and join group chat                        |
| AC-SYS-06 | Admin adds/removes group members                  |
| AC-SYS-07 | Send and view images                              |
| AC-SYS-08 | Upload and download documents                     |
| AC-SYS-09 | Persist and paginate conversation history         |
| AC-SYS-10 | Receive missed messages after login               |
| AC-SYS-11 | Show online/offline presence                      |
| AC-SYS-12 | Show unread count                                 |
| AC-SYS-13 | Edit profile/avatar                               |
| AC-SYS-14 | Switch dark/light theme                           |
| AC-SYS-15 | Reject unauthorized operations                    |
| AC-SYS-16 | Use TLS for all client-server connections         |
| AC-SYS-17 | Persist data after server restart                 |
| AC-SYS-18 | Handle ordinary network failures without crashing |

## 7.1 Verification

Methods: Unit Testing, Integration Testing, System Testing, Security Testing (TLS/auth/authorization), Performance Testing and Manual WPF UI Testing. Each requirement ID must be traceable to design and test cases.

## 7.2 Definition of Done

Requirement and design reviewed; implementation completed; relevant tests pass; no known critical defects; documentation updated; demonstrated in target environment.

# Appendix A: Approved decisions

| Decision            | Approved value                                     |
|---------------------|----------------------------------------------------|
| Security            | TLS, authentication, authorization; no E2EE        |
| Group roles         | Admin and Member only, equal admins                |
| Private chat        | Friends only                                       |
| File size           | 100 MB                                             |
| Concurrency         | 50 users                                           |
| Auto reconnect      | P1                                                 |
| Core administration | Logging, error handling, configuration, migrations |
| Data export         | P1; HIST-09 via SEC-18                             |
