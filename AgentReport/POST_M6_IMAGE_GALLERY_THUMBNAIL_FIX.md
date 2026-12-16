# Image Gallery Thumbnail Fix — Report

**Task:** When a conversation contains many images, some images in the RIGHT conversation sidebar are displayed as filenames instead of thumbnails. ALL image attachments must be displayed as actual image thumbnails, regardless of image count, sender, conversation type, or position in history.

**Branch:** `debug` · **Base commit:** `289562c`

---

## 1. Root cause (with source evidence)

The sidebar never rendered "filenames instead of thumbnails" literally — it rendered **nothing** for failed images, which the user perceives as the image being missing (only the surrounding filename tooltip/row remains). Four compounding defects in `src/Chat.Client.Wpf/ConversationSidebar.xaml.cs` (pre-fix, lines cited from the base commit):

1. **Silent failure, no retry** — `DecodeThumbnailAsync` (base line 275) caught `IOException/NotSupportedException/InvalidOperationException/SocketException/EndOfStreamException` and swallowed them ("A failed thumbnail leaves the row without an image"). The XAML template had only `Image Source="{Binding Thumbnail}"` — no loading or failure state. Any transient download failure left a permanently blank row.
2. **Unbounded concurrent downloads** — `Populate` fired `_ = DecodeThumbnailAsync(...)` for EVERY image simultaneously. A conversation with hundreds of images opened hundreds of parallel TLS file-transfer connections (each `DownloadAttachmentToTempFileAsync` = token request + dedicated TLS connection), causing timeouts/failures at scale — exactly the "many images" symptom.
3. **No caching** — every `Populate` (each history page load, each live message) re-downloaded ALL images from scratch, multiplying load and failure probability.
4. **Pagination gap** — `_sidebar.Populate(_messages)` (ConversationView.xaml.cs base lines 386, 442) only ever saw the already-loaded 50-message page. Images in older pages never appeared until the user manually clicked "Tải tin nhắn cũ hơn" — violating "lazy loading must not permanently skip images outside the first page."

Additionally, `_hasMoreHistory = page.Count == 50` (base line 382) ignored the server's `HasMore` field (`Contracts.PrivateHistoryResult.HasMore`, from the repository's limit+1 probe), misreporting an exactly-full final page as having more history.

**Not the cause (verified):** virtualization (the sidebar `ItemsControl` has none), extension classification (`ImageExtensions` = .jpg/.jpeg/.png/.webp matches the server `AttachmentTypePolicy` image group), item-count caps (none existed).

## 2. Files changed

| File | Change |
|---|---|
| `src/Chat.Client.Wpf/ConversationSidebar.xaml.cs` | Observable `SidebarImageItem` (loading/loaded/failed states), bounded + cached + cancellable thumbnail pipeline, retry handler, temp-file cleanup, click-to-preview event |
| `src/Chat.Client.Wpf/ConversationSidebar.xaml` | Loading placeholder, failure state + "Thử lại" retry button, click-to-preview on thumbnail; download overlay preserved |
| `src/Chat.Client.Wpf/ConversationView.xaml.cs` | Background full-history sweep feeding the gallery, server-`HasMore` pagination, preview-reveal handler |
| `Tests/UnitTests/Chat.Client.Tests/GalleryHistoryPaginationTests.cs` | NEW — 4 tests pinning the pagination contract the sweep relies on |

## 3. Exact fix

### 3.1 Thumbnail strategy (`ConversationSidebar.xaml.cs`)

- **`SidebarImageItem` → INotifyPropertyChanged** with three mutually exclusive states: `Thumbnail` (loaded), `IsLoading` (→ "Đang tải ảnh…" placeholder), `IsFailed` (→ "Không tải được ảnh" + "Thử lại" button). Bindings update without list re-sets.
- **Bounded concurrency:** `SemaphoreSlim(3)` (`MaxConcurrentThumbnailDownloads = 3`) gates the authorized download + decode; excess requests queue and unqueue on cancellation.
- **Caching:** in-memory `Dictionary<long, BitmapImage>` keyed by the globally-unique attachment message id (safe across conversations), FIFO-capped at 200 entries. Frozen bitmaps only — immutable, thread-safe, private to the process; **no shared/unprotected disk cache**. Cached rows render instantly on every repopulate.
- **Cancellation:** each `Populate`/`Clear` bumps `_populateToken` AND cancels a `CancellationTokenSource`; queued requests for an obsolete generation unqueue (`OperationCanceledException` path). Stale-generation results are discarded for UI updates but still warm the cache.
- **Failure state + retry:** download failure or decode exception → `MarkFailed()` → visible "Không tải được ảnh" + retry button (`RetryThumbnail_Click` re-runs the authorized flow for that one row). A failed image is never silently blank and never rendered as a filename.
- **Temp-file hygiene:** after `BitmapCacheOption.OnLoad` fully loads the frozen bitmap, the temp file is deleted (`TryDeleteTempFile`) — previously sidebar temp files were never deleted.
- **Authorization preserved:** every thumbnail still goes through the host's `DownloadAttachmentToTempFileAsync` (download-token request → dedicated TLS transfer). No authorization bypass.
- **Click-to-preview:** clicking a loaded thumbnail raises `ImagePreviewRequested(messageId)`; the host scrolls the message list to the underlying bubble whose inline `AttachmentPreviewCard` shows the full image.

