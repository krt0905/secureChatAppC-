using Chat.Protocol;

namespace Chat.Server.Handlers;

/// <summary>
/// Endpoint advertisement for the dedicated file-transfer TLS listener
/// (M3-T4.1). The token handlers embed these values in every
/// users.avatar_token_result so the client knows where to dial.
///
/// <para>
/// <see cref="AdvertisedHost"/> is deliberately nullable: when it is
/// null the server does NOT advertise a host and the client falls back
/// to the hostname/IP of its already-authenticated chat connection.
/// This removes the old hardcoded "127.0.0.1" advertisement, which
/// broke non-loopback deployments. Set CHATAPP_TRANSFER_HOST only when
/// the transfer listener is reachable under a different name than the
/// chat listener (e.g. behind a port-specific proxy).
/// </para>
///
/// <para>
/// <see cref="Port"/> is configurable via CHATAPP_TRANSFER_PORT and
/// defaults to <see cref="FileTransferLimits.DefaultTransferPort"/>.
/// </para>
/// </summary>
public sealed class FileTransferEndpointOptions
{
    /// <summary>
    /// Host advertised to clients, or null to let the client reuse its
    /// chat-connection host. Never hardcoded.
    /// </summary>
    public string? AdvertisedHost { get; init; }

    /// <summary>TCP port of the file-transfer listener.</summary>
    public int Port { get; init; } = FileTransferLimits.DefaultTransferPort;

    /// <summary>
    /// Reads the endpoint options from the environment:
    /// CHATAPP_TRANSFER_HOST (optional) and CHATAPP_TRANSFER_PORT
    /// (optional). Invalid port values fall back to the default.
    /// </summary>
    public static FileTransferEndpointOptions FromEnvironment(
        Func<string, string?>? environmentReader = null)
    {
        Func<string, string?> read =
            environmentReader ?? (name => Environment.GetEnvironmentVariable(name));

        string? host = read(TransferHostVariable);
        string? portRaw = read(TransferPortVariable);

        int port = FileTransferLimits.DefaultTransferPort;

        if (!string.IsNullOrWhiteSpace(portRaw) &&
            int.TryParse(portRaw, out int parsed) &&
            parsed is > 0 and <= 65535)
        {
            port = parsed;
        }

        return new FileTransferEndpointOptions
        {
            AdvertisedHost = string.IsNullOrWhiteSpace(host) ? null : host.Trim(),
            Port = port
        };
    }

    /// <summary>Environment variable for the advertised host.</summary>
    public const string TransferHostVariable = "CHATAPP_TRANSFER_HOST";

    /// <summary>Environment variable for the transfer port.</summary>
    public const string TransferPortVariable = "CHATAPP_TRANSFER_PORT";
}
