using System.Reflection;
using System.Text.Json.Nodes;

namespace McShared;

/// <summary>An error the page shows with friendly wording (code -> title/hint in app.js).</summary>
public sealed class UiError(string code, string message, string? person = null) : Exception(message)
{
    public string Code { get; } = code;
    public string? Person { get; } = person;
}

/// <summary>What the window host can do with game windows in split-screen.</summary>
public interface IGameWindows
{
    /// <summary>Screen rectangle of player <paramref name="index"/> (0-based) out of <paramref name="count"/>: its
    /// SplitLayout rectangle on the launcher's monitor, in the game's (SDL's) window coordinates: top-left origin,
    /// physical pixels on Windows, points on macOS. The tile mod puts the borderless window there. Null = unknown.</summary>
    Task<System.Drawing.Rectangle?> SplitTile(int index, int count);
    /// <summary>Fallback launch size (Minecraft's --width/--height) when the tile mod isn't used: the game area that fits
    /// the SplitLayout rectangle with a normal window frame, or null to let the game choose.</summary>
    (int width, int height)? SplitSize(int index, int count);
    /// <summary>Called once all game windows are up (games in player order); games with Tiled set place themselves.</summary>
    Task Arrange(IReadOnlyList<GameProcess> games);
}

/// <summary>
/// Console-style split-screen on one monitor's working area (taskbar / menu bar excluded), in player order:
/// 1 = the whole area; 2 = top | bottom halves; 3 = player 1 on the top half, players 2 and 3 in the bottom-left and
/// bottom-right quarters; 4 = 2x2 grid (top-left, top-right, bottom-left, bottom-right). Odd pixels go to the
/// right / bottom windows, so the rectangles cover the area exactly.
/// </summary>
public static class SplitLayout
{
    public static System.Drawing.Rectangle[] Rects(int count, System.Drawing.Rectangle area)
    {
        int x = area.X, y = area.Y, w = area.Width, h = area.Height, hw = w / 2, hh = h / 2;
        System.Drawing.Rectangle R(int rx, int ry, int rw, int rh) => new(rx, ry, rw, rh);
        var top = R(x, y, w, hh);
        var bottomLeft = R(x, y + hh, hw, h - hh);
        var bottomRight = R(x + hw, y + hh, w - hw, h - hh);
        return count switch
        {
            <= 1 => [area],
            2 => [top, R(x, y + hh, w, h - hh)],
            3 => [top, bottomLeft, bottomRight],
            _ => [R(x, y, hw, hh), R(x + hw, y, w - hw, hh), bottomLeft, bottomRight],
        };
    }
}

/// <summary>
/// Everything behind the pixel launcher page, shared by the Windows (WebView2) and macOS (Photino) hosts.
/// Page -> host: JSON {id, type, ...}. Host -> page: {id, ok, data|error} replies and {event, ...} events.
/// </summary>
public sealed class AppCore(Action<string> post, IGameWindows windows, IUpdateHost? updateHost = null)
{
    private readonly Settings _s = Settings.Load();
    private BrokerClient? _broker;
    private string? _brokerKey;
    private readonly List<BrokerClient> _retired = [];
    private readonly HashSet<int> _slots = []; // player slots (games/pN) with a game running
    private bool _busy;
    private CancellationTokenSource? _playCts;
    private int _running;
    private string? _notice; // update notice for the home screen (null = none)
    private bool _noticeSticky; // set by an update attempt: a later check doesn't clear it
    private bool _trialWatch;
    private HashSet<string> _features = []; // optional broker features from the last GET /status ("guests")
    private readonly List<LiveLease> _live = []; // leases of running games (Watch owns them), for status calls
    private DeviceBearer? _deviceBearer; // one saved device token, decrypted once per host + saved entry

    private sealed record LiveLease(string BrokerId, int Slot, Lease Lease);
    /// <summary>Cache key: the broker client id (host:port/fingerprint) and the saved entry's SecretStore reference.</summary>
    private sealed record DeviceBearer(string BrokerId, string Stored, string? Token);

    /// <summary>Games still running (the host asks before closing).</summary>
    public int Running => _running;

    private void Post(JsonObject msg) { try { post(msg.ToJsonString()); } catch (Exception e) { Log.Error("post to page failed", e); } }

    private void Event(string name, JsonObject? data = null)
    {
        var m = data ?? new JsonObject();
        m["event"] = name;
        Post(m);
    }

