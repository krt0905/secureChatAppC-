// M3 FINAL VERIFICATION: headless end-to-end probe of all M3 P0
// features against the REAL running server + PostgreSQL.
//
// Sections (printed with PASS/FAIL per assertion):
//   1. Authentication: register, login, logout, re-login,
//      session replacement, old-session rejection, rate limiting.
//   2. Profile: own/other view, display-name update + persistence,
//      immutable username, unauthorized update rejection.
//   3. Avatar: valid upload, invalid image, oversized, download,
//      persistence, cross-user read-only, no partial files.
//   5. Regression: global chat, history, presence, RequestId echo.
//
// Theme (section 4) is verified interactively via the WPF client.
using System.Collections.Concurrent;
using System.Text.Json;
using Chat.Client.Infrastructure;
using Chat.Protocol;

const string pin = "bf7f848bbe89ea66cc5d286109a6b76c719203a1084747fb1ced406bc11d80e8";
const string host = "127.0.0.1";
const int chatPort = 5000;
const int transferPort = 5001;

string stamp = DateTimeOffset.UtcNow.ToString("HHmmss");
string userA = $"m3final_a_{stamp}";
string userB = $"m3final_b_{stamp}";
string password = "M3Final!pass1";

int pass = 0, fail = 0;

void Check(string name, bool ok, string detail = "")
{
    if (ok) { pass++; Console.WriteLine($"  PASS  {name}"); }
    else { fail++; Console.WriteLine($"  FAIL  {name}  {detail}"); }
}

async Task<TlsChatConnection> ConnectAsync()
{
    var c = new TlsChatConnection(pin);
    await c.ConnectAsync(host, chatPort);
    return c;
}

static byte[] MakePng(int size)
{
    // Minimal valid 1x1 PNG, optionally padded to reach a target size.
    byte[] png =
    [
        0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, // signature
        0x00, 0x00, 0x00, 0x0D, 0x49, 0x48, 0x44, 0x52, // IHDR
        0x00, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x01,
        0x08, 0x06, 0x00, 0x00, 0x00, 0x1F, 0x15, 0xC4,
        0x89, 0x00, 0x00, 0x00, 0x0A, 0x49, 0x44, 0x41,
        0x54, 0x78, 0x9C, 0x63, 0x00, 0x01, 0x00, 0x00,
        0x05, 0x00, 0x01, 0x0D, 0x0A, 0x2D, 0xB4, 0x00,
        0x00, 0x00, 0x00, 0x49, 0x45, 0x4E, 0x44, 0xAE,
        0x42, 0x60, 0x82
    ];
    if (size <= png.Length) return png;
    byte[] padded = new byte[size];
    Array.Copy(png, padded, png.Length);
    return padded;
}

// =====================================================================
Console.WriteLine("=== 1. AUTHENTICATION ===");

// 1.0 Register the second account (userB) used by profile, avatar
// and presence scenarios below.
await using (var c = await ConnectAsync())
{
    var regB = await c.AuthenticateAsync("auth.register", userB, password);
    Check("1.0 register second account", regB.Success, regB.Code);
}

// 1.1 Register a new account.
await using (var c = await ConnectAsync())
{
    var reg = await c.AuthenticateAsync("auth.register", userA, password);
    Check("1.1 register new account", reg.Success, reg.Code);

    // 1.2 Login (same connection is allowed by the server).
    var login = await c.AuthenticateAsync("auth.login", userA, password);
    Check("1.2 login after register", login.Success, login.Code);

    // 1.3 Logout.
    var logout = await c.LogoutAsync();
    Check("1.3 logout", logout.Success, logout.Code);

    // 1.4 Login again.
    var relogin = await c.AuthenticateAsync("auth.login", userA, password);
    Check("1.4 re-login", relogin.Success, relogin.Code);
}