### 3.2 Pagination behavior (`ConversationView.xaml.cs`)

- `MergeHistoryPage` now takes the server's `HasMore` flag: `_hasMoreHistory = serverHasMore && page.Count > 0` — an exactly-full final page is no longer misreported.
- **Full-history gallery sweep:** after the FIRST (newest) page merges, `SweepHistoryForGalleryAsync` walks the remaining pages in the background using the EXISTING keyset API (`GetPrivateHistoryAsync`/`GetGroupHistoryAsync`, limit 50, `beforeMessageId` cursor, stop on server `HasMore=false`, hard cap 40 pages ≈ 2000 messages). Each swept page is deduped into `_knownMessageIds`, advances `_oldestMessageId`, and refreshes ONLY the sidebar via `Populate(BuildGalleryLines(page))` — the message list and its scroll position are untouched. No new server protocol.
- The sweep is guarded by `_gallerySweepPending` (no overlap), the conversation token (stops on conversation switch), and swallows transport errors (the manual "Tải tin nhắn cũ hơn" button still works).
- The manual history button behavior is unchanged.

## 4. Targeted tests

New `GalleryHistoryPaginationTests` (no DB, no TLS, no WPF — `FakeChatTransport` only):

1. `ExactlyFullFinalPage_ReportsHasMoreFalse` — 4 messages, limit 4 → `HasMore == false`.
2. `PartialPage_ReportsHasMoreTrue` — 6 messages, limit 4 → `HasMore == true`.
3. `HasMoreDrivenKeysetWalk_CoversAllMessages_AndTerminates` — replicates the sweep loop; 10 messages, page size 4 → all 10 seen exactly once, loop terminates.
4. `GroupHistory_ExactlyFullFinalPage_ReportsHasMoreFalse` — group variant.

**Result:** `dotnet test Tests/UnitTests/Chat.Client.Tests/Chat.Client.Tests.csproj` → **Passed! Failed: 0, Passed: 107, Skipped: 0, Total: 107** (103 pre-existing + 4 new), ~39 s.

## 5. WPF build result

```
dotnet build src/Chat.Client.Wpf/Chat.Client.Wpf.csproj -p:EnableWindowsTargeting=true --nologo -v q
```
→ **0 errors, 0 warnings** (build succeeded).

## 6. GUI status

**GUI NOT VERIFIED.** No GUI execution or visual inspection was performed in this session. The fix is verified by build + unit tests only. Per the task rule, GUI verification requires actually running the client with a server and visually confirming thumbnails in a many-image conversation.

## 7. Commits (one file per commit)

| Commit | File |
|---|---|
| `f6d4d8a` | `src/Chat.Client.Wpf/ConversationSidebar.xaml.cs` |
| `cfefe8d` | `src/Chat.Client.Wpf/ConversationSidebar.xaml` |
| `1c96bba` | `src/Chat.Client.Wpf/ConversationView.xaml.cs` |
| `a41f04b` | `Tests/UnitTests/Chat.Client.Tests/GalleryHistoryPaginationTests.cs` |

## 8. Remaining limitations

- **GUI NOT VERIFIED** (see §6) — visual confirmation with a real many-image conversation is still required.
- The gallery sweep is capped at 40 pages (≈2000 messages); conversations beyond that need the manual "Tải tin nhắn cũ hơn" button for the remainder.
- The thumbnail cache is per-session (in-memory); restarting the app re-downloads thumbnails (authorized) on first view.
- The sweep runs sequentially (one page at a time) — a very long history takes a few seconds to fully populate the gallery; images appear progressively as pages merge.
- WPF UI classes (`ConversationSidebar`, `ConversationView`) have no unit tests (no UI test harness exists in the repo); the pagination contract is tested at the transport seam instead.
