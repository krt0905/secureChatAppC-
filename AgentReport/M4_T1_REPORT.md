# M4-T1 Report: User Search

**Task:** M4-T1 — P0 User Search (authenticated users search for other accounts by username or display name; partial, case-insensitive matching).
**Branch:** `userGUIdev` (started from `5a035f6`, immediately after the approved `milestone3` freeze at `da73e07`)
**Date:** 2026-12-06
**Result:** ✅ COMPLETE — build green, all 403 automated tests pass (49 protocol + 56 client + 298 server).

---

## 1. Pre-Implementation Verification

Per instruction, `milestone3` was verified **before** any implementation work:

- `git branch -v` → `milestone3 da73e07 "Add M3 final verification report"` — exists and points to the exact approved M3 final commit.
- Existing milestone branches untouched: `milestone0` → `054866b`, `milestone1` → `4b1d567`, `milestone2` → `b5afb34`.
- Development performed on `userGUIdev` only. No milestone branch was created or modified.

## 2. Requirement Coverage (SRS USER-04)

| # | Requirement | Implementation |
|---|---|---|
| 1 | Only authenticated users may search | `UserSearchMessageHandler.HandleAsync` checks `context.IsAuthenticated` first → `unauthorized` before any data access |
| 2 | Search by username or display name | `WHERE ILIKE(normalized_username) OR ILIKE(display_name)` |
| 3 | Partial matching | `%query%` ILIKE pattern |
| 4 | Case-insensitive | Query normalized via `AccountNormalizer.NormalizeUsername` (uppercase) against `normalized_username`; Postgres `ILIKE` for display name |
| 5 | Max 20 users per request | `.Take(MaxResults)` with `MaxResults = 20` (handler constant, asserted by tests) |
| 6 | Exclude requesting user | `p.User.NormalizedUsername != normalizedExcluded` (normalized caller identity, never payload) |
| 7 | Public info only | Projection selects only `UserId, Username, DisplayName, AvatarPath, Bio`; the wire DTO `UsersSearchItem` carries `Username, DisplayName, AvatarPath` only |
| 8 | Never return secrets | No password/salt/session/settings columns are ever projected; test asserts raw payload contains no "password"/"salt"/"session"/"bio" |
| 9 | Empty/invalid queries handled | Trimmed query must be 1–100 chars → `invalid_query` without touching the DB; missing payload → `invalid_query` |
| 10 | Deterministic ordering | `.OrderBy(p => p.User.Username)` (ordinal, asserted by tests) |
| 11 | Parameterized EF Core queries | `EF.Functions.ILike(column, pattern)` — parameterized, no string concatenation into SQL |
| 12 | No full-table loads | Query executes in PostgreSQL with `Take(20)`; `AsNoTracking()`; per-operation context via `IDbContextFactory` |

## 3. Architecture (layered, per approved SAD)

| Layer | File | Change |
|---|---|---|
| Protocol | `src/Chat.Protocol/MessageTypes.cs` | Added `UsersSearch = "users.search"`, `UsersSearchResult = "users.search_result"` |
| Protocol | `src/Chat.Protocol/Contracts.cs` | Added `UsersSearch`, `UsersSearchItem`, `UsersSearchResult` records (camelCase wire JSON, same serializer options) |
| Server Core | `src/Chat.Server.Core/Profiles/IUserProfileRepository.cs` | Added `SearchAsync(query, excludeNormalizedUsername, maxResults, ct)` returning `IReadOnlyList<UserProfileRecord>` |
| Server Infrastructure | `src/Chat.Server.Infrastructure/EfUserProfileRepository.cs` | Implemented `SearchAsync` with `EF.Functions.ILike`, exclusion, ordering, `Take`, `AsNoTracking` |
| Server | `src/Chat.Server/Handlers/UserSearchMessageHandler.cs` | **New** dedicated handler (one MessageType per handler — M3-T3 lesson); auth check, validation, `unavailable` on DB errors, RequestId-preserving response |
| Server | `src/Chat.Server/ServerServiceConfig.cs` | Registered in BOTH DI lists (concrete singleton + `IMessageHandler`) |
| Client Core | `src/Chat.Client.Core/IChatTransport.cs` | Added `SearchUsersAsync(query, ct)` |
| Client Infrastructure | `src/Chat.Client.Infrastructure/TlsChatConnection.cs` | Implemented `SearchUsersAsync` via the existing `SendProfileRequestAsync` correlation map; added `UsersSearchResult` to the receive-loop correlated branch (client would otherwise time out) |
| Client WPF | `src/Chat.Client.Wpf/SearchWindow.xaml` + `.cs` | **New** search dialog: query box, search button, results list (avatar placeholder initial + username + display name), empty-results message, double-click opens existing `ProfileWindow` |
| Client WPF | `src/Chat.Client.Wpf/ChatWindow.xaml` + `.cs` | Added "Tìm người dùng" button in the side panel opening `SearchWindow` (no existing UI rewritten) |

