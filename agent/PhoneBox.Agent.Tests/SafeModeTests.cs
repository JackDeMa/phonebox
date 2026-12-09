using Microsoft.Extensions.Logging.Abstractions;
using PhoneBox.Agent;
using Xunit;

/// <summary>
/// Safe Mode sets a static gate (SafeModeGate.Current) that every shortcut run reads: these tests run alone, never next
/// to another test that runs shortcuts or asks for approvals.
/// </summary>
[CollectionDefinition("Safe Mode", DisableParallelization = true)]
public sealed class SafeModeCollection;

[Collection("Safe Mode")]
public sealed class SafeModeTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("phonebox-safemode-").FullName;
    private readonly SafeModeConfig _config = new();
    private long _now = 1_000_000;
    private readonly List<string> _keys = [];
    private readonly List<(string Title, string Text)> _desktop = [];

    private string PermissionsPath => Path.Combine(_dir, "permissions.json");

    private SafeModeGate NewGate() => new(PermissionsPath, () => _config, NullLogger.Instance, () => _now);

    public SafeModeTests()
    {
        Shortcuts.TestKeys = k => _keys.Add(k);
        SafeModeGate.DesktopNotifier = (title, text) => _desktop.Add((title, text));
    }

    public void Dispose()
    {
        Shortcuts.TestKeys = null;
        SafeModeGate.Current = null;
        SafeModeGate.DesktopNotifier = null;
        Directory.Delete(_dir, recursive: true);
    }

    private static AgentConfig Config(params Shortcut[] shortcuts)
    {
        var cfg = new AgentConfig();
        cfg.Shortcuts.AddRange(shortcuts);
        return cfg;
    }

    private static SafeRequest? Classify(string method, string path, AgentConfig? cfg = null, Dictionary<string, string>? query = null) =>
        SafeModeRules.Classify(method, path, q => query?.GetValueOrDefault(q), cfg ?? new AgentConfig());

    // ------------------------------------------------------------------ defaults

    [Fact]
    public void SafeModeIsOnByDefaultAndKeepsAutomaticUpdatesOff()
    {
        var cfg = new AgentConfig();
        Assert.True(cfg.SafeMode.Enabled);
        Assert.True(cfg.Updates.Auto); // the stored wish stays as it was…
        Assert.False(UpdateConfig.AutoInstall(cfg)); // …but nothing installs by itself
        cfg.SafeMode.Enabled = false;
        Assert.True(UpdateConfig.AutoInstall(cfg));
    }

    [Fact]
    public void AnOlderConfigWithoutSafeModeLoadsWithSafeModeOn()
    {
        var path = Path.Combine(_dir, "config.json");
        File.WriteAllText(path, """{ "updates": { "auto": true } }""");
        var cfg = new ConfigStore(path).Get();
        Assert.True(cfg.SafeMode.Enabled);
        Assert.False(UpdateConfig.AutoInstall(cfg));
    }

    [Theory]
    [InlineData("ersinkoc/phonebox", "ersinkoc/phonebox")]
    [InlineData("JackDeMa/phonebox", "JackDeMa/phonebox")]
    [InlineData(" https://github.com/JackDeMa/phonebox.git ", "JackDeMa/phonebox")]
    [InlineData("https://github.com/JackDeMa/phonebox/", "JackDeMa/phonebox")]
    [InlineData("", "ersinkoc/phonebox")]
    [InlineData("not a repo", "ersinkoc/phonebox")]
    [InlineData("a/b/c", "ersinkoc/phonebox")]
    [InlineData("owner/..", "ersinkoc/phonebox")]
    [InlineData("evil.com/x?y", "ersinkoc/phonebox")]
    public void TheUpdateRepositoryIsAnOwnerAndANameOrTheOriginal(string given, string expected) =>
        Assert.Equal(expected, UpdateConfig.NormalizeRepo(given));

    // ------------------------------------------------------------------ the gate

    [Fact]
    public void ANewRequestIsBlockedAndListedSwitchedOff()
    {
        var gate = NewGate();
        var req = SafeModeRules.DataOf("processes");
        Assert.False(gate.Allow(req));
        var p = Assert.Single(gate.List());
        Assert.Equal("data:processes", p.Id);
        Assert.False(p.Granted);
        Assert.Equal(1, p.Blocked);
        Assert.Equal(1, gate.Pending());
        Assert.True(File.Exists(PermissionsPath));
    }

    [Fact]
    public void AGrantedPermissionLetsTheRequestThroughAndSurvivesARestart()
    {
        var gate = NewGate();
        var req = SafeModeRules.DataOf("calendar");
        Assert.False(gate.Allow(req));
        Assert.True(gate.Set(req.Id, true));
        Assert.True(gate.Allow(req));
        Assert.Equal(0, gate.Pending());

        var again = NewGate();
        Assert.True(again.Allow(req));
        Assert.True(again.Set(req.Id, false)); // revoked
        Assert.False(again.Allow(req));
    }

    [Fact]
    public void WithSafeModeOffEverythingGoesThroughAndNothingIsRecorded()
    {
        _config.Enabled = false;
        var gate = NewGate();
        Assert.True(gate.Allow(SafeModeRules.DataOf("clipboard")));
        Assert.Empty(gate.List());
    }

    [Fact]
    public void AnUnknownIdCannotBeGrantedWithoutADescription()
    {
        var gate = NewGate();
        Assert.False(gate.Set("command:route:POST /api/x", true));
        var req = SafeModeRules.DataOf("slack");
        Assert.True(gate.Set(req.Id, true, req)); // one the agent describes itself (the catalog, a shortcut)
        Assert.True(gate.Allow(req));
    }

    [Fact]
    public void ACommandWhoseContentChangedNeedsANewPermission()
    {
        var gate = NewGate();
        var sc = new Shortcut { Id = "s1", Label = "Notes", Cmd = "notepad.exe" };
        Assert.False(gate.Allow(SafeModeRules.ForShortcut(sc)));
        Assert.True(gate.Set("command:shortcut:s1", true));
        Assert.True(gate.Allow(SafeModeRules.ForShortcut(sc)));
        // a rename alone keeps the grant
        sc.Label = "My notes";
        Assert.True(gate.Allow(SafeModeRules.ForShortcut(sc)));
        // what it runs changed: the grant is gone
        sc.Cmd = "powershell.exe";
        sc.Args = "-c Remove-Item C:\\ -Recurse";
        Assert.False(gate.Allow(SafeModeRules.ForShortcut(sc)));
        Assert.False(gate.Get("command:shortcut:s1")!.Granted);
    }

    [Fact]
    public void ABlockedCommandNotifiesAtMostEveryThirtySeconds()
    {
        var gate = NewGate();
        var phone = new List<string>();
        gate.PhoneNotifier = (_, text) => phone.Add(text);
        var req = SafeModeRules.ForShortcut(new Shortcut { Id = "k", Label = "Copy", Cmd = "builtin:keys", Args = "ctrl+c" });
        Assert.False(gate.Allow(req));
        Assert.False(gate.Allow(req));
        Assert.Single(_desktop);
        Assert.Single(phone);
        Assert.Contains("Copy", phone[0]);
        _now += SafeModeGate.NotifyEveryMs;
        Assert.False(gate.Allow(req));
        Assert.Equal(2, _desktop.Count);
        Assert.Equal(3, gate.Get(req.Id)!.Blocked);
    }

    [Fact]
    public void DataNotifiesOnlyTheFirstTimeAndNotificationsCanBeTurnedOff()
    {
        var gate = NewGate();
        Assert.False(gate.Allow(SafeModeRules.DataOf("media")));
        _now += SafeModeGate.NotifyEveryMs * 10;
        Assert.False(gate.Allow(SafeModeRules.DataOf("media")));
        Assert.Single(_desktop);

        _config.NotifyDesktop = false;
        Assert.False(gate.Allow(SafeModeRules.ForShortcut(new Shortcut { Id = "x", Label = "X", Cmd = "calc.exe" })));
        Assert.Single(_desktop);
    }

    [Fact]
    public void ADamagedPermissionsFileGrantsNothing()
    {
        File.WriteAllText(PermissionsPath, "{ not json");
        var gate = NewGate();
        Assert.Empty(gate.List());
        Assert.False(gate.Allow(SafeModeRules.DataOf("system")));
    }

    [Fact]
    public void BlockedRequestsComeFirstInTheList()
    {
        var gate = NewGate();
        var a = SafeModeRules.DataOf("apps");
        var b = SafeModeRules.DataOf("batteries");
        Assert.True(gate.Set(a.Id, true, a));
        Assert.False(gate.Allow(b));
        Assert.Equal(["data:batteries", "data:apps"], gate.List().Select(p => p.Id));
    }

    [Fact]
    public void ADeniedPermissionIsBlockedQuietly()
    {
        var gate = NewGate();
        var phone = new List<string>();
        gate.PhoneNotifier = (_, text) => phone.Add(text);
        var req = SafeModeRules.ForShortcut(new Shortcut { Id = "k", Label = "Copy", Cmd = "builtin:keys", Args = "ctrl+c" });
        Assert.False(gate.Allow(req));
        Assert.Equal(1, gate.Pending());
        Assert.True(gate.Decide(req.Id, SafeModeGate.Deny));
        Assert.Equal(0, gate.Pending());
        var version = gate.Version;
        _desktop.Clear(); phone.Clear();

        for (var i = 0; i < 5; i++) { _now += SafeModeGate.NotifyEveryMs; Assert.False(gate.Allow(req)); }
        Assert.Empty(_desktop);
        Assert.Empty(phone);
        Assert.Equal(0, gate.Pending());
        Assert.Equal(0, gate.Get(req.Id)!.Blocked);
        Assert.Equal(version, gate.Version); // nothing for the settings page to redraw
        // it stays denied after a restart
        Assert.True(NewGate().Get(req.Id)!.Denied);
        Assert.False(NewGate().Allow(req));
    }

    [Fact]
    public void ADeniedPermissionCanBeAskedAboutAgainOrAllowed()
    {
        var gate = NewGate();
        var req = SafeModeRules.DataOf("clipboard");
        Assert.True(gate.Decide(req.Id, SafeModeGate.Deny, req));
        Assert.False(gate.Allow(req));
        Assert.Equal(0, gate.Pending());
        Assert.True(gate.Decide(req.Id, SafeModeGate.Ask));
        Assert.False(gate.Allow(req));
        Assert.Equal(1, gate.Pending()); // shown again
        Assert.True(gate.Decide(req.Id, SafeModeGate.Allowed));
        Assert.True(gate.Allow(req));
        Assert.False(gate.Decide(req.Id, "maybe"));
    }

    [Fact]
    public void DenyAllDeniesOnlyWhatIsWaiting()
    {
        var gate = NewGate();
        var a = SafeModeRules.DataOf("apps");
        var b = SafeModeRules.DataOf("batteries");
        var c = SafeModeRules.DataOf("calendar");
        Assert.True(gate.Set(a.Id, true, a));
        Assert.False(gate.Allow(b));
        Assert.False(gate.Allow(c));
        Assert.Equal(2, gate.DenyPending());
        Assert.True(gate.Allow(a));
        Assert.True(gate.Get(b.Id)!.Denied);
        Assert.True(gate.Get(c.Id)!.Denied);
        Assert.Equal(0, gate.Pending());
    }

    [Fact]
    public void ADeniedCommandWhoseContentChangedIsAskedAboutAgain()
    {
        var gate = NewGate();
        var sc = new Shortcut { Id = "s", Label = "Tool", Cmd = "tool.exe" };
        Assert.False(gate.Allow(SafeModeRules.ForShortcut(sc)));
        Assert.True(gate.Decide("command:shortcut:s", SafeModeGate.Deny));
        sc.Cmd = "other.exe";
        Assert.False(gate.Allow(SafeModeRules.ForShortcut(sc)));
        Assert.False(gate.Get("command:shortcut:s")!.Denied);
        Assert.Equal(1, gate.Pending());
    }

    // ------------------------------------------------------------------ shortcuts: phone, rules, macros

    [Fact]
    public void AShortcutDoesNotRunWithoutItsPermission()
    {
        var gate = NewGate();
        SafeModeGate.Current = gate;
        var cfg = Config(new Shortcut { Id = "copy", Label = "Copy", Cmd = "builtin:keys", Args = "ctrl+c" });
        var error = Shortcuts.Run(cfg, "copy", NullLogger.Instance);
        Assert.Contains("Safe Mode", error);
        Assert.Empty(_keys);

        Assert.True(gate.Set("command:shortcut:copy", true));
        Assert.Null(Shortcuts.Run(cfg, "copy", NullLogger.Instance));
        Assert.Equal(["ctrl+c"], _keys);
    }

    [Fact]
    public void EachShortcutInsideAMacroNeedsItsOwnPermission()
    {
        var gate = NewGate();
        SafeModeGate.Current = gate;
        var cfg = Config(
            new Shortcut { Id = "macro", Label = "Macro", Cmd = "builtin:macro", Steps = ["keys:a", "shortcut:inner", "keys:b"] },
            new Shortcut { Id = "inner", Label = "Inner", Cmd = "builtin:keys", Args = "x" });
        Assert.True(gate.Set("command:shortcut:macro", true, SafeModeRules.ForShortcut(cfg.Shortcuts[0])));
        var error = Shortcuts.Run(cfg, "macro", NullLogger.Instance);
        Assert.Contains("Safe Mode", error);
        Assert.Equal(["a"], _keys); // stopped at the step that was not allowed
        Assert.False(gate.Get("command:shortcut:inner")!.Granted);

        _keys.Clear();
        Assert.True(gate.Set("command:shortcut:inner", true));
        Assert.Null(Shortcuts.Run(cfg, "macro", NullLogger.Instance));
        Assert.Equal(["a", "x", "b"], _keys);
    }

    [Fact]
    public void WithoutAGateShortcutsRunAsBefore()
    {
        SafeModeGate.Current = null;
        var cfg = Config(new Shortcut { Id = "k", Label = "K", Cmd = "builtin:keys", Args = "f5" });
        Assert.Null(Shortcuts.Run(cfg, "k", NullLogger.Instance));
        Assert.Equal(["f5"], _keys);
    }

    [Fact]
    public void AShortcutIsDescribedByWhatItDoes()
    {
        Assert.Equal("Presses the keys ctrl+alt+t", SafeModeRules.DescribeShortcut(new Shortcut { Cmd = "builtin:keys", Args = "ctrl+alt+t" }));
        Assert.Equal("Types the text: hello", SafeModeRules.DescribeShortcut(new Shortcut { Cmd = "builtin:text", Args = "hello" }));
        Assert.Equal("Macro: keys:a › text:b", SafeModeRules.DescribeShortcut(new Shortcut { Cmd = "builtin:macro", Steps = ["keys:a", "text:b"] }));
        Assert.Equal("Runs code.exe C:\\work (in C:\\)", SafeModeRules.DescribeShortcut(new Shortcut { Cmd = "code.exe", Args = "C:\\work", Cwd = "C:\\" }));
    }

    // ------------------------------------------------------------------ what each phone request needs

    [Theory]
    [InlineData("GET", "/api/state")]
    [InlineData("GET", "/api/stream")]
    [InlineData("GET", "/api/config")]
    [InlineData("GET", "/api/wallpaper")]
    [InlineData("GET", "/api/shortcuts/icon")]
    [InlineData("GET", "/api/app/apk")]
    [InlineData("POST", "/api/pair/claim")]
    [InlineData("POST", "/api/push/temp")]
    [InlineData("POST", "/api/notify")]
    [InlineData("POST", "/api/phone/battery")]
    public void ThePanelsOwnRequestsAreNotGated(string method, string path) => Assert.Null(Classify(method, path));

    [Theory]
    [InlineData("GET", "/api/procs", "data:processes")]
    [InlineData("GET", "/api/procs/detail", "data:processes")]
    [InlineData("GET", "/api/clipboard", "data:clipboard")]
    [InlineData("GET", "/api/calendar", "data:calendar")]
    [InlineData("GET", "/api/work", "data:ai-sessions")]
    [InlineData("GET", "/api/work/conversation", "data:ai-conversation")]
    [InlineData("GET", "/api/approvals", "data:ai-approvals")]
    [InlineData("GET", "/api/media", "data:media")]
    [InlineData("GET", "/api/controls/listen", "data:audio-capture")]
    [InlineData("GET", "/api/camera", "data:camera")]
    [InlineData("GET", "/api/slack", "data:slack")]
    [InlineData("GET", "/api/steam/library", "data:games")]
    [InlineData("GET", "/api/quotas", "data:ai-quotas")]
    public void ReadingIsGatedByKindOfData(string method, string path, string id)
    {
        var r = Classify(method, path);
        Assert.NotNull(r);
        Assert.Equal(SafeModeGate.Data, r.Kind);
        Assert.Equal(id, r.Id);
    }

    [Theory]
    [InlineData("POST", "/api/procs/kill", "command:procs.kill")]
    [InlineData("POST", "/api/dictate", "command:dictate")]
    [InlineData("GET", "/api/trackpad", "command:trackpad")]
    [InlineData("POST", "/api/media/play", "command:media")]
    [InlineData("POST", "/api/volume", "command:volume")]
    [InlineData("POST", "/api/approvals/abc", "command:ai-approvals")]
    [InlineData("POST", "/api/steam/launch", "command:steam.launch")]
    [InlineData("POST", "/api/clipboard/3", "command:clipboard")]
    [InlineData("POST", "/api/console/xbox/a", "command:console:xbox/a")]
    [InlineData("POST", "/api/docker/abc/stop", "command:docker:stop:abc")]
    [InlineData("POST", "/api/ha/toggle/light.desk", "command:ha:light.desk")]
    [InlineData("POST", "/api/feeds/open", "command:open-link")]
    public void ActingIsGatedCommandByCommand(string method, string path, string id)
    {
        var r = Classify(method, path);
        Assert.NotNull(r);
        Assert.Equal(SafeModeGate.Command, r.Kind);
        Assert.Equal(id, r.Id);
    }

    [Fact]
    public void AShortcutRequestNamesTheShortcutAndWhatItRuns()
    {
        var cfg = Config(new Shortcut { Id = "term", Label = "Terminal", Cmd = "wt.exe" });
        var r = Classify("POST", "/api/run/term", cfg)!;
        Assert.Equal("command:shortcut:term", r.Id);
        Assert.Equal("Terminal", r.Label);
        Assert.Equal("Runs wt.exe", r.Detail);
    }

    [Fact]
    public void ControlDeckAndAppsArePerActionAndPerApp()
    {
        var deck = Classify("POST", "/api/controls/command/action", query: new() { ["id"] = "mute-teams" })!;
        Assert.Equal("command:controls:action:mute-teams", deck.Id);
        var sleep = Classify("POST", "/api/controls/command/sleep")!;
        Assert.Equal("command:controls:sleep", sleep.Id);
        var app = Classify("POST", "/api/apps/open", query: new() { ["id"] = "spotify" })!;
        Assert.Equal("command:apps.open:spotify", app.Id);
    }

    [Fact]
    public void ACommandWidgetIsGatedWithItsCommand()
    {
        var cfg = new AgentConfig();
        var page = new PageConfig { Id = "p1", Enabled = true };
        var w = new WidgetConfig { Id = "w1", Type = "command" };
        w.Set("command", "Get-Process");
        w.Set("commandUnix", "ps aux");
        page.Widgets = [w];
        cfg.Pages.Add(page);
        var r = Classify("GET", "/api/widget/p1/w1", cfg)!;
        Assert.Equal(SafeModeGate.Command, r.Kind);
        Assert.Equal("command:widget-command:p1/w1", r.Id);
        Assert.Equal(OperatingSystem.IsWindows() ? "Get-Process" : "ps aux", r.Detail);
    }

    [Fact]
    public void AnyOtherPhoneRouteIsStillGated()
    {
        var read = Classify("GET", "/api/something/new/x")!;
        Assert.Equal(SafeModeGate.Data, read.Kind);
        var act = Classify("POST", "/api/something/new")!;
        Assert.Equal(SafeModeGate.Command, act.Kind);
    }
}
