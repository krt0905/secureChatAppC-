using Chat.Protocol;
using Xunit;

namespace Chat.Client.Tests;

/// <summary>
/// Gallery thumbnail fix: targeted tests for the history-pagination
/// contract the sidebar image gallery depends on. The gallery's
/// background sweep walks older pages using the server's HasMore flag
/// (from the repository's limit+1 probe) and the keyset cursor — these
/// tests pin that contract on the IChatTransport fake:
///   1. an exactly-full final page is NOT misreported as HasMore=true;
///   2. a partial page IS reported as HasMore=true;
///   3. a HasMore-driven keyset walk terminates and covers EVERY
///      message — images outside the first page are never permanently
///      skipped.
/// No TLS, no sockets, no database, no WPF.
/// </summary>
public sealed class GalleryHistoryPaginationTests
{
    [Fact]
    public async Task ExactlyFullFinalPage_ReportsHasMoreFalse()
    {
        var transport = new FakeChatTransport();
        await transport.ConnectAsync("localhost");

        for (int i = 1; i <= 4; i++)
        {
            await transport.SendPrivateMessageAsync(
                null, "bob", Guid.NewGuid(), $"img-{i}.png");
        }

        Contracts.PrivateHistoryResult page =
            await transport.GetPrivateHistoryAsync(1, null, 4);

        Assert.True(page.Success);
        Assert.Equal(4, page.Messages.Count);
        Assert.False(page.HasMore);
    }

    [Fact]
    public async Task PartialPage_ReportsHasMoreTrue()
    {
        var transport = new FakeChatTransport();
        await transport.ConnectAsync("localhost");

        for (int i = 1; i <= 6; i++)
        {
            await transport.SendPrivateMessageAsync(
                null, "bob", Guid.NewGuid(), $"img-{i}.png");
        }

        Contracts.PrivateHistoryResult page =
            await transport.GetPrivateHistoryAsync(1, null, 4);

        Assert.True(page.Success);
        Assert.Equal(4, page.Messages.Count);
        Assert.True(page.HasMore);
    }

    [Fact]
    public async Task HasMoreDrivenKeysetWalk_CoversAllMessages_AndTerminates()
    {
        var transport = new FakeChatTransport();
        await transport.ConnectAsync("localhost");

        const int totalMessages = 10;
        const int pageSize = 4;

        for (int i = 1; i <= totalMessages; i++)
        {
            await transport.SendPrivateMessageAsync(
                null, "bob", Guid.NewGuid(), $"img-{i}.png");
        }

        // The exact loop the gallery sweep runs: newest page first,
        // then keyset pages while HasMore stays true.
        var seen = new List<long>();
        long? beforeId = null;
        int guard = 0;

        while (guard++ < 20)
        {
            Contracts.PrivateHistoryResult page =
                await transport.GetPrivateHistoryAsync(1, beforeId, pageSize);

            Assert.True(page.Success);

            seen.AddRange(page.Messages.Select(m => m.MessageId));

            if (!page.HasMore || page.Messages.Count == 0)
                break;

            beforeId = page.Messages.Min(m => m.MessageId);
        }

        Assert.Equal(totalMessages, seen.Count);
        Assert.Equal(totalMessages, seen.Distinct().Count());
    }

    [Fact]
    public async Task GroupHistory_ExactlyFullFinalPage_ReportsHasMoreFalse()
    {
        var transport = new FakeChatTransport();
        await transport.ConnectAsync("localhost");

        for (int i = 1; i <= 3; i++)
        {
            transport.GroupMessages.Add(new Contracts.GroupMessageItem(
                i, 1, "alice", $"img-{i}.png", DateTimeOffset.UtcNow));
        }

        Contracts.GroupHistoryResult page =
            await transport.GetGroupHistoryAsync(7, null, 3);

        Assert.True(page.Success);
        Assert.Equal(3, page.Messages.Count);
        Assert.False(page.HasMore);
    }
}