**Dispatcher-routing bug avoidance (M3-T3 lesson):** `users.search` has its own dedicated handler class registered under both DI lists, and `MessageDispatcherRoutingTests` gained three dispatcher-level tests (`UsersSearch_RoutesToHandler_AndReplies`, `UsersSearch_Response_PreservesRequestId`, `Unauthenticated_UsersSearch_IsRejected_ByDispatcher`) that exercise the real `MessageDispatcher` routing path rather than calling the handler directly.

**Framing / versioning / TLS / RequestId correlation:** unchanged — the new messages reuse `ChatMessageExtensions.Create` (same framing and `ProtocolVersion.Current`), the existing 15 s `SendProfileRequestAsync` correlation, and the existing TLS pinning path.

## 4. WPF UI

- `SearchWindow`: theme-aware via semantic `DynamicResource` brushes only (`WindowBackgroundBrush`, `AccentBrush`, `InputBackgroundBrush`, `ListBackgroundBrush`, `AvatarPlaceholderBrush`, …) — identical key set to `ProfileWindow`, so Dark/Light themes work without changes to `ThemeManager`.
- Search input (Enter key or button), results list with avatar-initial placeholder, username (bold) and display name (muted), status line with "Không tìm thấy người dùng nào phù hợp." for empty results.
- Double-clicking a result opens the existing public `ProfileWindow` (load-before-`ShowDialog` pattern, `Owner` set) — no profile editing for other users, matching M3 behavior.
- Not implemented (per scope): friend requests, add friend, private messaging, blocking — later M4 tasks.

## 5. Tests

| Suite | New tests | Coverage |
|---|---|---|
| `UserSearchHandlerTests` (server, in-memory) | 12 | unauthorized rejection; empty query; oversized query; partial username match; case-insensitive username; partial display-name match; case-insensitive display name; self-exclusion; public-data-only (raw payload scan); deterministic ordering; 20-result cap; empty result set; RequestId preservation |
| `MessageDispatcherRoutingTests` (server, dispatcher-level) | 3 | routing + reply, RequestId echo, unauthorized via dispatcher (M3-T3 regression guard) |
| `UserSearchIntegrationTests` (server, real PostgreSQL, skipped without `CHATAPP_TEST_DB`) | 6 | case-insensitive partial username match; display-name match; self-exclusion; deterministic order + cap; public-data-only projection; empty result. Synthetic `srch…` accounts, FK-safe cleanup (profiles → settings → accounts) |
| Fakes updated | — | `FakeUserProfileRepository`, `FileTransferLoopbackTests.FakeProfileStore`, `FakeChatTransport` implement `SearchAsync`/`SearchUsersAsync` |

## 6. Build and Test Results

