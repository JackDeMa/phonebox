using System.Text.Json;
using System.Text.Json.Serialization;

namespace PhoneBox.Agent;

/// <summary>Settings › General › Safe Mode. On by default: see <see cref="SafeModeGate"/>.</summary>
public sealed class SafeModeConfig
{
    /// <summary>
    /// While on, automatic updates stay off and every kind of information the phone reads from this computer and every
    /// command it (or a rule, a macro, the Control Deck) runs needs its own permission, granted in Settings › Permissions.
    /// </summary>
    public bool Enabled { get; set; } = true;
    /// <summary>A notification on this computer when a command is blocked.</summary>
    public bool NotifyDesktop { get; set; } = true;
    /// <summary>A notification on the phone when a command it asked for is blocked.</summary>
    public bool NotifyPhone { get; set; } = true;
}

/// <summary>What a request or a run asks for: a kind of data, or one command.</summary>
/// <param name="Kind"><see cref="SafeModeGate.Data"/> or <see cref="SafeModeGate.Command"/>.</param>
/// <param name="Id">Stable id of the permission, e.g. <c>data:processes</c> or <c>command:shortcut:abc</c>.</param>
/// <param name="Key">The settings page's translation key for the label, or null for a label of the user's own (a shortcut's name).</param>
/// <param name="Label">The label in English (the page uses it when it has no translation).</param>
/// <param name="Detail">What exactly runs or is read (a command line, the keys, the steps of a macro), or null.</param>
public sealed record SafeRequest(string Kind, string Id, string? Key, string Label, string? Detail = null);

/// <summary>One permission as stored in permissions.json and shown in Settings › Permissions.</summary>
public sealed class SafePermission
{
    public string Id { get; set; } = "";
    public string Kind { get; set; } = SafeModeGate.Command;
    public string? Key { get; set; }
    public string Label { get; set; } = "";
    public string? Detail { get; set; }
    public bool Granted { get; set; }
    /// <summary>
    /// Denied for good: its requests are still blocked, but quietly (no notification, no highlight, not counted as waiting
    /// for a decision), until it is allowed or set back to "ask" in the settings.
    /// </summary>
    public bool Denied { get; set; }
    public long Created { get; set; }
    /// <summary>When the permission was last granted or revoked by hand.</summary>
    public long Changed { get; set; }
    /// <summary>How many requests were blocked since the permission was last changed by hand.</summary>
    public long Blocked { get; set; }
    public long LastBlocked { get; set; }
}

/// <summary>
/// Safe Mode: explicit, one-by-one permissions for everything the phone reads from this computer and for every command
/// that runs on it. The permissions live in permissions.json next to config.json, not in the settings: the agent adds an
/// entry (switched off) the first time something asks for it, and the settings page saves the whole config at once.
/// <para>Where it is enforced: every request on the phone's ports (USB tunnel, Wi-Fi) is classified by
/// <see cref="SafeModeRules.Classify"/> before it reaches its endpoint; the live state leaves out what is not allowed
/// field by field; every shortcut that runs (phone, rules, macros, cycles, the Control Deck, the charge guard) is
/// checked by <see cref="Shortcuts"/> before it starts; and an AI agent's permission prompt goes to the phone only when
/// allowed. The settings page on this computer is not gated: it is the place where the permissions are given.</para>
/// </summary>
public sealed class SafeModeGate
{
    public const string Data = "data";
    public const string Command = "command";
    /// <summary>Between two notifications for the same permission.</summary>
    internal const long NotifyEveryMs = 30_000;
    private const long SaveEveryMs = 30_000;

    /// <summary>The gate of the running agent, for the static code paths (<see cref="Shortcuts"/>); null in tests that set none.</summary>
    public static SafeModeGate? Current { get; set; }

    private readonly string _path;
    private readonly Func<SafeModeConfig> _config;
    private readonly ILogger _log;
    private readonly Func<long> _now;
    private readonly object _lock = new();
    private readonly Dictionary<string, SafePermission> _items = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _notified = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _logged = new(StringComparer.Ordinal);
    private bool _dirty;
    private long _savedAt;

    /// <summary>Shows a notification on this computer (title, text); set by the platform's tray.</summary>
    public static Action<string, string>? DesktopNotifier { get; set; }
    /// <summary>Sends a notification to the phone (title, text); set at startup.</summary>
    public Action<string, string>? PhoneNotifier { get; set; }

