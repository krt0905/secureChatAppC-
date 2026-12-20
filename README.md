# Secure Chat App

A secure real-time chat application in **C# / .NET 8**: a console server and a WPF desktop client communicating over **TLS-encrypted TCP** with a custom length-prefixed JSON protocol, backed by **PostgreSQL**.

**Features:** account registration/login (PBKDF2-SHA256, 600k iterations) · global chat · private 1-1 chat with bidirectional blocking · group chat (invitations, admin approval, roles, max 3 admins / 50 members, add/remove/leave/transfer-admin/ban/unban/dissolve with durable system-event messages) · file & avatar attachments (SHA-256 integrity, chunked TLS transfer) · image/file/link gallery sidebar · message reactions (Twemoji) · single & bulk message deletion (delete-for-me / recall-for-everyone) · emoji messaging (Messenger-style composer, full-color Twemoji catalog, picker) · system event messages with persisted timestamps · unread counters · conversation list · conversation hide · per-user history deletion boundary · keyset-paginated history · light/dark themes · TLS 1.2/1.3 with optional dev certificate pinning.

---

## 0. Quick Start (one script)

Everything below — build, database, migrations, TLS certificate, server, two clients — is automated in **`run-dev.ps1`**:

```powershell
.\run-dev.ps1
```

The script opens **3 windows**: 1 server (ports 5000 chat + 5001 file transfer) and 2 WPF clients. Register two accounts and start chatting.

| Option | Effect |
|---|---|
| `-SkipBuild` | Skip the solution build |
| `-SkipDb` | Skip the PostgreSQL check + EF migrations |
| `-SkipServer` | Only build/DB/cert — start nothing |
| `-NewCert` | Regenerate the TLS certificate (when the PFX password is lost) |

The script reads its PostgreSQL settings from the configuration block at the top of the file (`$DbPassword` etc. — adjust to your environment). The generated PFX password is saved to `certs/pfx-password.txt` (git-ignored) and reloaded automatically on later runs.

To open **more clients** (for group-chat testing), run in a new terminal:

```powershell
$env:CHATAPP_TLS_PIN_SHA256 = (Get-Content "$PWD\certs\server.cer" -Raw | Out-Null; $c = New-Object System.Security.Cryptography.X509Certificates.X509Certificate2("$PWD\certs\server.cer"); $s = [System.Security.Cryptography.SHA256]::Create(); try { ($s.ComputeHash($c.RawData) | ForEach-Object { $_.ToString('x2') }) -join '' } finally { $s.Dispose(); $c.Dispose() })
dotnet run --project src/Chat.Client.Wpf
```

---

## 0.1 Manual Setup (step by step)

If you prefer to run each step yourself:

**1. Build**

```powershell
dotnet build ChatApp.sln -p:EnableWindowsTargeting=true --nologo -v q
```

**2. PostgreSQL + schema**

Start PostgreSQL (Docker: `docker compose up -d`, or a local install), then apply the EF migrations:

```powershell
$env:CHATAPP_DB = 'Host=localhost;Port=5432;Database=securechat_dev;Username=postgres;Password=<your-password>'
dotnet tool install --global dotnet-ef   # first time only
dotnet ef database update --project src/Chat.Server.Infrastructure --startup-project src/Chat.Server.Infrastructure
```

**3. TLS dev certificate** (skip if `certs/server.pfx` already exists)

```powershell
dotnet run --project src/PfxDiagnostic
# prints: PFX password: <random>  — save it
```

**4. TLS pin** (SHA-256 of the certificate, used by clients)

```powershell
$cert = New-Object System.Security.Cryptography.X509Certificates.X509Certificate2("$PWD\certs\server.cer")
$sha = [System.Security.Cryptography.SHA256]::Create()
($sha.ComputeHash($cert.RawData) | ForEach-Object { $_.ToString('x2') }) -join ''
$sha.Dispose(); $cert.Dispose()
```