| Suite | Command | Result |
|---|---|---|
| Full solution | `dotnet build ChatApp.sln -p:EnableWindowsTargeting=true` | **0 errors**, 63 warnings (pre-existing; two transient NU1900 NuGet-index warnings during an offline moment, non-blocking) |
| Protocol tests | `dotnet test Tests/UnitTests/Chat.Protocol.Tests/Chat.Protocol.Test.csproj --no-build` | **49 passed, 0 failed** |
| Client tests | `dotnet test Tests/UnitTests/Chat.Client.Tests/Chat.Client.Tests.csproj --no-build` | **56 passed, 0 failed** |
| Server tests | `$env:CHATAPP_TEST_DB=…; dotnet test Tests/IntegrationTests/Chat.Server.Tests/Chat.Server.Tests.csproj --no-build` | **298 passed, 0 failed** (was 276; +22 new) |
| **Total** | | **403 passed, 0 failed** |

Two compile errors were caught and fixed during the first build (anonymous-type projection in `SearchAsync` → explicit `UserProfileRecord` projection; missing `using Chat.Protocol` in `SearchWindow.xaml.cs`); the final build is clean.

## 7. Commits (one file per commit)

| Commit | File |
|---|---|
| `2b7fc27` | `src/Chat.Protocol/MessageTypes.cs` |
| `8381bdd` | `src/Chat.Protocol/Contracts.cs` |
| `11dcb7c` | `src/Chat.Server.Core/Profiles/IUserProfileRepository.cs` |
| `d6ac44c` | `src/Chat.Server.Infrastructure/EfUserProfileRepository.cs` |
| `9c52db0` | `src/Chat.Server/Handlers/UserSearchMessageHandler.cs` |
| `db08541` | `src/Chat.Server/ServerServiceConfig.cs` |
| `f7b19ab` | `src/Chat.Client.Core/IChatTransport.cs` |
| `6853ea1` | `src/Chat.Client.Infrastructure/TlsChatConnection.cs` |
| `18814bb` | `src/Chat.Client.Wpf/SearchWindow.xaml` |
| `485798a` | `src/Chat.Client.Wpf/SearchWindow.xaml.cs` |
| `9824487` | `src/Chat.Client.Wpf/ChatWindow.xaml` |
| `899fd9d` | `src/Chat.Client.Wpf/ChatWindow.xaml.cs` |
| `bd39857` | `Tests/IntegrationTests/Chat.Server.Tests/UserProfileHandlerTests.cs` |
| `6b21d6c` | `Tests/IntegrationTests/Chat.Server.Tests/UserSearchHandlerTests.cs` |
| `78b21ed` | `Tests/IntegrationTests/Chat.Server.Tests/MessageDispatcherRoutingTests.cs` |
| `e5e3eb7` | `Tests/IntegrationTests/Chat.Server.Tests/UserSearchIntegrationTests.cs` |
| `5bed732` | `Tests/UnitTests/Chat.Client.Tests/FakeChatTransport.cs` |
| `08a2bd6` | `Tests/UnitTests/Chat.Client.Tests/FileTransferLoopbackTests.cs` |

Report commit: *(this commit — `AgentReport/M4_T1_REPORT.md`)*. No push performed.

## 8. Remaining Risks

1. **ILIKE special characters** — a query containing `%` or `_` is interpreted as a wildcard by Postgres `ILIKE`. Harmless (only widens matching, never leaks non-matching rows) but could be escaped in a later task if exact-literal semantics are desired.
2. **Search matches on `normalized_username`** — the normalized (uppercase) form is matched rather than the raw username; since normalization is a bijective uppercase of the username, results are equivalent for all current usernames.
3. **No search-rate limiting** — any authenticated user can issue searches at wire speed; the DB query is indexed and capped at 20 rows, so abuse impact is low, but a rate limiter (like login's) could be added in a later task if required.
4. **WPF search UI verified by build + code review only** — no interactive screenshot evidence in this task; the window follows the exact ProfileWindow theme/style patterns verified in M3-T5.
5. **Avatar reference shown as text path only** — `SearchWindow` displays the avatar-initial placeholder; rendering the actual avatar image in results would require per-user download tokens and is deferred (not required by USER-04).