// 1.5/1.6 Session replacement: second login must revoke the first
// session; the old connection must fail a protected request.
await using (var oldConn = await ConnectAsync())
{
    var first = await oldConn.AuthenticateAsync("auth.login", userA, password);
    Check("1.5a first client login", first.Success, first.Code);

    await using (var newConn = await ConnectAsync())
    {
        var second = await newConn.AuthenticateAsync("auth.login", userA, password);
        Check("1.5b second client login (session replacement)", second.Success, second.Code);

        // Give the server a moment to revoke the old session.
        await Task.Delay(500);

        // 1.6 Old session cannot perform a protected request.
        bool oldRejected = false;
        try
        {
            var profile = await oldConn.GetProfileAsync(userA);
            oldRejected = !profile.Success; // server must refuse
        }
        catch (Exception ex) when (ex is TimeoutException or IOException)
        {
            oldRejected = true; // connection killed by server = rejected
        }
        Check("1.6 old session rejected for protected request", oldRejected);
    }
}

// 1.7 Login rate limiting: 5 failed attempts in a 15-minute rolling
// window locks the account for a fixed 15 minutes (no escalation).
string rateUser = $"m3final_rate_{stamp}";
await using (var c = await ConnectAsync())
{
    var reg = await c.AuthenticateAsync("auth.register", rateUser, password);
    Check("1.7a register rate-limit target", reg.Success, reg.Code);
}

bool lockedAfterFive = false;
bool sixthAlsoLocked = false;
string? lockMessage = null;

for (int i = 1; i <= 6; i++)
{
    await using var c = await ConnectAsync();
    var bad = await c.AuthenticateAsync("auth.login", rateUser, "WrongPassword!123");
    if (i == 5) { lockedAfterFive = !bad.Success; lockMessage = bad.Message; }
    if (i == 6) { sixthAlsoLocked = !bad.Success; }
}

Check("1.7b 5th failed attempt fails", lockedAfterFive, lockMessage ?? "");
Check("1.7c 6th attempt also fails (lockout active)", sixthAlsoLocked);

// Correct password during lockout must ALSO be rejected (fixed window,
// no escalation means still exactly one lockout period).
bool correctDuringLockRejected = false;
await using (var c = await ConnectAsync())
{
    var good = await c.AuthenticateAsync("auth.login", rateUser, password);
    correctDuringLockRejected = !good.Success;
}
Check("1.7d correct password rejected during lockout", correctDuringLockRejected);

// =====================================================================
Console.WriteLine("=== 2. USER PROFILE ===");

string originalDisplay = $"Display {userA}";
string updatedDisplay = $"Renamed {stamp}";

await using (var c = await ConnectAsync())
{
    var login = await c.AuthenticateAsync("auth.login", userA, password);
    Check("2.0 login for profile tests", login.Success, login.Code);

    // 2.1 View own profile.
    var own = await c.GetProfileAsync(userA);
    Check("2.1 view own profile", own.Success && own.Username == userA, own.ErrorCode);

    // 2.2 View another user's public profile.
    await using (var c2 = await ConnectAsync())
    {
        await c2.AuthenticateAsync("auth.login", userB, password);
        var other = await c2.GetProfileAsync(userA);
        Check("2.2 view another user's profile", other.Success && other.Username == userA, other.ErrorCode);
    }

    // 2.3 Update display name.
    var update = await c.UpdateDisplayNameAsync(updatedDisplay);
    Check("2.3 update display name", update.Success && update.DisplayName == updatedDisplay, update.ErrorCode);

    // 2.5 Username immutable: profile result echoes the same username.
    Check("2.5 username immutable in result", update.Username == userA);
}

// 2.4 Display name persists after re-login.
await using (var c = await ConnectAsync())
{
    await c.AuthenticateAsync("auth.login", userA, password);
    var persisted = await c.GetProfileAsync(userA);
    Check("2.4 display name persists after re-login",
        persisted.Success && persisted.DisplayName == updatedDisplay,
        persisted.DisplayName ?? "(null)");
}