**5. Server** (ports 5000 chat TLS + 5001 file-transfer TLS)

```powershell
$env:CHATAPP_DB            = 'Host=localhost;Port=5432;Database=securechat_dev;Username=postgres;Password=<your-password>'
$env:CHATAPP_PFX_PATH      = "$PWD\certs\server.pfx"
$env:CHATAPP_PFX_PASSWORD  = '<pfx-password-from-step-3>'
$env:CHATAPP_AVATAR_DIR    = "$PWD\server-storage\avatars"
$env:CHATAPP_ATTACHMENT_DIR = "$PWD\server-storage\attachments"
dotnet run --project src/Chat.Server
# wait for: [SERVER] Listening on port 5000 (TLS required)
```

**6. Client(s)** — one terminal per client window

```powershell
$env:CHATAPP_TLS_PIN_SHA256 = '<pin-from-step-4>'
dotnet run --project src/Chat.Client.Wpf
```

> The client connects to `127.0.0.1:5000` (hardcoded in `MainWindow.xaml.cs`). Without `CHATAPP_TLS_PIN_SHA256` the client falls back to OS certificate validation, which rejects the self-signed dev certificate — always set the pin in development.

### Server environment variables

| Variable | Required | Purpose |
|---|---|---|
| `CHATAPP_DB` | yes | PostgreSQL connection string |
| `CHATAPP_PFX_PATH` | yes | Path to the TLS certificate (PFX) |
| `CHATAPP_PFX_PASSWORD` | yes | PFX password |
| `CHATAPP_TRANSFER_PORT` | no | File-transfer port (default 5001) |
| `CHATAPP_AVATAR_DIR` | no | Avatar storage root (default `%ProgramData%\SecureChatApp\avatars`) |
| `CHATAPP_ATTACHMENT_DIR` | no | Attachment storage root (default `%ProgramData%\SecureChatApp\attachments`) |

### Client environment variables

| Variable | Required | Purpose |
|---|---|---|
| `CHATAPP_TLS_PIN_SHA256` | dev only | SHA-256 fingerprint the server certificate must match (dev-only pinning; production uses OS validation) |

### Running the tests

```powershell
# Unit tests (no database needed)
dotnet test Tests/UnitTests/Chat.Protocol.Tests/Chat.Protocol.Test.csproj --no-build --nologo
dotnet test Tests/UnitTests/Chat.Client.Tests/Chat.Client.Tests.csproj --no-build --nologo

# Integration tests (require a real PostgreSQL test database)
$env:CHATAPP_TEST_DB = 'Host=localhost;Port=5432;Database=securechat_test;Username=postgres;Password=<your-password>'
dotnet test Tests/IntegrationTests/Chat.Server.Tests/Chat.Server.Tests.csproj --no-build --nologo
```

> **Note:** stop all running `Chat.Server` / `Chat.Client.Wpf` processes before rebuilding — they lock the output DLLs (MSB3027).

---

## 1. Top-Level Design

```
+----------------+  TLS :5000 (chat)  +----------------+  EF Core  +--------------+
|  Chat Client   | <----------------> |  Chat Server   | <-------> |  PostgreSQL  |
|  (WPF, .NET 8) |  TLS :5001 (files) |  (console app) |           |  accounts,   |
|                | <----------------> |                |           |  messages,   |
+----------------+  chunked binary   +----------------+           |  groups, ... |
                                                                     +--------------+
```

- **Chat Client** — WPF desktop app. Connects over TLS, handles login/register UI, and renders global chat, private chats, groups, friends/blocking, attachments, avatars, and unread badges.
- **Chat Server** — console app. Terminates TLS on two ports (5000 chat, 5001 file transfer), authenticates users, authorizes and persists every message, then delivers it point-to-point.
- **PostgreSQL** — single source of truth for accounts, conversations, memberships, messages, attachments, friendships/blocking, and profiles. The server only delivers a message **after** it is durably saved.

---

