# Secure Chat App

A secure real-time chat application in **C# / .NET 8**: a console server and a WPF desktop client communicating over **TLS-encrypted TCP** with a custom length-prefixed JSON protocol, backed by **PostgreSQL**.

---

## 1. Top-Level Design

```
+----------------+   TLS / TCP (port 5000)   +----------------+        SQL        +--------------+
|  Chat Client   | <-----------------------> |  Chat Server   | <---------------> |  PostgreSQL  |
|  (WPF, .NET 8) |    encrypted JSON frames  |  (console app) |   Npgsql          |  accounts,   |
|                |                           |                |                   |  messages    |
+----------------+                           +----------------+                   +--------------+
```

- **Chat Client** — WPF desktop app. Connects over TLS, handles login/register UI, displays messages, presence, and history.
- **Chat Server** — console app. Terminates TLS, authenticates users, persists messages, and broadcasts them to all online clients.
- **PostgreSQL** — single source of truth for accounts (hashed passwords) and messages. The server only broadcasts a message **after** it is saved.

---

## 2. Architecture

```mermaid
flowchart TB
    subgraph Client["Chat.Client.Wpf"]
        MW["MainWindow<br/>(login)"]
        CW["ChatWindow<br/>(chat)"]
        CC["ChatConnection<br/>(TLS + framing + request correlation)"]
        MW -->|"transfers live connection"| CW
        CW --> CC
    end

    subgraph Protocol["Chat.Protocol (shared library)"]
        MF["MessageFraming<br/>[4-byte length][JSON]"]
        CM["ChatMessage<br/>{ type, requestId, payload }"]
    end

    subgraph Server["Chat.Server"]
        L["TcpListener :5000"]
        TLS["SslStream — TLS 1.2/1.3"]
        H["HandleClientAsync<br/>(per-connection read loop)"]
        CS["ClientSession<br/>(bounded write queue + send loop)"]
        HUB["ChatHub<br/>(online users, broadcast)"]
        AUTH["AuthenticationService<br/>+ PasswordHasher + AuthValidation"]
        AR["AccountRepository"]
        MR["MessageRepository"]
        L --> TLS --> H
        H <--> CS
        H --> AUTH --> AR
        H --> MR
        H <--> HUB
        HUB --> CS
    end

    DB[("PostgreSQL<br/>accounts · messages")]

    CC <-->|"TLS + framed JSON"| TLS
    CC -.-> MF
    MF --- CM
    AR --> DB
    MR --> DB
```

### Component explanation

| Component | Role |
|---|---|
| **MainWindow / ChatWindow** | WPF UI. `MainWindow` collects credentials; after a successful login it *transfers the live connection* to `ChatWindow` (no reconnect), which renders messages, online users, and history. |
| **ChatConnection** | Client-side network core: TLS handshake, one receive-loop task, a write lock, and a `requestId → TaskCompletionSource` map that turns async socket replies into `await`-able calls. |
| **Chat.Protocol** | The only code shared by client and server — the message envelope and the framing rules. Sharing it guarantees both sides agree on the wire format. |
| **TcpListener + SslStream** | Entry point. Accepts TCP connections on port 5000 and upgrades each to TLS 1.2/1.3 using a PFX certificate before any data is exchanged. |
| **HandleClientAsync** | Per-connection read loop and protocol state machine: routes `auth.*`, `chat.send`, `history.get`; enforces authentication requirements. |
| **ClientSession** | Represents one connected user: identity state (atomic, set-once) plus a bounded channel (100 messages) drained by a dedicated send-loop task. |
| **ChatHub** | Registry of online users (`ConcurrentDictionary`, one connection per account). Broadcasts messages and presence changes; evicts clients whose queue is full. |
| **AuthenticationService / AuthValidation / PasswordHasher** | Registration and login logic: input validation, PBKDF2-SHA256 hashing (600k iterations, per-user salt), constant-time verification. |
| **AccountRepository / MessageRepository** | Data access over `NpgsqlDataSource` with parameterized SQL. Accounts (hash, salt, iterations) and messages (persist-before-broadcast, keyset-paginated history). |

---

## 3. Sequence Diagram — Login and First Message

```mermaid
sequenceDiagram
    actor U as User
    participant C as Client
    participant S as Server
    participant H as ChatHub
    participant DB as PostgreSQL
    participant O as Other Clients

    U->>C: username + password
    C->>S: auth.login { requestId }
    S->>DB: SELECT account, verify PBKDF2 hash
    S-->>C: auth.result { authenticated }
    S->>H: TryJoin (one connection per account)
    S-->>C: presence.list { online users }
    S->>O: presence.changed { alice, online }

    U->>C: types "hi"
    C->>S: chat.send { text }
    S->>DB: INSERT INTO messages
    S->>O: chat.receive { sender, text }
    S-->>C: chat.receive (echo to sender)
```

