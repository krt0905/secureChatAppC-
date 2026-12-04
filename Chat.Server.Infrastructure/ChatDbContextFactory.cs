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

        // `dotnet ef database update` connects using CHATAPP_DB when set;
        // the fallback below is only a placeholder for offline migration
        // generation (`dotnet ef migrations add`), which never connects.
        var connectionString =
            Environment.GetEnvironmentVariable("CHATAPP_DB")
            ?? "Host=localhost;Database=design_time;Username=postgres;Password=placeholder";

        optionsBuilder.UseNpgsql(connectionString);

        return new ChatDbContext(optionsBuilder.Options);
    }
}
