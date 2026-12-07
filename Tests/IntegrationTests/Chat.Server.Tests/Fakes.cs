using Chat.Protocol;
using Chat.Server;
using Chat.Server.Core;
using Chat.Server.Core.Auth;
using Chat.Server.Handlers;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Chat.Server.Tests;

/// <summary>
/// In-memory fakes for the repository interfaces. No PostgreSQL, no
/// connection strings, no network I/O — handlers are tested in isolation.
/// </summary>
internal sealed class FakeAccountRepository : IAccountRepository
{
    public Func<string, string, bool>? OnRegister { get; set; }

    public AccountRecord? ExistingAccount { get; set; }

    public int RegisterCallCount { get; private set; }

    public Task<bool> RegisterAsync(
        string username, string password, PasswordHasher hasher,
        CancellationToken cancellationToken = default)
    {
        RegisterCallCount++;
        return Task.FromResult(
            OnRegister?.Invoke(username, password) ?? true);
    }

    public Task<AccountRecord?> FindByUsernameAsync(
        string username, CancellationToken cancellationToken = default)
    {
        return Task.FromResult(ExistingAccount);
    }
}

internal sealed class FakeMessageRepository : IMessageRepository
{
    public SavedMessage? SavedResult { get; set; }

    public List<SavedMessage> HistoryResult { get; set; } = new();

    /// <summary>HasMore returned by GetHistoryAsync (M4-T5.2 contract).</summary>
    public bool HistoryHasMore { get; set; }

    public bool ThrowOnSave { get; set; }

    public bool ThrowOnGetHistory { get; set; }

    public List<(string Username, string Text)> SavedCalls { get; } = new();

    public List<(long? BeforeId, int Limit)> HistoryCalls { get; } = new();

    public Task<SavedMessage?> SaveAsync(
        string username, string text, CancellationToken cancellationToken = default)
    {
        if (ThrowOnSave)
            throw new Npgsql.NpgsqlException();

        SavedCalls.Add((username, text));
        return Task.FromResult(SavedResult);
    }

    public Task<GlobalHistoryPage> GetHistoryAsync(
        long? beforeId, int limit, CancellationToken cancellationToken = default)
    {
        if (ThrowOnGetHistory)
            throw new Npgsql.NpgsqlException();

        HistoryCalls.Add((beforeId, limit));
        return Task.FromResult(new GlobalHistoryPage(HistoryResult, HistoryHasMore));
    }

    // ------------------------------------------------------------------
    // M4-T5: conversation-scoped (private) messaging
    // ------------------------------------------------------------------

    /// <summary>Result returned by the next SavePrivateAsync call.</summary>
    public SavedPrivateMessage? SavedPrivateResult { get; set; }

    /// <summary>Rows returned by GetPrivateHistoryAsync.</summary>
    public List<PrivateMessageRow> PrivateHistoryResult { get; set; } = new();

    /// <summary>HasMore returned by GetPrivateHistoryAsync.</summary>
    public bool PrivateHistoryHasMore { get; set; }

    /// <summary>When true, SavePrivateAsync throws (storage failure).</summary>
    public bool ThrowOnSavePrivate { get; set; }

    /// <summary>When true, GetPrivateHistoryAsync throws (storage failure).</summary>
    public bool ThrowOnGetPrivateHistory { get; set; }

    public List<(long ConversationId, long SenderAccountId, Guid OperationId, string Text)>
        SavedPrivateCalls { get; } = new();

    public List<(long ConversationId, long? BeforeId, int Limit)> PrivateHistoryCalls { get; } = new();

    public Task<SavedPrivateMessage?> SavePrivateAsync(
        long conversationId,
        long senderAccountId,
        Guid operationId,
        string text,
        CancellationToken cancellationToken = default)
    {
        if (ThrowOnSavePrivate)
            throw new Npgsql.NpgsqlException();

        SavedPrivateCalls.Add((conversationId, senderAccountId, operationId, text));
        return Task.FromResult(SavedPrivateResult);
    }

    public Task<PrivateHistoryPage> GetPrivateHistoryAsync(
        long conversationId, long? beforeId, int limit,
        CancellationToken cancellationToken = default)
    {
        if (ThrowOnGetPrivateHistory)
            throw new Npgsql.NpgsqlException();

        PrivateHistoryCalls.Add((conversationId, beforeId, limit));
        return Task.FromResult(new PrivateHistoryPage(PrivateHistoryResult, PrivateHistoryHasMore));
    }

    // ------------------------------------------------------------------
    // M5-T5: group history
    // ------------------------------------------------------------------

    /// <summary>Rows returned by GetGroupHistoryAsync.</summary>
    public List<PrivateMessageRow> GroupHistoryResult { get; set; } = new();

    /// <summary>HasMore returned by GetGroupHistoryAsync.</summary>
    public bool GroupHistoryHasMore { get; set; }

    /// <summary>When true, GetGroupHistoryAsync throws (storage failure).</summary>
    public bool ThrowOnGetGroupHistory { get; set; }

    public List<(long ConversationId, long? BeforeId, int Limit, DateTimeOffset? Boundary)>
        GroupHistoryCalls { get; } = new();

    public Task<GroupHistoryPage> GetGroupHistoryAsync(
        long conversationId, long? beforeId, int limit,
        DateTimeOffset? historyAccessFrom,
        CancellationToken cancellationToken = default)
    {
        if (ThrowOnGetGroupHistory)
            throw new Npgsql.NpgsqlException();

        GroupHistoryCalls.Add((conversationId, beforeId, limit, historyAccessFrom));
        return Task.FromResult(new GroupHistoryPage(GroupHistoryResult, GroupHistoryHasMore));
    }
}