## 2. Architecture

```mermaid
flowchart TB
    subgraph Client["Chat.Client.Wpf"]
        MW["MainWindow<br/>(login)"]
        CW["ChatWindow<br/>(global chat hub)"]
        CV["ConversationView<br/>(embedded conversation workspace:<br/>history, gallery sidebar, reactions,<br/>deletion, system events)"]
        EC["EmojiComposer +<br/>EmojiPickerBuilder<br/>(Twemoji catalog)"]
        PW["PrivateChatWindow /<br/>GroupChatWindow /<br/>FriendListWindow /<br/>ConversationListWindow"]
        CC["TlsChatConnection<br/>(TLS + framing + request correlation)"]
        FT["FileTransferClient<br/>(chunked upload/download)"]
        MW -->|"transfers live connection"| CW
        CW --> CV
        CV --> EC
        CW --> PW
        CW --> CC
        PW --> CC
        PW --> FT
    end

    subgraph Protocol["Chat.Protocol (shared library)"]
        MF["MessageFraming<br/>[4-byte length][JSON]"]
        CM["ChatMessage<br/>{ type, requestId, payload }"]
    end

    subgraph Server["Chat.Server"]
        L["TcpListener :5000"]
        TLS["SslStream — TLS 1.2/1.3"]
        MD["MessageDispatcher<br/>(one handler per message type)"]
        CS["ClientSession<br/>(bounded write queue + send loop)"]
        HUB["ChatHub / SessionManager<br/>(online users, delivery, presence)"]
        AUTH["AuthenticationService<br/>+ PasswordHasher + AuthValidation"]
        GDC["GroupDeliveryCoordinator<br/>+ GroupEventPublisher"]
        ATS["AttachmentTransferServer :5001"]
        L --> TLS --> MD
        MD <--> CS
        MD --> AUTH
        MD <--> HUB
        MD --> GDC
        MD <--> REPO["Repositories<br/>(src/Chat.Server.Core contracts)"]
        HUB --> CS
        ATS --> REPO
    end

    INFRA["Chat.Server.Infrastructure<br/>(EF Core implementations)"]
    DB[("PostgreSQL<br/>accounts · conversations · messages<br/>attachments · friendships · groups")]
    DISK[("Disk storage<br/>attachments · avatars")]

    CC <-->|"TLS + framed JSON :5000"| TLS
    FT <-->|"TLS chunked binary :5001"| ATS
    CC -.-> MF
    MF --- CM
    REPO --> INFRA
    INFRA --> DB
    INFRA --> DISK
```

### Component explanation

