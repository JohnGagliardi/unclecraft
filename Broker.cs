using System.Net;
using System.Net.Http.Json;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json.Nodes;

namespace McShared;

public sealed class BrokerException(string message, string? code = null, JsonNode? body = null) : Exception(message)
{
    public string? Code { get; } = code;
    public JsonNode? Body { get; } = body;
}

public sealed record Lease(string LeaseToken, string Person, string AccountName, string? ServerHost, int ServerPort, bool ServerSignin,
    string? DeviceToken = null, string? DeviceId = null, TunnelInfo? Tunnel = null,
    string? GuestOf = null, TestServerInfo? TestServer = null);
/// <summary>The lease's "testServer": present only for people the host allows on the test server (never guests).
/// State "up" | "starting" | "down"; Reason "low_memory" | "too_many_test_servers" when CanStart is false.</summary>
public sealed record TestServerInfo(string State, bool CanStart, string? Reason);
public sealed record McToken(string Username, string Uuid, string AccessToken);
public sealed record ModInfo(string File, long Size, string Sha256);
/// <summary>TestMods: extra client mods for the host's test server only (e.g. Cobblemon). The broker lists them only
/// when asked with the lease token of someone allowed on the test server; empty otherwise and on older brokers.
/// PersonMods: extra client mods for that one person on every launch (live too), listed only with their lease token.</summary>
public sealed record ClientManifest(string MinecraftVersion, string FabricLoaderVersion, List<ModInfo> Mods, bool TestMode,
    List<ModInfo> TestMods, List<ModInfo> PersonMods);

/// <summary>HTTPS client for the host's broker. Trusts exactly one certificate: the pinned SHA-256 fingerprint.</summary>
public sealed class BrokerClient : IDisposable
{
    private readonly HttpClient _http;
    public string Host { get; }
    public int Port { get; }

    /// <summary>Trusts exactly the certificate whose SHA-256 is the pinned fingerprint (API calls and the game tunnel).</summary>
    public static RemoteCertificateValidationCallback PinCheck(string pinHex) => (_, cert, _, _) =>
        cert != null && CryptographicOperations.FixedTimeEquals(Convert.FromHexString(pinHex), SHA256.HashData(cert.GetRawCertData()));

    public BrokerClient(string host, int port, string fingerprint)
    {
        Host = host;
        Port = port;
        var pin = NormalizeFingerprint(fingerprint);
        var handler = new SocketsHttpHandler
        {
            SslOptions = new SslClientAuthenticationOptions { RemoteCertificateValidationCallback = PinCheck(pin) },
            ConnectTimeout = TimeSpan.FromSeconds(5),
        };
        _http = new HttpClient(handler) { BaseAddress = new Uri($"https://{HostPort(host, port)}"), Timeout = TimeSpan.FromSeconds(60) };
        // Which build this is, for the host's version list (brokers that don't know these headers ignore them).
        _http.DefaultRequestHeaders.Add("X-UncleCraft-Version", Updater.InfoVersion);
        _http.DefaultRequestHeaders.Add("X-UncleCraft-Platform", Updater.Rid);
        if (Updater.Commit is { } commit) _http.DefaultRequestHeaders.Add("X-UncleCraft-Commit", commit);
    }

    /// <summary>
    /// Parses what a person types as the host's address: a LAN IP, a public IP, a DNS name (uncle.example.org),
    /// optionally with :port, or IPv6 ("[2001:db8::1]:25591" or bare). No private-address restriction here: the
    /// broker decides who may connect, and the pinned fingerprint decides whom we trust.
    /// </summary>
    public static (string host, int port) ParseAddress(string text, int defaultPort)
    {
        var s = text.Trim();
        if (s.Contains("://")) s = new Uri(s).Authority; // tolerate a pasted https://host:port/
        s = s.TrimEnd('/');
        if (s.StartsWith('['))
        {
            var end = s.IndexOf(']');
            var h = end > 0 ? s[1..end] : s.Trim('[', ']');
            var rest = end > 0 ? s[(end + 1)..] : "";
            if (rest.Length > 0 && !rest.StartsWith(':')) throw BadAddress();
            return (h, rest.Length > 0 ? ParsePort(rest[1..]) : defaultPort);
        }
        var colons = s.Count(c => c == ':');
        if (colons == 1)
        {
            var i = s.IndexOf(':');
            return (s[..i], ParsePort(s[(i + 1)..]));
        }
        return (s, defaultPort); // plain host, or bare IPv6
    }

    private static int ParsePort(string s) =>
        int.TryParse(s, System.Globalization.NumberStyles.None, null, out var p) && p is >= 1 and <= 65535 ? p : throw BadAddress();

    private static BrokerException BadAddress() =>
        new("That address doesn't look right. Use an IP like 192.168.1.20 or a name like uncle.example.org.", "bad_address");