    public async Task HandleMessage(string json)
    {
        int id = 0; string type = "";
        try
        {
            var m = JsonNode.Parse(json)!.AsObject();
            id = m["id"]?.GetValue<int>() ?? 0;
            type = m["type"]?.GetValue<string>() ?? "";
            JsonNode? data = type switch
            {
                "init" => Init(),
                "setup" => await Setup(m),
                "status" => await Status(),
                "setSound" => SetSound(m),
                "setMode" => SetMode(m),
                "forget" => await Forget(m),
                "play" => await Play(m),
                "people" => await People(),
                "cancel" => CancelPlay(),
                "checkUpdate" => UpdateJson(await CheckUpdate(true)),
                "applyUpdate" => await ApplyUpdate(),
                _ => throw new UiError("error", $"Unknown request {type}"),
            };
            Post(new JsonObject { ["id"] = id, ["ok"] = true, ["data"] = data });
        }
        catch (Exception e)
        {
            var (code, person) = e switch { UiError u => (u.Code, u.Person), BrokerException b => (b.Code ?? "error", null), _ => ("error", (string?)null) };
            if (type != "status") Log.Info($"{type} failed: {code}: {e.Message}");
            if (code == "error" && e is not UiError) Log.Error($"{type} crashed", e);
            Post(new JsonObject { ["id"] = id, ["ok"] = false, ["error"] = new JsonObject { ["code"] = code, ["message"] = e.Message, ["person"] = person } });
        }
    }

    // ---------------- handlers ----------------

    private string? HostKey() { try { return BrokerClient.NormalizeFingerprint(_s.Fingerprint); } catch { return null; } }

    private static string FormatFp(string hex) => string.Join(':', Enumerable.Range(0, hex.Length / 2).Select(i => hex.Substring(i * 2, 2)));

    private (string host, int port) Address() => BrokerClient.ParseAddress(_s.Server, _s.Port);

    private BrokerClient Broker()
    {
        var key = HostKey();
        var (host, port) = Address();
        if (key == null || host.Length == 0) throw new UiError("not_configured", "Enter the host's address and security code first.");
        var id = $"{host}:{port}/{key}";
        if (_broker == null || _brokerKey != id)
        {
            if (_broker != null) { lock (_retired) _retired.Add(_broker); DisposeRetired(); }
            _broker = new BrokerClient(host, port, key); _brokerKey = id;
        }
        return _broker;
    }

    /// <summary>Replaced clients may still be in use by Play/Watch (heartbeats, Release): dispose them only once nothing runs.</summary>
    private void DisposeRetired()
    {
        lock (_retired)
        {
            if (_busy || Volatile.Read(ref _running) > 0) return;
            foreach (var b in _retired) b.Dispose();
            _retired.Clear();
        }
    }

    private JsonArray SavedJson()
    {
        var key = HostKey();
        var arr = new JsonArray();
        if (key == null) return arr;
        foreach (var r in RememberedStore.ForHost(key))
            arr.Add(new JsonObject { ["person"] = r.Person, ["lastPlayed"] = r.LastPlayed?.ToUniversalTime().ToString("o"), ["testServer"] = r.TestServer });
        return arr;
    }

    private JsonObject SettingsJson() => new()
    {
        ["server"] = _s.Server,
        ["fingerprint"] = HostKey() is { } k ? FormatFp(k) : _s.Fingerprint,
        ["soundOn"] = _s.SoundOn,
        ["playerCount"] = _s.PlayerCount, // 1-4 players on this PC
        ["players"] = new JsonArray([.. _s.Players.Select(p => (JsonNode)p)]), // screens 2-4 last time: names or "guest"
        ["player1"] = _s.Player1, // the classic window pre-fills its name box with it
    };

    private JsonNode Init()
    {
        Log.Info($"{Platform.AppName} {Updater.InfoVersion} on {Platform.Describe()}; data {Paths.Root}");
        if (Updater.IsTrial && !_trialWatch)
        {
            _trialWatch = true;
            SetNotice($"UncleCraft is updated to v{Version}.");
            _ = TrialHealth();
        }
        _ = CheckUpdate(false); // answers with an "update" event
        return new JsonObject
        {
            ["configured"] = HostKey() != null && _s.Server.Trim().Length > 0,
            ["settings"] = SettingsJson(),
            ["saved"] = SavedJson(),
            ["version"] = Version,
            ["versionText"] = VersionText, // "v0.2.6"
            ["platform"] = Platform.Name,
            ["logPath"] = Log.FilePath,
            ["update"] = UpdateJson(Updater.Last ?? new UpdateCheck("checking")),
            ["features"] = FeaturesJson(), // last known; the page's status polls carry the fresh list
        };
    }