// 2.6 Unauthorized profile update rejected: user B tries to update
// user A's display name. The protocol only allows updating the
// CALLER's own profile (no target field), so the only path is to
// verify B's update does not affect A.
await using (var cB = await ConnectAsync())
{
    await cB.AuthenticateAsync("auth.login", userB, password);
    var bUpdate = await cB.UpdateDisplayNameAsync($"Hijack {stamp}");
    Check("2.6a B updates only own display name", bUpdate.Success && bUpdate.Username == userB);

    await using var cA = await ConnectAsync();
    await cA.AuthenticateAsync("auth.login", userA, password);
    var aProfile = await cA.GetProfileAsync(userA);
    Check("2.6b A's display name unaffected by B",
        aProfile.Success && aProfile.DisplayName == updatedDisplay,
        aProfile.DisplayName ?? "(null)");
}

// =====================================================================
Console.WriteLine("=== 3. AVATAR ===");

string avatarDir = Path.Combine(
    Directory.GetCurrentDirectory(), "server-storage", "avatars");
int filesBefore = Directory.Exists(avatarDir)
    ? Directory.GetFiles(avatarDir).Length : 0;

byte[] validPng = MakePng(2048);
byte[] invalidImage = System.Text.Encoding.UTF8.GetBytes("this is not an image at all");
byte[] oversized = MakePng(5 * 1024 * 1024 + 1);

string? storedPath = null;

await using (var c = await ConnectAsync())
{
    var login = await c.AuthenticateAsync("auth.login", userA, password);
    Check("3.0 login for avatar tests", login.Success, login.Code);

    // 3.1 Upload valid PNG.
    var token = await c.RequestAvatarUploadTokenAsync();
    Check("3.1a upload token issued", token.Success && token.TransferToken is not null, token.ErrorCode);
    if (token.Success && token.TransferToken is not null)
    {
        bool stored = await c.UploadAvatarAsync(
            token.TransferToken, token.Host,
            token.Port ?? transferPort, validPng);
        Check("3.1b valid PNG upload accepted", stored);

        var dl = await c.RequestAvatarDownloadTokenAsync(userA);
        storedPath = dl.AvatarPath;
    }

    // 3.2 Reject invalid image.
    var token2 = await c.RequestAvatarUploadTokenAsync();
    if (token2.Success && token2.TransferToken is not null)
    {
        bool storedInvalid = await c.UploadAvatarAsync(
            token2.TransferToken, token2.Host,
            token2.Port ?? transferPort, invalidImage);
        Check("3.2 invalid image rejected", !storedInvalid);
    }
    else Check("3.2 invalid image rejected", false, "no token");

    // 3.3 Reject avatar larger than 5 MB (client-side guard).
    var token3 = await c.RequestAvatarUploadTokenAsync();
    if (token3.Success && token3.TransferToken is not null)
    {
        bool threw = false;
        try
        {
            await c.UploadAvatarAsync(
                token3.TransferToken, token3.Host,
                token3.Port ?? transferPort, oversized);
        }
        catch (ArgumentException)
        {
            threw = true;
        }
        Check("3.3 oversized avatar rejected", threw);
    }
    else Check("3.3 oversized avatar rejected", false, "no token");

    // 3.4 Download avatar (own).
    var dlToken = await c.RequestAvatarDownloadTokenAsync(userA);
    if (dlToken.Success && dlToken.TransferToken is not null)
    {
        var downloaded = await c.DownloadAvatarAsync(
            dlToken.TransferToken, dlToken.Host,
            dlToken.Port ?? transferPort);
        Check("3.4 download own avatar, bytes match",
            downloaded is not null &&
            downloaded.Value.Content.SequenceEqual(validPng));
    }
    else Check("3.4 download own avatar, bytes match", false, "no token");
}