| Component | Role |
|---|---|
| **MainWindow / ChatWindow** | WPF UI. `MainWindow` collects credentials; after a successful login it *transfers the live connection* to `ChatWindow` (no reconnect), which is the hub for opening private chats, groups, friends, and the conversation list. All conversation rendering (history, live pushes, reactions, deletion, system events, gallery sidebar) is hosted in the embedded `ConversationView` workspace. |
| **TlsChatConnection** | Client-side network core: TLS handshake (with optional dev certificate pinning), one receive-loop task, a write lock, and a `requestId → TaskCompletionSource` map that turns async socket replies into `await`-able calls. |
| **Chat.Protocol** | The only code shared by client and server — the message envelope, framing rules, and typed contracts. Sharing it guarantees both sides agree on the wire format. |
| **TcpListener + SslStream** | Entry point. Accepts TCP connections on port 5000 and upgrades each to TLS 1.2/1.3 using a PFX certificate before any data is exchanged. |
| **MessageDispatcher + IMessageHandler** | Routes each framed message to exactly one registered handler — one message type per handler (auth, global chat, private chat, groups, friends/blocking, files/avatars, unread counters, profiles). Handlers are DI-registered in `ServerServiceConfig.cs`. |
| **ClientSession** | Represents one connected user: identity state (atomic, set-once) plus a bounded channel (100 messages) drained by a dedicated send-loop task. |
| **ChatHub / SessionManager** | Registry of online users (`ConcurrentDictionary`, one connection per account). Delivers point-to-point pushes and presence changes; evicts clients whose queue is full. |
| **GroupDeliveryCoordinator / GroupEventPublisher** | Fan-out of group messages to members and pushes of group-management events (invitations, approvals, role changes, removals, bans, admin transfers, dissolution). Durable events are persisted as SYSTEM message rows with a deterministic `operationId` in a separate post-commit transaction, so they replay via history on reconnect. |
| **AttachmentTransferServer** | Second TLS listener on port 5001. Chunked attachment/avatar upload and download, authorized by one-time tokens issued over the chat channel; SHA-256 integrity verification; staging → promotion with compensation on failure. |
| **AuthenticationService / AuthValidation / PasswordHasher** | Registration and login logic: input validation, PBKDF2-SHA256 hashing (600k iterations, per-user salt), constant-time verification, per-account login rate limiting. |
| **Repositories (EF Core)** | `src/Chat.Server.Infrastructure` implements the `src/Chat.Server.Core` contracts over PostgreSQL. Authorization-sensitive writes (private text, group sends, attachment persists) run in ONE transaction with a `FOR SHARE` lock on the conversation row — COMMIT is the authorization linearization point; blocking operations take `FOR UPDATE` on the same row. Private sends are idempotent via `operationId`. |

---

## 3. Sequence Diagram — Login and First Private Message

```mermaid
sequenceDiagram
    actor U as User
    participant C as Client
    participant S as Server
    participant H as ChatHub
    participant DB as PostgreSQL
    participant O as Other Client

    U->>C: username + password
    C->>S: auth.login { requestId }
    S->>DB: SELECT account, verify PBKDF2 hash
    S-->>C: auth.result { authenticated }
    S->>H: TryJoin (one connection per account)
    S-->>C: presence.list { online users }
    S->>O: presence.changed { alice, online }

    U->>C: types "hi" to bob
    C->>S: private.send { to, text, operationId }
    S->>DB: BEGIN; FOR SHARE conversation row; re-check block; INSERT message; COMMIT
    alt saved
        S->>DB: message persisted
        S->>O: private.receive { push }
        S-->>C: private.result { ok }
    else bob blocked alice
        S-->>C: private.result { blocked } (nothing persisted)
    end
```

**What's happening:** the client sends credentials inside an already-established TLS session; the server verifies them against PostgreSQL and joins the session to the hub. A private message is **persisted first** — inside the same transaction that re-checks the block policy — then delivered point-to-point. The `operationId` makes retries idempotent (a duplicate returns the original result instead of creating a second row). Global chat (`chat.send`) works the same way but broadcasts to every online session; group messages fan out via `GroupDeliveryCoordinator` after the same authorize-and-persist transaction.

---

## 4. TLS Handshake

```mermaid
sequenceDiagram
    participant C as Client
    participant S as Server

    C->>S: TCP connect :5000
    Note over C,S: TCP three-way handshake
    C->>S: ClientHello (TLS versions, cipher suites, random)
    S->>C: ServerHello (chosen TLS 1.2/1.3, cipher)
    S->>C: Certificate (X.509 from PFX file)
    S->>C: ServerHelloDone
    C->>C: validate certificate (chain + hostname)
    C->>S: KeyExchange / premaster secret
    C->>S: Finished
    S->>C: Finished
    Note over C,S: symmetric session keys derived —<br/>all further data is encrypted
    C->>S: first protocol frame (auth.login …)
```

**What's happening:** before any chat data flows, the client and server negotiate TLS 1.2/1.3. The server presents its X.509 certificate (loaded from a PFX file via environment variables); the client validates the chain and hostname, both sides derive symmetric session keys, and everything afterwards is encrypted. The server **refuses to create a session** unless the stream is authenticated *and* encrypted — plaintext clients cannot connect at all.