    /// <summary>host:port for URLs and Minecraft's --quickPlayMultiplayer (IPv6 gets brackets).</summary>
    public static string HostPort(string host, int port) => (host.Contains(':') ? $"[{host}]" : host) + ":" + port;

    public static string NormalizeFingerprint(string f)
    {
        var hex = new string(f.Where(Uri.IsHexDigit).ToArray()).ToUpperInvariant();
        if (hex.Length != 64) throw new BrokerException("The fingerprint should be 64 hex digits (32 pairs like 12:34:...). Ask the host for it.");
        return hex;
    }

    private async Task<JsonNode> Send(HttpMethod method, string path, object? body = null, string? bearer = null, CancellationToken ct = default)
    {
        using var req = new HttpRequestMessage(method, path);
        if (body != null) req.Content = JsonContent.Create(body);
        if (bearer != null) req.Headers.Authorization = new("Bearer", bearer);
        HttpResponseMessage res;
        try { res = await _http.SendAsync(req, ct); }
        catch (HttpRequestException e) when (e.InnerException is System.Security.Authentication.AuthenticationException)
        { throw new BrokerException("The server's certificate does not match the fingerprint you entered. Check it with the host.", "bad_fingerprint"); }
        catch (HttpRequestException e)
        { throw new BrokerException($"Can't reach the host's server at {Host} ({e.Message}). Is the host's PC on, and is the address right (home network IP, or the host's internet address/name)?", "unreachable"); }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        { throw new BrokerException($"The host's server at {Host} did not answer in time.", "timeout"); }
        using (res)
        {
            var text = await res.Content.ReadAsStringAsync(ct);
            JsonNode? json = null;
            try { json = string.IsNullOrWhiteSpace(text) ? new JsonObject() : JsonNode.Parse(text); } catch { /* not JSON */ }
            if (!res.IsSuccessStatusCode)
                throw new BrokerException(json?["message"]?.GetValue<string>() ?? json?["error"]?.GetValue<string>() ?? $"HTTP {(int)res.StatusCode}",
                    json?["error"]?.GetValue<string>() ?? ((int)res.StatusCode).ToString(), json);
            return json ?? new JsonObject();
        }
    }

    /// <summary>bearer: a lease token, so the answer also lists that person's extra mods (test server and personal).</summary>
    public async Task<ClientManifest> GetManifest(string? bearer = null, CancellationToken ct = default)
    {
        var j = await Send(HttpMethod.Get, "/api/v1/client/manifest", bearer: bearer, ct: ct);
        var mods = ModList(j["mods"]);
        var testMods = ModList(j["testMods"]);
        var personMods = ModList(j["personMods"]);
        foreach (var m in mods.Concat(testMods).Concat(personMods))
            if (!SafeModName(m.File)) throw new BrokerException($"The host's mod list has a bad file name: {m.File}. Tell the host.", "bad_manifest");
        return new ClientManifest(j["minecraftVersion"]!.GetValue<string>(), j["fabricLoaderVersion"]!.GetValue<string>(), mods,
            j["testMode"]?.GetValue<bool>() ?? false, testMods, personMods);
    }

    private static List<ModInfo> ModList(JsonNode? n) => n is JsonArray a
        ? a.Select(m => new ModInfo(m!["file"]!.GetValue<string>(), m["size"]!.GetValue<long>(), m["sha256"]!.GetValue<string>())).ToList()
        : [];

    /// <summary>A mod name is a plain "x.jar" file name: no folders, no "..", nothing that could land outside the mods folder.</summary>
    private static bool SafeModName(string f) =>
        f.Length > 4 && f != "." && f != ".." && Path.GetFileName(f) == f && !f.Contains('/') && !f.Contains('\\')
        && f.IndexOfAny(Path.GetInvalidFileNameChars()) < 0 && f.EndsWith(".jar", StringComparison.OrdinalIgnoreCase);

