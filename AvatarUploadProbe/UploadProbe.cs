// M3-T4 final verification: headless avatar upload probe (restored).
// Uses the REAL client stack (TlsChatConnection + FileTransferClient)
// against the REAL running server. Verifies upload + persistence.
using Chat.Client.Infrastructure;
using Chat.Protocol;

const string pin = "bf7f848bbe89ea66cc5d286109a6b76c719203a1084747fb1ced406bc11d80e8";
const string username = "smoke_t4_b";
const string password = "SmokeT4!pass2";
string avatarFile = args.Length > 0
    ? args[0]
    : Path.Combine(Path.GetTempPath(), "smoke-real-avatar.png");

byte[] content = File.ReadAllBytes(avatarFile);
Console.WriteLine($"Avatar file: {avatarFile} ({content.Length} bytes)");

await using var connection = new TlsChatConnection(pin);

connection.MessageReceived += m =>
    Console.WriteLine($"  <- {m.Type} (req={m.RequestId})");
connection.Disconnected += () => Console.WriteLine("  !! disconnected");

await connection.ConnectAsync("127.0.0.1", 5000);
Console.WriteLine("Chat TLS connected.");

var auth = await connection.AuthenticateAsync("auth.login", username, password);
Console.WriteLine($"Auth: success={auth.Success} code={auth.Code}");
if (!auth.Success)
    return 1;

var token = await connection.RequestAvatarUploadTokenAsync();
Console.WriteLine(
    $"Token: success={token.Success} code={token.ErrorCode} " +
    $"host={token.Host ?? "(null)"} port={token.Port?.ToString() ?? "(null)"}");

if (!token.Success || token.TransferToken is null)
    return 1;

try
{
    bool stored = await connection.UploadAvatarAsync(
        token.TransferToken, token.Host,
        token.Port ?? FileTransferLimits.DefaultTransferPort, content);

    Console.WriteLine($"Upload result: {stored}");

    // Persistence check: request a download token for our own avatar
    // and compare bytes with what we uploaded.
    if (stored)
    {
        var dl = await connection.RequestAvatarDownloadTokenAsync(null);
        Console.WriteLine(
            $"Download token after upload: success={dl.Success} " +
            $"code={dl.ErrorCode} path={dl.AvatarPath} " +
            $"type={dl.ContentType} size={dl.SizeBytes}");
        if (dl.Success && dl.TransferToken is not null)
        {
            var result = await connection.DownloadAvatarAsync(
                dl.TransferToken, dl.Host,
                dl.Port ?? FileTransferLimits.DefaultTransferPort);
            Console.WriteLine(
                $"Round-trip: downloaded {result!.Value.Content.Length} bytes, " +
                $"matches={result.Value.Content.SequenceEqual(content)}");
        }
    }

    return stored ? 0 : 2;
}
catch (Exception ex)
{
    Console.WriteLine($"UPLOAD THREW: {ex.GetType().FullName}: {ex.Message}");
    if (ex.InnerException is not null)
        Console.WriteLine($"  inner: {ex.InnerException.GetType().FullName}: {ex.InnerException.Message}");
    return 3;
}