    private static string Version => Assembly.GetEntryAssembly()?.GetName().Version?.ToString(3) ?? "?";

    /// <summary>The always-visible version label: "v0.2.6" (a build from source shows its release's number too).</summary>
    public static string VersionText => $"v{Version}";

    // ---------------- updates ----------------

    private JsonObject UpdateJson(UpdateCheck st) => new()
    {
        ["state"] = st.State, ["version"] = st.Release?.Version, ["current"] = Version, ["reason"] = st.Reason, ["notice"] = _notice,
    };

    private void SetNotice(string text) { _notice = text; _noticeSticky = true; }

    /// <summary>
    /// A notice from the window host (macOS: "allow Accessibility to arrange the games"), shown on the home screen chip.
    /// Posted 5 s later: the page's "update" event also resets the launch screen's title while Play is still open,
    /// and that screen closes 3.5 s after "ingame".
    /// </summary>
    public void HostNotice(string text)
    {
        SetNotice(text);
        _ = Task.Delay(5000).ContinueWith(_ => Event("update", UpdateJson(Updater.Last ?? new UpdateCheck("checking"))), TaskScheduler.Default);
    }

    /// <summary>
    /// The check used right before installing. The 10-minute cache is fine for "nothing to do", but a cached "available"
    /// may name a release that has since been replaced by a newer one (a check at 17:50 said 0.2.3, 0.2.5 came out at
    /// 17:52, Play at 17:58 installed 0.2.3). So an update is only installed from a fresh look at GitHub.
    /// </summary>
    private async Task<UpdateCheck> CheckBeforeInstall()
    {
        var st = await CheckUpdate(false);
        return st.State is "available" or "available-optout" ? await CheckUpdate(true) : st;
    }

    /// <summary>Checks (cached 10 minutes unless forced) and tells the page: {event:"update", state, version, current, reason, notice}.</summary>
    private async Task<UpdateCheck> CheckUpdate(bool force)
    {
        var st = await Updater.Check(force);
        if (!_noticeSticky)
            _notice = st.State switch
            {
                "failed" => "Couldn't check for updates.",
                // a plain label, not a button: --no-update / UNCLECRAFT_NO_UPDATE=1 (builds from source update like the rest)
                "available-optout" => $"Updates are off on this copy (v{st.Release!.Version} is on GitHub).",
                _ => null,
            };
        Event("update", UpdateJson(st));
        return st;
    }

    /// <summary>
    /// Downloads, verifies and starts the new version; on success this process exits. Any failure is logged, shown as a
    /// notice, and the caller carries on (Play goes on with this version). Cancel stops the download part.
    /// </summary>
    private async Task InstallUpdate(ReleaseManifest r)
    {
        if (Volatile.Read(ref _running) > 0) throw new UiError("update_quit_game", "Quit Minecraft to update UncleCraft first.");
        using var cts = new CancellationTokenSource();
        _playCts = cts;
        Event("phase", new JsonObject { ["phase"] = "update", ["version"] = r.Version });
        var shown = 0L;
        try
        {
            var file = await Updater.Download(r, (done, total) =>
            {
                var now = Environment.TickCount64;
                if (now - shown < 200 && done < total) return;
                shown = now;
                Event("progress", new JsonObject { ["stage"] = "update", ["doneBytes"] = done, ["totalBytes"] = total, ["doneFiles"] = 0, ["totalFiles"] = 1, ["done"] = false });
            }, cts.Token);
            _playCts = null;
            cts.Token.ThrowIfCancellationRequested();
            Event("phase", new JsonObject { ["phase"] = "update-apply", ["version"] = r.Version }); // no cancel from here
            await Updater.Apply(r, file, updateHost);
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            throw new UiError("cancelled", "Stopped. Press Play when you're ready.");
        }
        catch (Exception e)
        {
            Log.Error($"update to {r.Version} failed; staying on {Version}", e);
            SetNotice(e is UpdateException { Notice: { } n } ? n : $"Update failed, playing on v{Version} for now.");
            Event("update", UpdateJson(Updater.Last ?? new UpdateCheck("failed")));
        }
        finally { _playCts = null; }
    }

    /// <summary>Bridge "applyUpdate": installs an available update now (also on an opted-out copy, which Play never forces).</summary>
    private async Task<JsonNode> ApplyUpdate()
    {
        if (_busy) throw new UiError("error", "Already starting a game.");
        _busy = true;
        try
        {
            var st = await CheckBeforeInstall();
            if (st.State is "available" or "available-optout") await InstallUpdate(st.Release!);
            return UpdateJson(Updater.Last ?? st);
        }
        finally { _busy = false; }
    }