    /// <summary>bearer: the lease token, needed for the test server's and a person's extra mods.</summary>
    public async Task DownloadMod(ModInfo mod, string dest, string? bearer = null, CancellationToken ct = default)
    {
        HttpResponseMessage sent;
        using var req = new HttpRequestMessage(HttpMethod.Get, "/api/v1/client/mods/" + Uri.EscapeDataString(mod.File));
        if (bearer != null) req.Headers.Authorization = new("Bearer", bearer);
        try { sent = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct); }
        catch (HttpRequestException e) when (e.InnerException is System.Security.Authentication.AuthenticationException)
        { throw new BrokerException("The server's certificate does not match the fingerprint you entered. Check it with the host.", "bad_fingerprint"); }
        catch (HttpRequestException e)
        { throw new BrokerException($"Can't reach the host's server at {Host} to download mod {mod.File} ({e.Message}).", "unreachable"); }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        { throw new BrokerException($"The host's server at {Host} did not answer in time.", "timeout"); }
        using var res = sent;
        if (res.StatusCode != HttpStatusCode.OK) throw new BrokerException($"Could not download mod {mod.File} from the host (HTTP {(int)res.StatusCode}).");
        var tmp = dest + ".tmp";
        try
        {
            await using var fs = File.Create(tmp);
            await using var src = await res.Content.ReadAsStreamAsync(ct);
            await IdleCopy.CopyAsync(src, fs, ct);
        }
        catch (TimeoutException) { File.Delete(tmp); throw new BrokerException($"Downloading mod {mod.File} from the host stalled; try again.", "timeout"); }
        string hash;
        using (var check = File.OpenRead(tmp)) hash = Convert.ToHexString(SHA256.HashData(check)); // streamed: mods can be 160 MB
        if (!hash.Equals(mod.Sha256, StringComparison.OrdinalIgnoreCase)) { File.Delete(tmp); throw new BrokerException($"Mod {mod.File} was corrupted in download; try again."); }
        File.Move(tmp, dest, true);
    }

    public async Task<Lease> Login(string person, string password, bool remember, CancellationToken ct = default) =>
        ToLease(await Send(HttpMethod.Post, "/api/v1/sessions",
            new { person, password, serverSignin = true, rememberDevice = remember, deviceLabel = Environment.MachineName }, ct: ct));

    /// <summary>Remembered login: the device token from "Remember me on this PC" instead of a password.</summary>
    public async Task<Lease> LoginWithDevice(string deviceToken, CancellationToken ct = default) =>
        ToLease(await Send(HttpMethod.Post, "/api/v1/sessions", new { deviceToken, serverSignin = true }, ct: ct));

    /// <summary>
    /// First login with an invite code from the host (no password). Success always carries deviceToken/deviceId:
    /// the code makes this PC a remembered device. 409 no_free_account also carries them (code spent, device kept).
    /// </summary>
    /// newPassword (optional, 10+ chars) sets the person's own password; 400 password_too_short leaves the code unspent.
    public async Task<Lease> LoginWithInvite(string inviteCode, string? newPassword = null, CancellationToken ct = default)
    {
        var body = new JsonObject { ["inviteCode"] = inviteCode, ["deviceLabel"] = Environment.MachineName, ["serverSignin"] = true };
        if (!string.IsNullOrEmpty(newPassword)) body["newPassword"] = newPassword;
        return ToLease(await Send(HttpMethod.Post, "/api/v1/sessions", body, ct: ct));
    }

    /// <summary>Invite code typed by a person -> 16 chars, or null. Loose: separators/case ignored (the broker maps O/I/L).</summary>
    public static string? NormalizeInvite(string s)
    {
        var c = new string(s.Where(char.IsLetterOrDigit).ToArray()).ToUpperInvariant();
        return c.Length == 16 && c.All(ch => ch < 128) ? c : null;
    }

    /// <summary>Revokes a remembered login on the host (best effort).</summary>
    public async Task ForgetDevice(string deviceToken)
    {
        try { await Send(HttpMethod.Delete, "/api/v1/devices", bearer: deviceToken); } catch (BrokerException) { /* host offline: it expires anyway */ }
    }

    private static Lease ToLease(JsonNode j) => new(
        j["leaseToken"]!.GetValue<string>(),
        j["person"]!.GetValue<string>(),
        j["account"]?["username"]?.GetValue<string>() ?? "?",
        j["server"]?["host"]?.GetValue<string>(),
        j["server"]?["port"]?.GetValue<int>() ?? 25570,
        j["minecraftToken"]?["available"]?.GetValue<bool>() ?? false,
        j["deviceToken"]?.GetValue<string>(),
        j["deviceId"]?.GetValue<string>(),
        j["tunnel"]?["alpn"]?.GetValue<string>() is { Length: > 0 } alpn
            ? new TunnelInfo(alpn, j["tunnel"]?["voicePort"]?.GetValue<int>() ?? 24454,
                j["tunnel"]?["voicePorts"] is JsonArray vp ? vp.Select(x => x?.GetValue<int>() ?? 0).Where(x => x > 0).ToArray() : null) : null,
        j["guestOf"]?.GetValue<string>(),
        ToTestServer(j["testServer"]));

    private static TestServerInfo? ToTestServer(JsonNode? t) => t is JsonObject o
        ? new(o["state"]?.GetValue<string>() ?? "down", o["canStart"]?.GetValue<bool>() ?? true /* the start answer omits it */, o["reason"]?.GetValue<string>())
        : null;

    /// <summary>GET /test-server: the test server's state for this lease (403 test_not_allowed for everyone else).</summary>
    public async Task<TestServerInfo> TestServerStatus(Lease lease, CancellationToken ct = default) =>
        ToTestServer(await Send(HttpMethod.Get, "/api/v1/test-server", bearer: lease.LeaseToken, ct: ct)) ?? new("down", false, null);

    /// <summary>POST /test-server/start: 200 {state:"up"} or 202 {state:"starting"} (poll TestServerStatus). 503 low_memory /
    /// too_many_test_servers and 403 test_not_allowed come back as BrokerException codes with the broker's message.</summary>
    public async Task<TestServerInfo> TestServerStart(Lease lease, CancellationToken ct = default) =>
        ToTestServer(await Send(HttpMethod.Post, "/api/v1/test-server/start", new { }, lease.LeaseToken, ct)) ?? new("down", false, null);

    /// <summary>A split-screen guest seat for player 1 (needs player 1's lease). The answer is a normal lease, never with a device token.</summary>
    public async Task<Lease> GuestSession(Lease player1, CancellationToken ct = default) =>
        ToLease(await Send(HttpMethod.Post, "/api/v1/sessions/guest", new { }, player1.LeaseToken, ct));

    /// <summary>"Pick your name" (feature "pick"): everyone this PC may play as. <paramref name="bearer"/> is a lease or
    /// device token of this PC. Each item: {name, playing, visitor?}.</summary>
    public async Task<JsonArray> People(string bearer, CancellationToken ct = default) =>
        (await Send(HttpMethod.Get, "/api/v1/people", bearer: bearer, ct: ct))["people"]?.DeepClone() as JsonArray ?? [];

    /// <summary>Plays as <paramref name="person"/> from the list, or makes visitor <paramref name="newVisitor"/> (an account
    /// that stays) and plays as them. <paramref name="bearer"/>: player 1's lease token, or this PC's device token for a
    /// one-player pick. The answer is a normal lease, never with a device token (nothing is saved on this PC).</summary>
    public async Task<Lease> PickSession(string bearer, string? person, string? newVisitor, CancellationToken ct = default)
    {
        var body = new JsonObject { ["serverSignin"] = true };
        if (newVisitor != null) body["newVisitor"] = newVisitor; else body["person"] = person;
        return ToLease(await Send(HttpMethod.Post, "/api/v1/sessions/pick", body, bearer, ct));
    }

    /// <summary>The optional features a broker lists in GET /status ("guests", "pick"); none on older brokers.</summary>
    public static HashSet<string> Features(JsonNode? status) =>
        status?["features"] is JsonArray a ? a.Select(f => f?.GetValueKind() == System.Text.Json.JsonValueKind.String ? f.GetValue<string>() : null).OfType<string>().ToHashSet() : [];

    public async Task<McToken> GetMinecraftToken(Lease lease, CancellationToken ct = default)
    {
        var j = await Send(HttpMethod.Post, "/api/v1/sessions/minecraft-token", new { }, lease.LeaseToken, ct);
        return new McToken(j["username"]!.GetValue<string>(), j["uuid"]!.GetValue<string>(), j["accessToken"]!.GetValue<string>());
    }

    /// <summary>Read-only lobby view: test mode, free accounts, who is playing. Older brokers: falls back to /health.
    /// Names come only for the home network or a known PC: <paramref name="bearer"/> (a device or lease token for THIS
    /// host) makes this PC known; without it an away caller gets playing [] and playingCount.</summary>
    public async Task<JsonNode> GetStatus(string? bearer = null, CancellationToken ct = default)
    {
        try { return await Send(HttpMethod.Get, "/api/v1/status", bearer: bearer, ct: ct); }
        catch (BrokerException e) when (e.Code == "not_found" || e.Code == "404")
        {
            await Send(HttpMethod.Get, "/api/v1/health", ct: ct);
            return new JsonObject { ["ok"] = true, ["testMode"] = false, ["accounts"] = new JsonObject { ["total"] = 0, ["free"] = 0 }, ["playing"] = new JsonArray() };
        }
    }

    public Task Heartbeat(Lease lease, CancellationToken ct = default) => Send(HttpMethod.Post, "/api/v1/sessions/heartbeat", new { }, lease.LeaseToken, ct);

    /// <summary>Gives the account back. While the server still sees the player online it answers 409; it releases on quit itself, so retry briefly.</summary>
    public async Task Release(Lease lease)
    {
        for (var i = 0; i < 6; i++)
        {
            try { await Send(HttpMethod.Delete, "/api/v1/sessions", bearer: lease.LeaseToken); return; }
            catch (BrokerException e) when (e.Code == "still_online") { await Task.Delay(5000); }
            catch (BrokerException e) when (e.Code == "no_session") { return; } // already released by the server
            catch (BrokerException) { return; } // server unreachable: its lease timeout cleans up
        }
    }

    public void Dispose() => _http.Dispose();
}
