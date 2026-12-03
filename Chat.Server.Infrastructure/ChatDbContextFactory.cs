using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;

namespace Chat.Server.Infrastructure;

/// <summary>
/// Design-time factory so `dotnet ef` can create migrations without
/// running the server or needing the CHATAPP_DB environment variable.
/// The connection string is only used by tooling; runtime wiring goes
/// through <see cref="InfrastructureServiceConfig.AddEfInfrastructure"/>.
/// </summary>
public sealed class ChatDbContextFactory : IDesignTimeDbContextFactory<ChatDbContext>
{
    public ChatDbContext CreateDbContext(string[] args)
    {
        var optionsBuilder = new DbContextOptionsBuilder<ChatDbContext>();

        // Never connects at design time; migrations are generated offline.
        optionsBuilder.UseNpgsql("Host=localhost;Database=design_time;Username=postgres;Password=placeholder");

        return new ChatDbContext(optionsBuilder.Options);
    }
}