    /// <summary>
    /// Started with --update-trial: report healthy once the page is up (init) and the host answered a status call, or
    /// after 45 s with the host offline. Until then the old version waits and rolls back if this one dies.
    /// </summary>
    private async Task TrialHealth()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(45));
        while (!cts.IsCancellationRequested)
        {
            try { var b = Broker(); await b.GetStatus(StatusBearer(), cts.Token); break; }
            catch (Exception)
            {
                try { await Task.Delay(3000, cts.Token); } catch (OperationCanceledException) { /* 45 s are up */ }
            }
        }
        Updater.MarkHealthy();
    }

    private async Task<JsonNode> Setup(JsonObject m)
    {
        var server = m["server"]?.GetValue<string>()?.Trim() ?? "";
        var fp = m["fingerprint"]?.GetValue<string>() ?? "";
        if (server.Length == 0) throw new UiError("error", "Enter the host's address.");
        string key;
        try { key = BrokerClient.NormalizeFingerprint(fp); } catch (BrokerException e) { throw new UiError("error", e.Message); }
        (string host, int port) addr;
        try { addr = BrokerClient.ParseAddress(server, _s.Port); } catch { throw new UiError("error", "That address doesn't look right. Use an IP like 192.168.1.20 or a name like uncle.example.org."); }
        using var probe = new BrokerClient(addr.host, addr.port, key);
        var st = await probe.GetStatus();
        _features = BrokerClient.Features(st);
        _s.Server = server; _s.Fingerprint = FormatFp(key); _s.Save(); // Broker() makes a new client only if host/key changed
        Log.Info($"setup ok: host {addr.host}:{addr.port}, mode {st["mode"]}");
        return new JsonObject
        {
            ["settings"] = SettingsJson(), ["saved"] = SavedJson(),
            ["testMode"] = st["testMode"]?.GetValue<bool>() ?? false,
            ["features"] = FeaturesJson(),
        };
    }

    private async Task<JsonNode> Status()
    {
        var broker = Broker();
        var st = await broker.GetStatus(StatusBearer());
        _features = BrokerClient.Features(st);
        return st;
    }

    /// <summary>
    /// What makes this PC "known" to the current host on a status call (away from home the host lists names only then):
    /// a running game's lease (player 1's, not a guest's), else the most recently played saved login's device token.
    /// The token is decrypted once (macOS: a Keychain read) and cached per host + saved entry, so another host, a
    /// re-saved or forgotten login, or a changed address/fingerprint reads afresh. Unreadable: null (no header).
    /// Call right after Broker(), which sets the current host id. Never logged.
    /// </summary>
    private string? StatusBearer()
    {
        var id = _brokerKey; var key = HostKey();
        if (id == null || key == null) return null;
        lock (_live)
        {
            var live = _live.Where(l => l.BrokerId == id).OrderBy(l => l.Lease.GuestOf != null).ThenBy(l => l.Slot).FirstOrDefault();
            if (live != null) return live.Lease.LeaseToken;
        }
        var r = RememberedStore.ForHost(key).OrderByDescending(x => x.LastPlayed ?? x.SavedAt).FirstOrDefault();
        if (r == null) { _deviceBearer = null; return null; }
        if (_deviceBearer is { } c && c.BrokerId == id && c.Stored == r.ProtectedToken) return c.Token;
        string? token = null;
        try { token = RememberedStore.Token(r); } catch { /* unreadable: send nothing */ }
        _deviceBearer = new DeviceBearer(id, r.ProtectedToken, string.IsNullOrEmpty(token) ? null : token);
        return _deviceBearer.Token;
    }

    private JsonArray FeaturesJson() => new([.. _features.Order().Select(f => (JsonNode)f)]);

    /// <summary>
    /// Waits while the host's game server is waking up (it sleeps after 20 minutes with nobody playing, and logging in
    /// wakes it). Older brokers don't report it: then this returns at once.
    /// </summary>
    /// <summary>Quiet hours on the broker (Paper never wakes then): says when it reopens, in this PC's local time.</summary>
    private static string ClosedMessage(string? closedUntil) =>
        DateTimeOffset.TryParse(closedUntil, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var t)
            ? $"The server is closed for the night. It opens again at {t.ToLocalTime():t}."
            : "The server is closed for the night. Try again in the morning.";

    private static async Task WaitForServer(BrokerClient broker, Action<string> status, CancellationToken ct)
    {
        var deadline = DateTime.Now.AddMinutes(3);
        var told = false;
        while (true)
        {
            JsonNode st;
            try { st = await broker.GetStatus(ct: ct); }
            catch (BrokerException) { return; }
            var paper = st["paper"]?.GetValue<string>();
            if (paper == "closed")
                throw new UiError("server_closed", ClosedMessage(st["closedUntil"]?.GetValue<string>()));
            if (paper is null or "up")
            {
                if (told) Log.Info("server is awake");
                return;
            }
            if (!told)
            {
                Log.Info($"server is {paper}: waiting for it to wake up");
                status("Waking up the server. This takes about 30 seconds...");
                told = true;
            }
            if (DateTime.Now > deadline)
                throw new UiError("server_asleep", "The server didn't wake up in time. Try again in a minute, or ask the host.");
            await Task.Delay(2000, ct);
        }
    }

    /// <summary>
    /// Starts the host's test server for this lease, or finds it up. Paper takes 30-60 s: polls every 3 s while it says
    /// "starting" (Cancel stops the wait), and gives up after 3 minutes. 503 low_memory / too_many_test_servers and 403
    /// test_not_allowed come back from the broker as BrokerException codes.
    /// </summary>
    private async Task StartTestServer(BrokerClient broker, Lease lease, CancellationToken ct)
    {
        Event("phase", new JsonObject { ["phase"] = "test", ["person"] = lease.Person });
        Log.Info($"test server: start requested for {lease.Person} (was {lease.TestServer?.State})");
        var st = await broker.TestServerStart(lease, ct);
        var deadline = DateTime.Now.AddMinutes(3);
        var since = DateTime.Now;
        while (st.State == "starting")
        {
            if (DateTime.Now > deadline)
                throw new UiError("test_down", "The test server didn't start in 3 minutes. Try again, or ask the host.", lease.Person);
            Event("status", new JsonObject { ["text"] = $"Starting the test server… ({(int)(DateTime.Now - since).TotalSeconds} s, usually 30-60 s)" });
            await Task.Delay(3000, ct);
            st = await broker.TestServerStatus(lease, ct);
        }
        if (st.State != "up")
            throw new UiError("test_down", "The test server stopped while starting. Try again, or ask the host.", lease.Person);
        Log.Info($"test server is up for {lease.Person} ({(int)(DateTime.Now - since).TotalSeconds} s)");
    }

    private JsonNode? SetSound(JsonObject m) { _s.SoundOn = m["on"]?.GetValue<bool>() ?? true; _s.Save(); return null; }
    /// <summary>{players: 1-4}; an older page sends {split: bool}.</summary>
    private JsonNode? SetMode(JsonObject m)
    {
        var n = m["players"]?.GetValue<int>() ?? (m["split"]?.GetValue<bool>() == true ? 2 : 1);
        _s.PlayerCount = Math.Clamp(n, 1, Settings.MaxPlayers);
        _s.Save();
        return null;
    }

    private async Task<JsonNode> Forget(JsonObject m)
    {
        var person = m["person"]?.GetValue<string>() ?? "";
        var key = HostKey();
        if (key != null)
        {
            var r = RememberedStore.ForHost(key).FirstOrDefault(x => x.Person.Equals(person, StringComparison.OrdinalIgnoreCase));
            if (r != null)
            {
                string? token = null;
                try { token = RememberedStore.Token(r); } catch { /* unreadable */ }
                RememberedStore.Remove(key, r.Person);
                if (_deviceBearer?.Stored == r.ProtectedToken) _deviceBearer = null;
                if (token != null) { try { await Broker().ForgetDevice(token); } catch { /* host offline: token expires anyway */ } }
            }
        }
        return new JsonObject { ["saved"] = SavedJson() };
    }

    // ---------------- play ----------------

    /// <summary>F2 "pick your name": the names this PC may play as ({people: [{name, playing, visitor?}]}).</summary>
    private async Task<JsonNode> People()
    {
        var broker = Broker();
        return new JsonObject { ["people"] = await broker.People(PickBearer()) };
    }

    /// <summary>Proof that this PC is set up on the server (a running game's lease or a saved login), for the name list
    /// and a one-player pick. Saves nothing and logs nobody in.</summary>
    private string PickBearer() => StatusBearer()
        ?? throw new UiError("pick_needs_login", "This PC needs one saved player first. Log in once with a password or invite code, then everyone can pick their name.");

    private static PlayerChoice ParseChoice(JsonNode n, string hostKey)
    {
        var kind = n["kind"]?.GetValue<string>();
        var person = n["person"]?.GetValue<string>() ?? "";
        if (kind == "saved")
        {
            var r = RememberedStore.ForHost(hostKey).FirstOrDefault(x => x.Person.Equals(person, StringComparison.OrdinalIgnoreCase))
                ?? throw new UiError("device_token_invalid", $"{person} isn't saved on this computer any more.", person);
            return new SavedChoice(r);
        }
        if (kind == "guest") return new GuestChoice();
        if (kind is "pick" or "visitor")
        {
            // a new visitor's name is also their in-game name (older people on the list may have spaces)
            var mcSafe = person.Length is >= 3 and <= 16 && person.All(ch => ch is (>= 'A' and <= 'Z') or (>= 'a' and <= 'z') or (>= '0' and <= '9') or '_');
            if (kind == "visitor" && !mcSafe) throw new UiError("bad_name", "A name is 3-16 letters, numbers or _ (no spaces).");
            if (person.Length == 0) throw new UiError("error", "Pick a name first.");
            return new PickChoice(person, kind == "visitor");
        }
        if (kind == "invite")
        {
            var code = BrokerClient.NormalizeInvite(n["code"]?.GetValue<string>() ?? "")
                ?? throw new UiError("invite_invalid", "An invite code is 16 letters and numbers, like ABCD-EFGH-JKMN-PQRS.");
            var pw = n["newPassword"]?.GetValue<string>();
            if (string.IsNullOrEmpty(pw)) pw = null;
            else if (pw.Length < 10) throw new UiError("password_too_short", "Your new password needs at least 10 characters.");
            return new InviteChoice(code, pw);
        }
        return new PasswordChoice(person, n["password"]?.GetValue<string>() ?? "", n["remember"]?.GetValue<bool>() ?? true);
    }

    private async Task<JsonNode?> Play(JsonObject m)
    {
        if (_busy) throw new UiError("error", "Already starting a game.");
        // Play always runs the newest signed release: a newer one is installed first (this process then exits).
        // GitHub unreachable or a failed update: play on this version (CheckUpdate/InstallUpdate show the notice).
        _busy = true;
        try
        {
            var upd = await CheckBeforeInstall();
            if (upd.State == "available") await InstallUpdate(upd.Release!);
        }
        finally { _busy = false; }
        var broker = Broker();
        var brokerId = _brokerKey!;
        var hostKey = HostKey()!;
        // target "test": the host's separate test server (only for people the host allows), one player, no voice
        var target = m["target"]?.GetValue<string>();
        if (target is not (null or "test")) throw new UiError("error", $"Unknown server {target}.");
        var test = target == "test";
        var choices = m["players"]!.AsArray().Select(n => ParseChoice(n!, hostKey)).ToList();
        if (choices.Count == 0 || choices[0] is GuestChoice)
            throw new UiError("error", "Pick player 1 first; a guest plays next to them.");
        if (test && choices.Count > 1)
            throw new UiError("test_single", "The test server is for one player at a time. Switch to 1 player and try again.");
        if (choices.Count > Settings.MaxPlayers)
            throw new UiError("error", $"Up to {Settings.MaxPlayers} players fit on one PC.");
        var people = choices.Where(c => c is not GuestChoice).Select(c => c.Name).ToList();
        if (people.Distinct(StringComparer.OrdinalIgnoreCase).Count() != people.Count)
            throw new UiError("error", "Each screen needs a different person (or a guest).");
        // F2 "Switch player": one new player back into screen <seat> (0-based) of a running <of>-player split-screen
        var seat = m["seat"]?.GetValue<int>() ?? 0;
        var of = m["of"]?.GetValue<int>() ?? 0;
        var reseat = of > 1 && choices.Count == 1 && seat >= 0 && seat < of && of <= Settings.MaxPlayers && !test;
        if (!reseat) { seat = 0; of = 0; }
        if (choices[0] is PasswordChoice) _s.Player1 = choices[0].Name;
        if (choices.Count > 1) _s.Players = [.. choices.Skip(1).Select(c => c is GuestChoice ? "guest" : c.Name)];
        _s.Save();

        _busy = true;
        using var cts = new CancellationTokenSource();
        _playCts = cts;
        var leases = new List<Lease>();
        PlayerChoice? current = null;
        Log.Info(test ? "play: 1 player on the TEST SERVER" : $"play: {choices.Count} player(s)");
        try
        {
            var installer = new GameInstaller(broker,
                text => Event("status", new JsonObject { ["text"] = text }),
                p => Event("progress", new JsonObject
                {
                    ["stage"] = p.Stage, ["doneBytes"] = p.DoneBytes, ["totalBytes"] = p.TotalBytes,
                    ["doneFiles"] = p.DoneFiles, ["totalFiles"] = p.TotalFiles, ["done"] = p.Done,
                }));
            var game = await installer.Install(cts.Token);

            foreach (var c in choices)
            {
                cts.Token.ThrowIfCancellationRequested();
                current = c;
                Event("phase", new JsonObject { ["phase"] = "login", ["person"] = c.Name });
                // a guest needs player 1's lease: player 1 is always logged in first
                // a picked name (F2) plays on player 1's lease, or on this PC's saved login when it is player 1 itself
                var lease = c switch
                {
                    GuestChoice => await broker.GuestSession(leases[0], cts.Token),
                    PickChoice pc => await broker.PickSession(leases.Count > 0 ? leases[0].LeaseToken : PickBearer(),
                        pc.NewVisitor ? null : pc.Person, pc.NewVisitor ? pc.Person : null, cts.Token),
                    _ => await Logins.LoginAs(broker, c, hostKey),
                };
                leases.Add(lease);
                Log.Info($"lease: {lease.Person} on {lease.AccountName}{(lease.GuestOf != null ? $" (guest of {lease.GuestOf})" : "")}");
            }
            Event("saved", new JsonObject { ["saved"] = SavedJson() });

            if (test)
            {
                // the live server's sleep state doesn't matter here: start (or find) the test server instead
                if (leases[0].TestServer == null)
                    throw new UiError("test_not_allowed", "This account can't use the test server.", choices[0].Name);
                await StartTestServer(broker, leases[0], cts.Token);
            }
            else
            {
                // the host's server sleeps when nobody plays; logging in woke it, so wait until it's ready
                await WaitForServer(broker, text => Event("status", new JsonObject { ["text"] = text }), cts.Token);
            }
            // each player's extra client mods (Cobblemon...): personal ones on every launch, the test server's on a
            // test launch only. Most people have none: their game gets exactly the host's mods.
            var extraMods = new List<List<ModInfo>>();
            foreach (var l in leases) extraMods.Add(await installer.FetchExtraMods(l.LeaseToken, test, cts.Token));
            cts.Token.ThrowIfCancellationRequested(); // last point Back can stop it: after this games start
            _playCts = null;

            Event("phase", new JsonObject { ["phase"] = "starting" });
            var games = new List<GameProcess>();
            var started = leases.ToList();
            for (var i = 0; i < started.Count; i++)
            {
                var lease = started[i];
                current = choices[i];
                // The game connection: through the encrypted tunnel when the host offers it, else straight to Paper.
                // test: always the tunnel with target "test", and no voice relay (the test server has no voice chat)
                var (address, conn) = await GameConnection.Open(broker, hostKey, lease, lease.ServerHost ?? Address().host, target);
                GameProcess gp;
                int slot;
                lock (_slots) { slot = 1; while (_slots.Contains(slot)) slot++; _slots.Add(slot); } // lowest free games/pN
                try
                {
                    // Fetched right before each launch: in interim mode this is a short-lived one-time join name.
                    var token = await broker.GetMinecraftToken(lease);
                    // split-screen: its own screen area (the tile mod places it; the size is the fallback without it)
                    var (screen, screens) = reseat ? (seat, of) : (i, started.Count);
                    var tile = screens > 1 ? await windows.SplitTile(screen, screens) : null;
                    var size = screens > 1 ? windows.SplitSize(screen, screens) : null;
                    gp = GameLauncher.Launch(game, slot, token, address, size?.width, size?.height, tile, extraMods[i],
                        screens > 1 ? screen + 1 : null); // split-screen: player screen+1 gets a pad by pressing A
                }
                catch { conn?.Dispose(); lock (_slots) _slots.Remove(slot); throw; }
                games.Add(gp);
                if (lease.GuestOf == null) RememberedStore.Touch(hostKey, lease.Person);
                _ = Watch(broker, brokerId, lease, gp, conn, reseat ? seat : i, reseat ? of : started.Count);
                leases.Remove(lease); // owned by Watch() now
                if (i < started.Count - 1) await Task.Delay(10_000); // stagger startup: one game boots at a time
            }
            current = null;
            Event("saved", new JsonObject { ["saved"] = SavedJson() });

            Event("phase", new JsonObject { ["phase"] = "booting" });
            var deadline = DateTime.Now.AddMinutes(4);
            while (DateTime.Now < deadline)
            {
                var dead = games.FirstOrDefault(g => g.Proc.HasExited);
                if (dead != null)
                    throw new UiError("java_failed", $"Minecraft closed while starting (exit code {dead.Proc.ExitCode}). Details: {Path.Combine(Paths.GameDir(dead.Slot), "launcher-java.log")}");
                if (games.All(g => g.WindowReady)) break;
                await Task.Delay(1000);
            }
            await windows.Arrange(games);
            Event("phase", new JsonObject { ["phase"] = "ingame" });
            return null;
        }
        catch (BrokerException e) when (e.Code == "no_free_account" && choices.Count > 1)
        {
            // all or nothing: the seats already taken for this launch go back
            foreach (var l in leases) _ = broker.Release(l);
            throw new UiError("no_free_account", $"The server is full: not enough free seats for {choices.Count} players; try fewer.", current?.Name);
        }
        catch (BrokerException e)
        {
            foreach (var l in leases) _ = broker.Release(l);
            throw new UiError(e.Code ?? "error",
                e.Code == "server_closed" ? ClosedMessage(e.Body?["closedUntil"]?.GetValue<string>()) : e.Message, current?.Name);
        }
        catch (UiError)
        {
            foreach (var l in leases) _ = broker.Release(l);
            throw;
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            foreach (var l in leases) _ = broker.Release(l);
            throw new UiError("cancelled", "Stopped. Press Play when you're ready.");
        }
        catch (Exception e)
        {
            Log.Error("play failed", e);
            foreach (var l in leases) _ = broker.Release(l);
            // the real message is in the log; the page gets kid-friendly wording
            throw e switch
            {
                HttpRequestException or TimeoutException or TaskCanceledException =>
                    new UiError("download_failed", "Couldn't download the game files. Check the internet and try again.", current?.Name),
                IOException or System.Text.Json.JsonException =>
                    new UiError("download_failed", "Some game files are broken or in use. Close Minecraft if it's open and try again.", current?.Name),
                _ => new UiError("error", "Something went wrong starting the game. Try again; if it keeps happening, tell the host.", current?.Name),
            };
        }
        finally { _playCts = null; _busy = false; DisposeRetired(); }
    }

    /// <summary>Back on the launch screen: stops the download/sign-in part of Play. Once games start it does nothing.</summary>
    private JsonNode? CancelPlay()
    {
        try { _playCts?.Cancel(); } catch (ObjectDisposedException) { /* Play just finished */ }
        return null;
    }

    /// <summary>Keeps the lease alive while the game runs, then gives the account back.</summary>
    /// <summary><paramref name="seat"/> (0-based) of <paramref name="of"/> screens: where this game sits, for "Switch player".</summary>
    private async Task Watch(BrokerClient broker, string brokerId, Lease lease, GameProcess gp, IDisposable? conn, int seat, int of)
    {
        Interlocked.Increment(ref _running);
        var live = new LiveLease(brokerId, gp.Slot, lease);
        lock (_live) _live.Add(live);
        try
        {
            var proc = gp.Proc;
            while (!proc.HasExited)
            {
                await Task.WhenAny(proc.WaitForExitAsync(), Task.Delay(60_000));
                if (!proc.HasExited) { try { await broker.Heartbeat(lease); } catch { /* server keeps the lease while the plugin sees us online */ } }
            }
            conn?.Dispose();
            lock (_live) _live.Remove(live); // released next: status calls fall back to the saved login
            await broker.Release(lease);
            Log.Info($"{lease.Person}'s game closed; lease released");
            Event("closed", new JsonObject { ["person"] = lease.Person, ["account"] = lease.AccountName });
        }
        catch (Exception e) { Log.Error("watch failed", e); }
        finally
        {
            conn?.Dispose();
            lock (_live) _live.Remove(live);
            lock (_slots) _slots.Remove(gp.Slot);
            // F2: the game's "Switch player" button wrote this before quitting: the page opens the name picker for that screen
            try
            {
                var flag = GameLauncher.SwitchFile(gp.Slot);
                if (gp.Proc.HasExited && File.Exists(flag))
                {
                    File.Delete(flag);
                    Log.Info($"{lease.Person} switched player on screen {seat + 1} of {of}");
                    Event("switch", new JsonObject { ["seat"] = seat, ["of"] = of, ["person"] = lease.Person });
                }
            }
            catch (Exception e) { Log.Error("switch player check failed", e); }
            Interlocked.Decrement(ref _running);
            DisposeRetired();
        }
    }
}