    /// <summary>Goes up on every change the settings page shows (a new entry, a grant, a blocked request).</summary>
    public long Version { get; private set; }

    public SafeModeGate(string path, Func<SafeModeConfig> config, ILogger log, Func<long>? now = null)
    {
        _path = path;
        _config = config;
        _log = log;
        _now = now ?? (() => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        Load();
    }

    public bool Enabled => _config().Enabled;

    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    private void Load()
    {
        try
        {
            if (!File.Exists(_path)) return;
            var list = JsonSerializer.Deserialize<List<SafePermission>>(File.ReadAllText(_path), Json) ?? [];
            foreach (var p in list)
                if (!string.IsNullOrWhiteSpace(p.Id) && p.Kind is Data or Command) _items[p.Id] = p;
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException)
        {
            // a damaged file grants nothing: every permission starts off again, and the file is written anew on the next change
            _log.LogWarning("Safe Mode: could not read {Path} ({Msg}); every permission is off", _path, ex.Message);
        }
    }

    /// <summary>Writes the file now when <paramref name="force"/>, otherwise at most every 30 s (counts of blocked requests).</summary>
    private void SaveLocked(bool force)
    {
        _dirty = true;
        var now = _now();
        if (!force && now - _savedAt < SaveEveryMs) return;
        try
        {
            var dir = Path.GetDirectoryName(_path);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
            var tmp = _path + ".tmp";
            AppPaths.WriteAllTextPrivate(tmp, JsonSerializer.Serialize(_items.Values.OrderBy(p => p.Id, StringComparer.Ordinal), Json));
            File.Move(tmp, _path, overwrite: true);
            _dirty = false;
            _savedAt = now;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _log.LogWarning("Safe Mode: could not write {Path}: {Msg}", _path, ex.Message);
        }
    }

    /// <summary>Writes what is still unsaved (the agent is stopping).</summary>
    public void Flush() { lock (_lock) if (_dirty) SaveLocked(force: true); }

    /// <summary>
    /// True when <paramref name="request"/> may go ahead: Safe Mode is off, or its permission is granted. Otherwise the
    /// permission is added (switched off) when it is new, the blocked request is counted, and for a command a notification
    /// says so (at most every 30 s per permission). Data requests notify only the first time: widgets poll.
    /// </summary>
    public bool Allow(SafeRequest request, bool notify = true)
    {
        if (!Enabled) return true;
        bool created;
        lock (_lock)
        {
            if (_items.TryGetValue(request.Id, out var known))
            {
                // the label and the detail follow the configuration (a renamed shortcut, an edited command)
                if (known.Label != request.Label || known.Detail != request.Detail || known.Key != request.Key)
                {
                    // a command whose content changed is a new command: a grant (or a denial) given to the old one does not
                    // carry over, so the new command is asked about again
                    if (known.Kind == Command && (known.Granted || known.Denied) && known.Detail != request.Detail)
                    {
                        known.Granted = false;
                        known.Denied = false;
                        known.Blocked = 0;
                        known.Changed = _now();
                        _log.LogWarning("Safe Mode: {Id} changed since it was decided; it needs a new decision", request.Id);
                    }
                    known.Label = request.Label;
                    known.Detail = request.Detail;
                    known.Key = request.Key;
                    Version++;
                    SaveLocked(force: true);
                }
                if (known.Granted) return true;
                // denied: blocked without a sound, and nothing changes that the settings page would show again
                if (known.Denied) return false;
                created = false;
            }
            else
            {
                known = new SafePermission
                {
                    Id = request.Id, Kind = request.Kind, Key = request.Key, Label = request.Label, Detail = request.Detail,
                    Created = _now(),
                };
                _items[request.Id] = known;
                created = true;
            }
            known.Blocked++;
            known.LastBlocked = _now();
            Version++;
            SaveLocked(force: created);
        }
        // the log says it once per permission every 30 s: the live state asks for its fields every second
        bool log;
        lock (_lock)
        {
            log = created || !_logged.TryGetValue(request.Id, out var loggedAt) || _now() - loggedAt >= NotifyEveryMs;
            if (log) _logged[request.Id] = _now();
        }
        if (log) _log.LogInformation("Safe Mode blocked {Kind} {Id} ({Label})", request.Kind, request.Id, request.Label);
        if (notify && (request.Kind == Command || created)) Notify(request);
        return false;
    }

    private void Notify(SafeRequest request)
    {
        lock (_lock)
        {
            var now = _now();
            if (_notified.TryGetValue(request.Id, out var at) && now - at < NotifyEveryMs) return;
            _notified[request.Id] = now;
        }
        var cfg = _config();
        var what = request.Kind == Command ? "command" : "data";
        var title = request.Kind == Command ? "PhoneBox blocked a command" : "PhoneBox blocked access to data";
        var text = $"Safe Mode blocked the {what} \"{request.Label}\". Allow it in Settings › Permissions on the computer.";
        try { if (cfg.NotifyDesktop) DesktopNotifier?.Invoke(title, text); } catch (Exception ex) { _log.LogDebug("Safe Mode notification: {Msg}", ex.Message); }
        try { if (cfg.NotifyPhone) PhoneNotifier?.Invoke(title, text); } catch (Exception ex) { _log.LogDebug("Safe Mode notification: {Msg}", ex.Message); }
    }

    /// <summary>Every permission, the blocked ones that are not granted first.</summary>
    public IReadOnlyList<SafePermission> List()
    {
        lock (_lock)
            return _items.Values
                .Select(Copy)
                .OrderBy(p => p.Granted || p.Denied || p.Blocked == 0 ? 1 : 0)
                .ThenByDescending(p => p.Granted || p.Denied || p.Blocked == 0 ? 0 : p.LastBlocked)
                .ThenBy(p => p.Label, StringComparer.CurrentCultureIgnoreCase)
                .ToList();
    }

    public SafePermission? Get(string id) { lock (_lock) return _items.TryGetValue(id, out var p) ? Copy(p) : null; }

    private static SafePermission Copy(SafePermission p) => new()
    {
        Id = p.Id, Kind = p.Kind, Key = p.Key, Label = p.Label, Detail = p.Detail, Granted = p.Granted, Denied = p.Denied,
        Created = p.Created, Changed = p.Changed, Blocked = p.Blocked, LastBlocked = p.LastBlocked,
    };

    /// <summary>
    /// Grants or revokes a permission from the settings page. A permission not seen yet (one the page lists from the
    /// catalog or the shortcuts) is added with what <paramref name="request"/> says; the blocked count starts again.
    /// </summary>
    /// <returns>False for an unknown id with no request to describe it.</returns>
    public bool Set(string id, bool granted, SafeRequest? request = null) => Decide(id, granted ? Allowed : Ask, request);

    public const string Allowed = "allow";
    public const string Deny = "deny";
    public const string Ask = "ask";

    /// <summary>
    /// The settings page's decision on a permission: <see cref="Allowed"/>, <see cref="Deny"/> (blocked quietly from now on)
    /// or <see cref="Ask"/> (blocked, and every new request is shown and notified again).
    /// </summary>
    /// <returns>False for an unknown id with no request to describe it, or an unknown decision.</returns>
    public bool Decide(string id, string decision, SafeRequest? request = null)
    {
        if (decision is not (Allowed or Deny or Ask)) return false;
        lock (_lock)
        {
            if (!_items.TryGetValue(id, out var p))
            {
                if (request is null || request.Id != id) return false;
                p = new SafePermission { Id = id, Kind = request.Kind, Key = request.Key, Label = request.Label, Detail = request.Detail, Created = _now() };
                _items[id] = p;
            }
            p.Granted = decision == Allowed;
            p.Denied = decision == Deny;
            p.Changed = _now();
            p.Blocked = 0;
            Version++;
            SaveLocked(force: true);
        }
        _log.LogInformation("Safe Mode: {Id} {State} in the settings", id, decision switch { Allowed => "allowed", Deny => "denied", _ => "set to ask" });
        return true;
    }

    /// <summary>Denies every permission whose requests are waiting for a decision (the settings page's "Deny all").</summary>
    /// <returns>How many were denied.</returns>
    public int DenyPending()
    {
        int n;
        lock (_lock)
        {
            var waiting = _items.Values.Where(p => !p.Granted && !p.Denied && p.Blocked > 0).ToList();
            foreach (var p in waiting) { p.Denied = true; p.Blocked = 0; p.Changed = _now(); }
            n = waiting.Count;
            if (n > 0) { Version++; SaveLocked(force: true); }
        }
        if (n > 0) _log.LogInformation("Safe Mode: {Count} waiting permissions denied in the settings", n);
        return n;
    }

    /// <summary>Forgets a permission (it comes back, switched off, when something asks for it again).</summary>
    public bool Remove(string id)
    {
        lock (_lock)
        {
            if (!_items.Remove(id)) return false;
            Version++;
            SaveLocked(force: true);
            return true;
        }
    }

    /// <summary>Blocked requests whose permission is still off: the settings page's badge.</summary>
    public int Pending() { lock (_lock) return _items.Values.Count(p => !p.Granted && !p.Denied && p.Blocked > 0); }
}

/// <summary>Which permission a request or a shortcut needs. Pure functions, so the tests can check every route.</summary>
public static class SafeModeRules
{
    /// <summary>The kinds of data the phone can read, for the settings page's list and the state's fields.</summary>
    public static readonly IReadOnlyList<SafeRequest> DataCatalog =
    [
        D("system", "System stats: CPU, GPU, memory, disks, network traffic"),
        D("network", "Network: ping and the connection's quality"),
        D("batteries", "Batteries of the computer and its devices"),
        D("media", "Now playing: title, artist, artwork, lyrics, spectrum, Spotify and Plex"),
        D("audio", "Volume, audio devices and the audio mixer"),
        D("audio-capture", "Listen to the computer's audio on the phone"),
        D("privacy", "Whether the camera or the microphone is in use"),
        D("processes", "Running processes"),
        D("apps", "Installed applications"),
        D("clipboard", "Clipboard and clipboard history"),
        D("calendar", "Calendar events"),
        D("ai-sessions", "AI coding sessions: projects, models, tokens, GitHub reviews and CI"),
        D("ai-quotas", "AI usage quotas and the local model router"),
        D("ai-conversation", "AI coding conversations: prompts and replies"),
        D("ai-approvals", "AI agents' permission prompts (the commands they want to run)"),
        D("slack", "Slack mentions and messages"),
        D("discord", "Discord: voice channel, chat, screen share, soundboard"),
        D("games", "Steam and installed games"),
        D("docker", "Docker and Podman containers"),
        D("obs", "OBS Studio: scenes, streaming and recording"),
        D("photos", "Photos from the photo frame's folder or album"),
        D("camera", "Camera and screen pictures"),
        D("console", "Game console and app console state"),
        D("feeds", "News feeds"),
        D("stocks", "Stock quotes"),
        D("printers", "3D printers (Klipper, Bambu, OctoPrint)"),
        D("websites", "Website status checks"),
        D("github", "GitHub stars"),
        D("trello", "Trello cards"),
        D("home-assistant", "Home Assistant states"),
        D("mqtt", "MQTT connection state"),
        D("task-output", "Output of Control Deck tasks"),
    ];