---

## 5. Network Stack

```mermaid
flowchart TB
    L5["<b>Layer 5 · Application</b><br/>login / chat / history logic"]
    L4["<b>Layer 4 · Envelope</b><br/>{ type, requestId, payload }"]
    L3["<b>Layer 3 · Framing</b><br/>[4-byte length] + JSON"]
    L2["<b>Layer 2 · TLS</b><br/>encryption + certificate"]
    L1["<b>Layer 1 · TCP</b><br/>reliable byte stream :5000"]

    L5 --> L4 --> L3 --> L2 --> L1

    style L5 fill:#4472c4,color:#fff
    style L4 fill:#5b9bd5,color:#fff
    style L3 fill:#70ad47,color:#fff
    style L2 fill:#ed7d31,color:#fff
    style L1 fill:#a5a5a5,color:#fff
```

| Layer | Question it answers | Implementation |
|---|---|---|
| **5 · Application** | What should we do with this message? | `MessageDispatcher` + handlers, `ChatHub` — auth, chat routing, groups, files, unread, history |
| **4 · Envelope** | What kind of message is this? | `ChatMessage` — `type` routes the message, `requestId` correlates replies |
| **3 · Framing** | Where does one message end? | `MessageFraming` — TCP is a byte stream, so a length prefix slices it into messages |
| **2 · TLS** | Can anyone on the wire read this? | `SslStream` — encryption, integrity, server authentication (ports 5000 and 5001) |
| **1 · TCP** | Will the bytes actually arrive? | `TcpListener`/`TcpClient` — ordered, loss-free delivery |

### Message frame

```
+----------------+---------------------------+
| 4 bytes        | N bytes                   |
| length (BE)    | UTF-8 JSON body           |
+----------------+---------------------------+
```

| Field | Size | Purpose |
|---|---|---|
| **length** | 4 bytes, big-endian | Number of bytes in the JSON body. Validated **before** allocation (max 1 MiB) so a malicious length can't cause an out-of-memory. |
| **JSON body** | `length` bytes | The `ChatMessage` envelope: `type` (verb, e.g. `chat.send`), `requestId` (GUID to match replies), `payload` (message-specific data). |

---

## 6. Source Files and Their Roles

