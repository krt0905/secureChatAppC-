// Diagnostic harness: reproduce "added members cannot see a new group"
// through the real TCP/TLS protocol against the dev server.
// Read-only with respect to data: creates one diagnostic group, then
// lists groups from each member's own connection. No SQL writes.
using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Chat.Client.Core;
using Chat.Client.Infrastructure;
using Chat.Protocol;

internal static class DiagGroupVisibility
{
    private const string Host = "127.0.0.1";
    private const int Port = 5000;
    private static readonly string? Pin =
        Environment.GetEnvironmentVariable("CHATAPP_TLS_PIN_SHA256");

    private static async Task<TlsChatConnection> ConnectAsync()
    {
        var connection = new TlsChatConnection();
        await connection.ConnectAsync(Host, Port);
        return connection;
    }

    private static async Task<AuthResponse> LoginAsync(
        TlsChatConnection connection, string username, string password)
    {
        AuthResponse result = await connection.AuthenticateAsync(
            "auth.login", username, password);
        if (!result.Success)
        {
            throw new InvalidOperationException(
                $"Login failed for {username}: {result.Code} {result.Message}");
        }
        Console.WriteLine($"[LOGIN] {username} OK");
        return result;
    }

    private static async Task Main()
    {
        // TLS pin: read from the environment (set by the launcher) or
        // from the cert file hash computed here.
        string pin = Pin ?? throw new InvalidOperationException(
            "Set CHATAPP_TLS_PIN_SHA256 before running.");

        // 1. Creator logs in and stays connected (session must remain
        //    open so the server-side push path is exercised).
        TlsChatConnection ima = await ConnectAsync();
        await LoginAsync(ima, "ima", "ima123456789");

        // 2. Member logs in and stays connected.
        TlsChatConnection imc = await ConnectAsync();
        await LoginAsync(imc, "imc", "imc123456789");

        // 3. Baseline: what does imc see BEFORE creation?
        Contracts.GroupsListResult baseline = await imc.ListGroupsAsync();
        Console.WriteLine(
            $"[BASELINE] imc groups.list success={baseline.Success} " +
            $"code={baseline.ErrorCode} count={baseline.Groups.Count}");
        foreach (Contracts.GroupListItem g in baseline.Groups)
        {
            Console.WriteLine($"[BASELINE]   id={g.ConversationId} name='{g.GroupName}'");
        }

        // 4. ima creates a group with imc selected (direct-add path).
        string groupName = $"diag-{DateTime.UtcNow:HHmmss}";
        Contracts.GroupsCreateResult create = await ima.CreateGroupWithMembersAsync(
            groupName, new List<string> { "imc" });

        Console.WriteLine(
            $"[CREATE] success={create.Success} code={create.ErrorCode} " +
            $"id={create.ConversationId} name='{create.GroupName}'");

        if (!create.Success)
        {
            Console.WriteLine("[CREATE] FAILED — stopping.");
            return;
        }

        long conversationId = create.ConversationId;

        // 5. Immediately (no delay): does imc's groups.list contain it?
        Contracts.GroupsListResult afterCreate = await imc.ListGroupsAsync();
        bool found = false;
        foreach (Contracts.GroupListItem g in afterCreate.Groups)
        {
            if (g.ConversationId == conversationId)
            {
                found = true;
                Console.WriteLine(
                    $"[IMC-LIST] FOUND id={g.ConversationId} name='{g.GroupName}' role={g.Role}");
            }
        }
        Console.WriteLine(
            $"[IMC-LIST] success={afterCreate.Success} " +
            $"code={afterCreate.ErrorCode} count={afterCreate.Groups.Count} " +
            $"containsNewGroup={found}");

        // 6. ima's own list (creator view).
        Contracts.GroupsListResult creatorList = await ima.ListGroupsAsync();
        bool creatorFound = false;
        foreach (Contracts.GroupListItem g in creatorList.Groups)
        {
            if (g.ConversationId == conversationId)
            {
                creatorFound = true;
                Console.WriteLine(
                    $"[IMA-LIST] FOUND id={g.ConversationId} name='{g.GroupName}' role={g.Role}");
            }
        }
        Console.WriteLine(
            $"[IMA-LIST] success={creatorList.Success} " +
            $"code={creatorList.ErrorCode} count={creatorList.Groups.Count} " +
            $"containsNewGroup={creatorFound}");

        // 7. Fresh login for imc (new connection), then list again.
        await imc.LogoutAsync();
        await imc.DisposeAsync();

        TlsChatConnection imc2 = await ConnectAsync();
        await LoginAsync(imc2, "imc", "imc123456789");
        Contracts.GroupsListResult freshList = await imc2.ListGroupsAsync();
        bool freshFound = false;
        foreach (Contracts.GroupListItem g in freshList.Groups)
        {
            if (g.ConversationId == conversationId)
            {
                freshFound = true;
                Console.WriteLine(
                    $"[IMC-FRESH] FOUND id={g.ConversationId} name='{g.GroupName}' role={g.Role}");
            }
        }
        Console.WriteLine(
            $"[IMC-FRESH] success={freshList.Success} " +
            $"code={freshList.ErrorCode} count={freshList.Groups.Count} " +
            $"containsNewGroup={freshFound}");

        await imc2.LogoutAsync();
        await imc2.DisposeAsync();
        await ima.LogoutAsync();
        await ima.DisposeAsync();
        Console.WriteLine("[DONE]");
    }
}