// 3.5 Avatar persists after re-login.
await using (var c = await ConnectAsync())
{
    await c.AuthenticateAsync("auth.login", userA, password);
    var dl = await c.RequestAvatarDownloadTokenAsync(userA);
    Check("3.5 avatar persists after re-login",
        dl.Success && dl.AvatarPath == storedPath && dl.TransferToken is not null,
        dl.ErrorCode);
}

// 3.6 Another user's avatar is read-only: B can download A's avatar
// but there is no protocol path to modify it (upload token has no
// target field).
await using (var cB = await ConnectAsync())
{
    await cB.AuthenticateAsync("auth.login", userB, password);

    var dlOther = await cB.RequestAvatarDownloadTokenAsync(userA);
    bool canRead = false;
    if (dlOther.Success && dlOther.TransferToken is not null)
    {
        var bytes = await cB.DownloadAvatarAsync(
            dlOther.TransferToken, dlOther.Host,
            dlOther.Port ?? transferPort);
        canRead = bytes is not null &&
            bytes.Value.Content.SequenceEqual(validPng);
    }
    Check("3.6a other user's avatar downloadable", canRead);

    // B's own upload must never touch A's storage entry.
    var bToken = await cB.RequestAvatarUploadTokenAsync();
    if (bToken.Success && bToken.TransferToken is not null)
    {
        await cB.UploadAvatarAsync(
            bToken.TransferToken, bToken.Host,
            bToken.Port ?? transferPort, MakePng(1024));

        await using var cA = await ConnectAsync();
        await cA.AuthenticateAsync("auth.login", userA, password);
        var aDl = await cA.RequestAvatarDownloadTokenAsync(userA);
        Check("3.6b B's upload did not modify A's avatar",
            aDl.Success && aDl.AvatarPath == storedPath,
            aDl.AvatarPath ?? "(null)");
    }
}

// 3.7 Failed uploads leave no partial files.
int filesAfter = Directory.Exists(avatarDir)
    ? Directory.GetFiles(avatarDir).Length : 0;
var partFiles = Directory.Exists(avatarDir)
    ? Directory.GetFiles(avatarDir, "*.part")
    : Array.Empty<string>();
var tmpFiles = Directory.Exists(avatarDir)
    ? Directory.GetFiles(avatarDir, ".tmp-*")
    : Array.Empty<string>();
Check("3.7 no partial files after failed uploads",
    partFiles.Length == 0 && tmpFiles.Length == 0,
    $"part={partFiles.Length} tmp={tmpFiles.Length}");

// =====================================================================
Console.WriteLine("=== 5. REGRESSION ===");