    private static SafeRequest D(string name, string label) => new(SafeModeGate.Data, "data:" + name, "sm.data." + name, label);
    private static SafeRequest C(string id, string key, string label, string? detail = null) =>
        new(SafeModeGate.Command, "command:" + id, "sm.cmd." + key, label, detail);

    public static SafeRequest DataOf(string name) =>
        DataCatalog.FirstOrDefault(d => d.Id == "data:" + name) ?? new(SafeModeGate.Data, "data:" + name, null, name);

    /// <summary>The permission one shortcut needs: one per shortcut, described by what it does.</summary>
    public static SafeRequest ForShortcut(Shortcut sc)
    {
        var name = string.IsNullOrWhiteSpace(sc.Label) ? sc.Id : sc.Label.Trim();
        var detail = DescribeShortcut(sc);
        return new(SafeModeGate.Command, "command:shortcut:" + sc.Id, null, name, detail);
    }

    internal static string DescribeShortcut(Shortcut sc)
    {
        static string Line(string? cmd, string? args) => string.Join(' ', new[] { cmd, args }.Where(s => !string.IsNullOrWhiteSpace(s)));
        var main = sc.Cmd switch
        {
            "builtin:keys" => "Presses the keys " + (sc.Args ?? ""),
            "builtin:text" => "Types the text: " + (sc.Args ?? ""),
            "builtin:macro" => "Macro: " + string.Join(" › ", sc.Steps ?? []),
            "builtin:cycle" => "Runs the next of: " + string.Join(", ", sc.Cycle ?? []),
            var c when c.StartsWith("builtin:", StringComparison.Ordinal) => "Built-in action " + c["builtin:".Length..] + (string.IsNullOrWhiteSpace(sc.Args) ? "" : " " + sc.Args),
            _ => "Runs " + Line(sc.Cmd, sc.Args) + (string.IsNullOrWhiteSpace(sc.Cwd) ? "" : " (in " + sc.Cwd + ")"),
        };
        if (sc.Toggle && !string.IsNullOrWhiteSpace(sc.OffCmd)) main += "; off: " + Line(sc.OffCmd, sc.OffArgs);
        return main.Length > 600 ? main[..600] + "…" : main;
    }