| File | Role |
|---|---|
| `src/Chat.Protocol/chatMessage.cs` | Message envelope: `Type`, `RequestId`, `Payload` (raw JSON). |
| `src/Chat.Protocol/MessageFraming.cs` | Reads/writes length-prefixed frames; size validation, partial-read handling. |
| `src/Chat.Protocol/Contracts.cs` | Typed request/response records for every message family (auth, chat, private, groups, friends, files, unread, reactions, deletion, conversations). |
| `src/Chat.Protocol/EmojiCatalogData.cs` / `EmojiSequences.cs` | Emoji catalog (1,906 Twemoji sequences, no skin-tone variants) and sequence lookup used by both the composer picker and message rendering. |
| `src/Chat.Server/server.cs` | Entry point: config from env vars, TLS setup, accept loop, DI container wiring. |
| `src/Chat.Server/ServerServiceConfig.cs` | DI registration: repositories, services, and one handler per message type. |
| `src/Chat.Server/Handlers/MessageDispatcher.cs` | Routes each framed message to its registered `IMessageHandler`; enforces authentication requirements. |
| `src/Chat.Server/Handlers/` | One handler per message type: auth (`AuthMessageHandler`, `RegisterMessageHandler`), global chat (`ChatMessageHandler`, `HistoryMessageHandler`), private chat (`PrivateMessageHandler`, `PrivateHistoryHandler`), groups (`GroupsCreateHandler`, `GroupInviteHandler`, `GroupSendMessageHandler`, `GroupHistoryHandler`, …), friends/blocking (`FriendRequestMessageHandler`, `BlockUserMessageHandler`, …), files/avatars (`FileUploadTokenMessageHandler`, `AvatarUploadTokenMessageHandler`, …), unread (`UnreadCountHandler`, `MarkReadHandler`, `ConversationsListHandler`, `ConversationsHideHandler`), profiles (`UserProfileMessageHandler`, `UserSearchMessageHandler`), reactions/deletion (`ReactionMessageHandler`, `MessagesDeleteHandler`), gallery (`MessagesGalleryHandler`), group management (`GroupBanHandler`, `GroupUnbanHandler`, `GroupsTransferAdminHandler`, `GroupsListBansHandler`, `GroupReviewInvitationHandler`, `GroupRespondInvitationHandler`). |
| `src/Chat.Server/ClientSession.cs` | One connected client: set-once identity, bounded send queue, send-loop task, disposal. |
| `src/Chat.Server/ChatHub.cs` / `SessionManager.cs` | Online-user registry; join/leave, point-to-point delivery, presence list, slow-client eviction. |
| `src/Chat.Server/GroupDeliveryCoordinator.cs` / `GroupEventPublisher.cs` | Group message fan-out and group-management event pushes (invitations, approvals, role changes). |
| `src/Chat.Server/LoginRateLimiter.cs` | Per-account login throttling. |
| `src/Chat.Server/FileTransfer/AttachmentTransferServer.cs` | TLS listener on port 5001: chunked attachment upload/download with authorization, staging/promotion and compensation. |
| `src/Chat.Server/FileTransfer/` (support) | `AttachmentAuthorizationService` (token validation), `FileTransferTokenService` (one-time tokens), `TransferAdmissionPolicy` / `TransferTimeoutPolicy` (limits), `AttachmentOrphanReconciler` (cleanup). |
| `src/Chat.Server.Core/Auth/` | `AuthenticationService` (register/login orchestration), `PasswordHasher` (PBKDF2-SHA256, 600k iterations, constant-time compare), `AuthValidation` (username/password policy), `IAccountRepository` contract. |
| `src/Chat.Server.Core/IMessageRepository.cs` | Persistence contracts: private/group/attachment saves with in-transaction authorization (FOR SHARE pattern), history pages, read cursors. |
| `src/Chat.Server.Core/` (other contracts) | `IConversationRepository`, `IGroupRepository`, `IGroupInvitationRepository`, `IFriendRepository`, `IUserProfileRepository`, `IAttachmentStorage`, `IFileTransferTokenService`, … |
| `src/Chat.Server.Infrastructure/ChatDbContext.cs` | EF Core model: accounts, conversations, memberships, messages, attachments, friendships/blocking, group join requests, user profiles. |
| `src/Chat.Server.Infrastructure/Ef*.cs` | EF Core implementations of the Core contracts (`EfMessageRepository`, `EfAccountRepository`, `EfGroupRepository`, …) — authorization-sensitive writes run in ONE transaction with a `FOR SHARE` lock on the conversation row; COMMIT is the authorization linearization point; blocking takes `FOR UPDATE` on the same row. |
| `src/Chat.Server.Infrastructure/FileSystem*Storage.cs` | Attachment/avatar storage on disk (content-addressed, SHA-256 verified). |
| `src/Chat.Server.Infrastructure/Migrations/` | EF Core migrations (schema is created/updated by `dotnet ef database update`, never by hand-edited SQL). |
| `src/Chat.Client.Wpf/MainWindow.xaml.cs` | Login window: TLS connect (with dev pinning), register/login, transfers connection to chat window. |
| `src/Chat.Client.Wpf/ChatWindow.xaml.cs` | Main chat hub: global chat, online-user list, opens private/group/friend windows, notification lines, unread badges, and the sole subscriber for server pushes (presence, private/group messages, group events, reaction/deletion updates). |
| `src/Chat.Client.Wpf/ConversationView.xaml(.cs)` | Embedded conversation workspace shared by private and group chats: history rendering, live messages, system-event rows, reaction bar, message deletion/recall context menu, image/file/link gallery sidebar. |
| `src/Chat.Client.Wpf/EmojiComposer.cs` / `EmojiPickerBuilder.cs` / `EmojiPickerScrollBarStyles.xaml` | Messenger-style composer: emoji insertion (Run splitting, `InlineUIContainer` with Twemoji images), full-catalog picker with categories and search, picker scrollbar styling. |
| `src/Chat.Client.Wpf/Assets/Emoji/Catalog/` | 3,781 Twemoji PNG assets rendered inline in messages and used by the emoji picker. |
| `src/Chat.Client.Wpf/ConversationListWindow.xaml.cs` | Conversation list with unread badges; opening a conversation marks it read. |
| `src/Chat.Client.Wpf/PrivateChatWindow.xaml.cs` | Private 1-1 chat: live push, history, attachment lines (📎) with double-click download. |
| `src/Chat.Client.Wpf/Group*.xaml.cs` | Group UI: creation, entry, chat (member list, roles, invite/approve/remove/promote), invitations, approvals. |
| `src/Chat.Client.Wpf/Friend*.xaml.cs` / `BlockedListWindow.xaml.cs` | Friend requests/accept/remove; block list management (bidirectional policy for private chat). |
| `src/Chat.Client.Infrastructure/TlsChatConnection.cs` | Client network core: TLS, receive loop, write lock, request/response correlation, optional dev certificate pinning. |
| `src/Chat.Client.Infrastructure/FileTransferClient.cs` | Chunked attachment/avatar upload & download over the TLS transfer channel. |
| `src/Chat.Client.Infrastructure/DevCertificatePinning.cs` | Dev-only certificate pinning via `CHATAPP_TLS_PIN_SHA256`. |
| `src/PfxDiagnostic/Program.cs` | Generates the self-signed dev TLS certificate (`certs/server.pfx` + `.cer`) and prints the PFX password. |
| `run-dev.ps1` | One-shot dev script: build → DB/migrations → certificate → pin → server → two clients. |