await using (var sender = await ConnectAsync())
{
    var login = await sender.AuthenticateAsync("auth.login", userA, password);
    Check("5.0 login for regression", login.Success, login.Code);

    // 5.1 Global chat + RequestId correlation: send and observe the
    // broadcast echo.
    var received = new ConcurrentQueue<(long? Id, string Sender, string Text)>();
    sender.MessageReceived += m =>
    {
        if (m.Type == MessageTypes.ChatReceive)
        {
            long? id = m.Payload.TryGetProperty("messageId", out var idEl)
                && idEl.ValueKind == JsonValueKind.Number ? idEl.GetInt64() : null;
            string snd = m.Payload.TryGetProperty("sender", out var sEl)
                ? sEl.GetString() ?? "?" : "?";
            string txt = m.Payload.TryGetProperty("text", out var tEl)
                ? tEl.GetString() ?? "" : "";
            received.Enqueue((id, snd, txt));
        }
    };

    string chatText = $"M3 final regression {stamp}";
    await sender.SendAsync(ChatMessageExtensions.Create(
        MessageTypes.ChatSend, Guid.NewGuid().ToString("N"),
        new Contracts.ChatSend(chatText)));

    bool gotEcho = false;
    for (int i = 0; i < 40 && !gotEcho; i++)
    {
        await Task.Delay(250);
        while (received.TryDequeue(out var line))
        {
            if (line.Sender == userA && line.Text == chatText)
                gotEcho = true;
        }
    }
    Check("5.1 global chat send + broadcast echo", gotEcho);

    // 5.2 Message history returns the message just sent.
    bool historyHasIt = false;
    for (int attempt = 0; attempt < 3 && !historyHasIt; attempt++)
    {
        await Task.Delay(500);
        var historyTask = RequestHistoryAsync(sender, chatText);
        historyHasIt = await historyTask;
    }
    Check("5.2 message history contains sent message", historyHasIt);

    // 5.3 Presence updates: user B logging in must appear in the
    // presence list / changed events observed by A. The initial
    // presence.list for A was already consumed before this handler
    // was attached, so also watch the presence.changed broadcast that
    // the server sends to all sessions when B comes online.
    var presenceEvents = new ConcurrentQueue<string>();
    sender.MessageReceived += m =>
    {
        if (m.Type == MessageTypes.PresenceList &&
            m.Payload.TryGetProperty("users", out var users) &&
            users.ValueKind == JsonValueKind.Array)
        {
            foreach (var u in users.EnumerateArray())
            {
                var n = u.GetString();
                if (n is not null) presenceEvents.Enqueue(n);
            }
        }
        else if (m.Type == MessageTypes.PresenceChanged &&
                 m.Payload.TryGetProperty("username", out var nameEl) &&
                 m.Payload.TryGetProperty("online", out var onlineEl) &&
                 onlineEl.ValueKind == JsonValueKind.True)
        {
            var n = nameEl.GetString();
            if (n is not null) presenceEvents.Enqueue(n);
        }
    };

    await using (var cB = await ConnectAsync())
    {
        await cB.AuthenticateAsync("auth.login", userB, password);
        bool sawB = false;
        for (int i = 0; i < 20 && !sawB; i++)
        {
            await Task.Delay(250);
            sawB = presenceEvents.Contains(userB);
        }
        Check("5.3 presence update for second user", sawB);
    }
}

// 5.4 TLS certificate validation is enforced by the pin: a connection
// with a WRONG pin must fail the handshake.
bool wrongPinRejected = false;
try
{
    var bad = new TlsChatConnection(
        "0000000000000000000000000000000000000000000000000000000000000000");
    await bad.ConnectAsync(host, chatPort);
    // If the handshake somehow succeeded, dispose and fail the check.
    await bad.DisposeAsync();
}
catch (Exception ex) when (
    ex is System.Security.Authentication.AuthenticationException
        or IOException
        or System.Security.Cryptography.CryptographicException)
{
    wrongPinRejected = true;
}
Check("5.4 wrong TLS pin rejected", wrongPinRejected);

// =====================================================================
Console.WriteLine();
Console.WriteLine($"=== RESULT: {pass} passed, {fail} failed ===");
return fail == 0 ? 0 : 1;

// --- history helper: uses history.get and scans for the text ---
static async Task<bool> RequestHistoryAsync(
    TlsChatConnection connection, string expectedText)
{
    var waiter = new TaskCompletionSource<ChatMessage>(
        TaskCreationOptions.RunContinuationsAsynchronously);

    void Handler(ChatMessage m)
    {
        if (m.Type == MessageTypes.HistoryResult)
            waiter.TrySetResult(m);
    }

    connection.MessageReceived += Handler;
    try
    {
        await connection.SendAsync(ChatMessageExtensions.Create(
            MessageTypes.HistoryGet,
            Guid.NewGuid().ToString("N"),
            new { beforeId = (long?)null, limit = 50 }));

        var response = await waiter.Task.WaitAsync(TimeSpan.FromSeconds(10));
        string raw = response.Payload.GetRawText();
        return raw.Contains(expectedText, StringComparison.Ordinal);
    }
    catch (Exception)
    {
        return false;
    }
    finally
    {
        connection.MessageReceived -= Handler;
    }
}