**What's happening:** the client sends credentials inside an already-established TLS session; the server verifies them against PostgreSQL and joins the session to the hub. A chat message is **persisted first**, then broadcast to every online session — so nothing appears in chat that isn't durable. The `requestId` lets the client match each reply to its pending request.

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
| **5 · Application** | What should we do with this message? | `server.cs` read loop, `ChatHub` — auth state machine, chat routing, history |
| **4 · Envelope** | What kind of message is this? | `ChatMessage` — `type` routes the message, `requestId` correlates replies |
| **3 · Framing** | Where does one message end? | `MessageFraming` — TCP is a byte stream, so a length prefix slices it into messages |
| **2 · TLS** | Can anyone on the wire read this? | `SslStream` — encryption, integrity, server authentication |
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
| `src/Chat.Server/server.cs` | Entry point: config from env vars, TLS setup, accept loop, per-connection protocol state machine. |
| `src/Chat.Server/ClientSession.cs` | One connected client: set-once identity, bounded send queue, send-loop task, disposal. |
| `src/Chat.Server/ChatHub.cs` | Online-user registry; join/leave, broadcast, presence list, slow-client eviction. |
| `src/Chat.Server/MessageRepository.cs` | Message persistence and keyset-paginated history queries (Npgsql). |
| `src/Chat.Server.Core/Auth/AuthenticationService.cs` | Register/login orchestration: validation, hashing, uniform error codes. |
| `src/Chat.Server.Core/Auth/AccountRepository.cs` | Account CRUD: insert with unique-username handling, lookup by normalized username. |
| `src/Chat.Server.Core/Auth/PasswordHasher.cs` | PBKDF2-SHA256 hashing/verification (600k iterations, salted, constant-time compare). |
| `src/Chat.Server.Core/Auth/AuthValidation.cs` | Username (3–32 ASCII `[_-]`) and password (12–128) policy checks. |
| `src/Chat.Server.Core/Auth/AuthMessages.cs` | Auth request/result record types (`RegisterRequest`, `LoginRequest`, `AuthResult`). |
| `src/Chat.Server/Handlers/AuthMessageHandler.cs` | Auth message dispatch (currently unused — logic inlined in `server.cs`). |
| `src/Chat.Client.Wpf/App.xaml.cs` | WPF application entry point. |
| `src/Chat.Client.Wpf/AssemblyInfo.cs` | Theme/resource assembly metadata. |
| `src/Chat.Client.Wpf/MainWindow.xaml.cs` | Login window: TLS connect, register/login, transfers connection to chat window. |
| `src/Chat.Client.Wpf/ChatConnection.cs` | Client network core: TLS, receive loop, write lock, request/response correlation. |
| `src/Chat.Client.Wpf/ChatWindow.xaml.cs` | Chat UI: live messages, history paging, online-user list, disconnect handling. |
| `src/Chat.Client.Core/ChatClient.cs` | Headless client library (legacy — plain TCP `chat.join`, no TLS/auth). |
| `src/Chat.Client/client.cs` | Console client (legacy — plain TCP `chat.join`, no TLS/auth). |
| `src/PfxDiagnostic/Program.cs` | Utility to inspect/validate the TLS certificate (PFX). |

*(Test projects excluded: `Chat.Protocol.Tests`, `Chat.Server.Tests`.)*

---

## 7. Weaknesses and Future Work

| # | Weakness | Future work |
|---|---|---|
| 1 | **No media support** — only text up to 4000 chars; no images, files, or attachments. | Add binary transfer messages: chunked file upload with checksum, size limits, virus-scan hook, and media rendering in the client. Support `.zip` and other binaries via the same chunked path. |
| 2 | **Global broadcast only** — every user receives every message; no private conversations. | Implement **private chat rooms**: room membership in PostgreSQL, per-room routing in `ChatHub`, invite/join protocol messages, and per-room history queries. |
| 3 | **Certificate and key handling is basic** — PFX password in an environment variable, no cert rotation, no pinning; server sees all message content (transport encryption only). | Move secrets to a proper secret store (DPAPI / vault), automate certificate renewal, add client-side certificate pinning against a local CA, and evaluate **end-to-end encryption** for private rooms. |
| 4 | **No liveness detection or resume** — a silently dead client (power loss, NAT timeout) holds its hub slot until a write fails; a reconnecting client must re-login and re-fetch everything. | Add a `ping`/`pong` heartbeat with idle timeouts, TCP keep-alive, and a reconnect/resume flow based on "last seen message id". |
| 5 | **Testing is minimal** — only unit tests for framing and the password hasher; no integration or system tests, no CI. | Establish a full test pyramid: **unit tests** (auth, hub, repositories with a test DB), **integration tests** (real server + client over loopback TLS), **system tests** (multi-client scenarios: login storms, evictions, history paging), plus CI on every push. |

### Additional known limitations

- `AuthMessageHandler` is dead code — auth dispatch is inlined in `server.cs`.
- Legacy clients (`Chat.Client`, `Chat.Client.Core`) speak the old plaintext `chat.join` protocol and are rejected by the server.
- The `messages` table DDL is missing from `src/Chat.Server/Database/schema.sql` (only `accounts` is defined).
- No rate limiting on registration or login attempts (online brute-force is possible in principle).
