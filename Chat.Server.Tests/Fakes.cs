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

    public Task<List<SavedMessage>> GetHistoryAsync(
        long? beforeId, int limit, CancellationToken cancellationToken = default)
    {
        if (ThrowOnGetHistory)
            throw new Npgsql.NpgsqlException();

        HistoryCalls.Add((beforeId, limit));
        return Task.FromResult(HistoryResult);
    }
}