*(Legacy projects excluded: `src/Chat.Client`, `src/Chat.Client.Core` — old plaintext-protocol clients, rejected by the server. Test projects excluded: `Chat.Protocol.Tests`, `Chat.Client.Tests`, `Chat.Server.Tests`.)*

---

## 7. Weaknesses and Future Work

| # | Weakness | Future work |
|---|---|---|
| 1 | **Server sees all message content** — encryption is transport-only (TLS); no end-to-end encryption. | Evaluate **end-to-end encryption** for private rooms. |
| 2 | **No liveness detection or resume** — a silently dead client (power loss, NAT timeout) holds its hub slot until a write fails; a reconnecting client must re-login and re-fetch everything. | Add a `ping`/`pong` heartbeat with idle timeouts, TCP keep-alive, and a reconnect/resume flow based on "last seen message id". |
| 3 | **No application-level notification inbox** — group/friend/invitation events are delivered as live pushes and durable SYSTEM messages, but there is no aggregated notification center; the actor is excluded from the push of its own group event (the event still appears via history), and friend/invitation state is poll-based. | Add a notification inbox aggregating system, friend, and invitation events. |
| 4 | **Registration throttling is limited** — login is rate-limited per account (`LoginRateLimiter`), but registration has no equivalent per-IP/account throttle. | Add registration throttling and account lockout. |
| 5 | **No CI** — the test suites (73 protocol / 118 client / ~1,072 server; the server integration suite requires `CHATAPP_TEST_DB`, otherwise those cases skip) run locally only. | Add CI on every push. |

### Additional known limitations

- Legacy clients (`Chat.Client`, `Chat.Client.Core`) speak the old plaintext `chat.join` protocol and are rejected by the server.
- The attachment upload status byte cannot carry the message id or the Blocked/Duplicate distinction; clients learn details via history reads.
- The open `GroupChatWindow` does not live-reload its member list on group events (events surface as notification lines in `ChatWindow`).