    /// <summary>
    /// The permission a request from the phone needs, or null for the ones that are never gated: the panel's own layout
    /// and pictures, pairing, the phone's own app update, the webhooks (other machines pushing values in) and the live
    /// state and stream, which leave out what is not allowed field by field instead.
    /// </summary>
    public static SafeRequest? Classify(string method, string path, Func<string, string?> query, AgentConfig cfg)
    {
        var p = path.TrimEnd('/');
        var read = method is "GET" or "HEAD";
        var seg = p.Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (seg.Length < 2 || seg[0] != "api") return null;
        string At(int i) => i < seg.Length ? Uri.UnescapeDataString(seg[i]) : "";
        bool Under(string prefix) => p == prefix || p.StartsWith(prefix + "/", StringComparison.Ordinal);

        // ---- never gated
        if (p is "/api/state" or "/api/stream" or "/api/config" or "/api/wallpaper" or "/api/app/apk" or "/api/wake/macs"
                or "/api/phone/battery" or "/api/bridge/stream" or "/api/bridge/notification" or "/api/latency" or "/api/info"
            || Under("/api/pair") || Under("/api/shortcuts/icon") || Under("/api/sound") || Under("/api/controls/radio-logo")
            || Lan.IsWebhook(new PathString(p)))
            return null;

        // ---- commands
        if (Under("/api/run"))
        {
            var id = At(2);
            return cfg.Shortcuts.FirstOrDefault(s => s.Id == id) is { } sc ? ForShortcut(sc)
                : new(SafeModeGate.Command, "command:shortcut:" + id, null, id);
        }
        if (seg.Length >= 4 && seg[1] == "widget" && read && seg.Length == 4)
        {
            // a Command widget's output: running its command is the request
            var (page, widget) = (At(2), At(3));
            var w = cfg.Pages.FirstOrDefault(x => x.Id == page)?.Widgets?.FirstOrDefault(x => x.Id == widget);
            if (w is null || w.Type != "command") return null; // nothing runs (CommandRunner answers 404)
            var command = CommandRunner.ResolveCommand(w);
            return new(SafeModeGate.Command, $"command:widget-command:{page}/{widget}", "sm.cmd.widgetCommand", "Command widget", command);
        }
        if (Under("/api/widget")) return C("widget-edit", "widgetEdit", "Edit notes, checklists and favourites from the phone");
        if (Under("/api/trackpad")) return C("trackpad", "trackpad", "Trackpad: move the mouse, click, scroll and press keys");
        if (p == "/api/dictate") return C("dictate", "dictate", "Dictation: type text and press keys");
        if (Under("/api/controls/command"))
        {
            var kind = At(3);
            var id = query("id");
            var scoped = kind is "action" or "profile" or "session" or "device" && !string.IsNullOrWhiteSpace(id);
            return new(SafeModeGate.Command, "command:controls:" + kind + (scoped ? ":" + id : ""), "sm.cmd.controls",
                "Control Deck: " + kind, scoped ? id : null);
        }
        if (Under("/api/console") && !read) return new(SafeModeGate.Command, $"command:console:{At(2)}/{At(3)}", "sm.cmd.console", "Console button", $"{At(2)} › {At(3)}");
        if (p == "/api/procs/kill") return C("procs.kill", "procsKill", "End processes");
        if (p == "/api/apps/open")
        {
            var id = query("id") ?? "";
            return new(SafeModeGate.Command, "command:apps.open:" + id, "sm.cmd.appsOpen", "Open an application", id);
        }
        if ((Under("/api/media") || p == "/api/volume") && !read)
            return C(p == "/api/volume" || p == "/api/media/volume" ? "volume" : "media", p == "/api/volume" || p == "/api/media/volume" ? "volume" : "media",
                p == "/api/volume" || p == "/api/media/volume" ? "Change the volume" : "Control media playback");
        if (Under("/api/controls/spotify/action")) return C("spotify", "spotify", "Control Spotify");
        if (Under("/api/controls/plex/action")) return C("plex", "plex", "Control Plex");
        if ((Under("/api/obs") || Under("/api/controls/obs")) && !read) return C("obs", "obs", "Control OBS Studio");
        if (Under("/api/docker") && !read)
            return new(SafeModeGate.Command, $"command:docker:{At(3)}:{At(2)}", "sm.cmd.docker", "Docker: " + At(3), At(2));
        if (Under("/api/ha/toggle")) return new(SafeModeGate.Command, "command:ha:" + At(3), "sm.cmd.ha", "Home Assistant: switch", At(3));
        if (Under("/api/mqtt/action")) return new(SafeModeGate.Command, "command:mqtt:" + At(3), "sm.cmd.mqtt", "MQTT action", At(3));
        if (p == "/api/steam/launch") return C("steam.launch", "steamLaunch", "Start a game");
        if ((Under("/api/clipboard") || Under("/api/bridge/clipboard")) && !read) return C("clipboard", "clipboard", "Copy to or clear the clipboard");
        if (Under("/api/approvals") && !read) return C("ai-approvals", "aiApprovals", "Answer AI agents' permission prompts");
        if (Under("/api/discord") && !read) return C("discord", "discord", "Control Discord");
        if (p is "/api/feeds/open" or "/api/trello/open") return C("open-link", "openLink", "Open links on the computer");
        if (Under("/api/rules/pause")) return C("rules.pause", "rulesPause", "Pause the rules");
        if (Under("/api/slack/refresh")) return DataOf("slack");

        // ---- data
        if (Under("/api/procs")) return DataOf("processes");
        if (Under("/api/apps")) return DataOf("apps");
        if (Under("/api/clipboard") || Under("/api/bridge/clipboard")) return DataOf("clipboard");
        if (Under("/api/calendar")) return DataOf("calendar");
        if (p == "/api/work/conversation") return DataOf("ai-conversation");
        if (Under("/api/work")) return DataOf("ai-sessions");
        if (p is "/api/quotas" or "/api/llamaswap") return DataOf("ai-quotas");
        if (Under("/api/approvals")) return DataOf("ai-approvals");
        if (Under("/api/media") || Under("/api/art") || p is "/api/lyrics" or "/api/spectrum"
            || Under("/api/controls/spotify") || Under("/api/controls/plex")) return DataOf("media");
        if (p == "/api/controls/listen") return DataOf("audio-capture");
        if (p is "/api/controls/state" or "/api/controls/levels") return DataOf("audio");
        if (Under("/api/controls/task-output")) return DataOf("task-output");
        if (Under("/api/batteries")) return DataOf("batteries");
        if (Under("/api/slack")) return DataOf("slack");
        if (Under("/api/discord")) return DataOf("discord");
        if (Under("/api/steam")) return DataOf("games");
        if (Under("/api/docker")) return DataOf("docker");
        if (Under("/api/obs") || Under("/api/controls/obs")) return DataOf("obs");
        if (Under("/api/photos")) return DataOf("photos");
        if (p == "/api/camera") return DataOf("camera");
        if (Under("/api/console")) return DataOf("console");
        if (Under("/api/feeds")) return DataOf("feeds");
        if (p is "/api/stocks" or "/api/stocks/minutes" or "/api/guba") return DataOf("stocks");
        if (p is "/api/klipper" or "/api/bambu" or "/api/octoprint") return DataOf("printers");
        if (p == "/api/websites") return DataOf("websites");
        if (p == "/api/github-stars") return DataOf("github");
        if (p == "/api/trello") return DataOf("trello");
        if (Under("/api/ha")) return DataOf("home-assistant");
        if (Under("/api/mqtt")) return DataOf("mqtt");

        // ---- anything else the phone may reach: gated all the same, by its route
        var route = "/" + string.Join('/', seg.Take(3));
        return read
            ? new(SafeModeGate.Data, "data:route:" + route, null, "Read " + route)
            : new(SafeModeGate.Command, "command:route:" + method + " " + route, null, method + " " + route);
    }
}
