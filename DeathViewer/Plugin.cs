using Dalamud.Game.Command;
using Dalamud.Game.Gui.Dtr;
using Dalamud.Game.Text.SeStringHandling;
using Dalamud.Game.Text.SeStringHandling.Payloads;
using Dalamud.Interface.Windowing;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using DeathViewer.Capture;
using DeathViewer.Game;
using DeathViewer.UI;

namespace DeathViewer;

public sealed class Plugin : IDalamudPlugin {
    internal static Plugin? Instance { get; private set; }

    public Configuration Config { get; }

    internal CombatEventCapture CombatCapture { get; }
    internal PositionTimeline Timeline { get; } = new();
    internal CaptureEngine Engine { get; }
    internal DeathNotifier Notifier { get; }
    internal ArrRecorder ArrRecorder { get; }
    internal ReplayPlayer ReplayPlayer { get; }
    internal Game.FakeServer FakeServer { get; } = new();
    internal Capture.MirrorWindow? Mirror;
    private bool wasInPlayback;

    internal ConfigWindow ConfigWindow { get; }
    internal ReplayWindow ReplayWindow { get; }
    internal RecordingsWindow RecordingsWindow { get; }
    internal PartyPanel PartyPanel { get; }
    internal UI.DatViewerWindow DatViewerWindow { get; }

    private IDtrBarEntry? dtrEntry;
    private bool lastDtrRecordingState;
    private uint lastTerritory;

    private readonly WindowSystem windowSystem = new("DeathViewer");

    public Plugin(IDalamudPluginInterface pluginInterface) {
        Service.Initialize(pluginInterface);
        Instance = this;

        Config = pluginInterface.GetPluginConfig() as Configuration ?? new Configuration();
        DvLog.ApplyLevel();

        Notifier = new DeathNotifier(this);
        Notifier.Initialize();

        CombatCapture = new CombatEventCapture(this);
        CombatCapture.DeathDetected += Notifier.OnDeath;

        Engine = new CaptureEngine(this);
        ArrRecorder = new ArrRecorder(this);
        ReplayPlayer = new ReplayPlayer(this);
        if (Config.RecordPacketReplay) {
            try {
                ArrRecorder.Initialize();
            } catch (Exception e) {
                DvLog.Error(e, "packet replay recorder init failed - video recording is unaffected");
            }

            try {
                if (!Config.SkipPacketReplayIfArrLoaded || !ArrRecorder.ArrLoaded)
                    ReplayPlayer.Initialize();
            } catch (Exception e) {
                DvLog.Error(e, "packet replay player init failed - video recording is unaffected");
            }
        }

        ConfigWindow = new ConfigWindow(this);
        ReplayWindow = new ReplayWindow(this);
        RecordingsWindow = new RecordingsWindow(this);
        PartyPanel = new PartyPanel(this);
        DatViewerWindow = new UI.DatViewerWindow(this);
        windowSystem.AddWindow(ConfigWindow);
        windowSystem.AddWindow(ReplayWindow);
        windowSystem.AddWindow(RecordingsWindow);
        windowSystem.AddWindow(PartyPanel);
        windowSystem.AddWindow(DatViewerWindow);

        Service.CommandManager.AddHandler("/deathviewer", new CommandInfo(OnCommand) {
            HelpMessage = "Open DeathViewer settings. Subcommands: replay (last death), recordings, record on|off",
        });
        Service.CommandManager.AddHandler("/dv", new CommandInfo(OnCommand) {
            HelpMessage = "Alias for /deathviewer",
        });

        Service.PluginInterface.UiBuilder.Draw += windowSystem.Draw;
        Service.PluginInterface.UiBuilder.Draw += PublishMirrorFrame;
        Service.PluginInterface.UiBuilder.OpenConfigUi += ConfigWindow.Toggle;
        Service.PluginInterface.UiBuilder.OpenMainUi += ConfigWindow.Toggle;

        // Self-test hook: when the game is launched with -dvdatview=<path>, open the .dat viewer automatically.
        try {
            var dvArg = Environment.GetCommandLineArgs()
                .FirstOrDefault(a => a.StartsWith("-dvdatview=", StringComparison.OrdinalIgnoreCase));
            if (dvArg != null) {
                var p = dvArg.Substring("-dvdatview=".Length).Trim('"');
                if (File.Exists(p))
                    DatViewerWindow.Open(p);
                else
                    DvLog.Warn($"-dvdatview target not found: {p}");
            }
            // Marker-file self-test hook: if C:\dvtest\autoview.txt exists, open the .dat path inside it.
            try {
                const string marker = @"C:\dvtest\autoview.txt";
                if (File.Exists(marker)) {
                    var mp = File.ReadAllText(marker).Trim().Trim('"');
                    if (File.Exists(mp)) {
                        DvLog.Info($"autoview marker found, opening {mp}");
                        DatViewerWindow.Open(mp);
                    } else DvLog.Warn($"autoview target not found: {mp}");
                }
            } catch (Exception e2) { DvLog.Error(e2, "autoview marker failed"); }
        } catch (Exception e) {
            DvLog.Error(e, "failed to parse -dvdatview launch arg");
        }

        SetupDtrEntry();

        Service.ClientState.Login += OnLogin;
        Service.Framework.Update += OnFrameworkUpdate;
    }

    private void SetupDtrEntry() {
        try {
            dtrEntry = Service.DtrBar.Get("DeathViewer", DtrText());
            dtrEntry.OnClick += _ => ToggleRecording();
            dtrEntry.Tooltip = new SeString(new TextPayload("DeathViewer: click to start/stop the recording buffer"));
            dtrEntry.Shown = Config.ShowDtrToggle;
        } catch (Exception e) {
            DvLog.Error(e, "failed to create DTR bar entry");
        }
    }

    private SeString DtrText() {
        var recording = Engine.IsRunning;
        return new SeString(
            new UIForegroundPayload((ushort)(recording ? 17 : 1)),
            new TextPayload(recording ? "● REC" : "○ DV"));
    }

    private void UpdateDtrEntry() {
        if (dtrEntry == null)
            return;
        var recording = Engine.IsRunning;
        if (recording == lastDtrRecordingState && dtrEntry.Text != null)
            return;
        lastDtrRecordingState = recording;
        dtrEntry.Text = DtrText();
        dtrEntry.Shown = Config.ShowDtrToggle;
    }

    internal void ToggleRecording() {
        if (Engine.IsRunning) {
            Config.RecordingEnabled = false;
            Config.Save();
            Engine.Stop();
            DvLog.Info("recording stopped");
            // also end + flush the in-progress .dat so it is saved now, not at duty end
            if (Config.RecordPacketReplay && !ArrRecorder.ArrLoaded)
                ArrRecorder.FlushRecording(restart: false);
        } else {
            Config.RecordingEnabled = true;
            Config.Save();
            _ = StartRecordingAsync();
            // starting recording also starts the .dat recorder if we're in a duty
            if (Config.RecordPacketReplay && !ArrRecorder.ArrLoaded) {
                try {
                    ArrRecorder.OnReplaySettingEnabled();
                } catch (Exception e) {
                    DvLog.Error(e, "OnReplaySettingEnabled failed");
                }
            }
        }

        UpdateDtrEntry();
    }

    private async Task StartRecordingAsync() {
        var ok = await Engine.StartAsync();
        DvLog.Info(ok ? "recording started" : $"recording FAILED to start: {Engine.LastError}");
        UpdateDtrEntry();
    }

    private void OnLogin() {
        if (Config.RecordingEnabled)
            _ = StartRecordingAsync();
    }

    private void PublishMirrorFrame() => Mirror?.PublishGameFrame();

    private DateTime lastJanitorRun = DateTime.MinValue;
    private DateTime lastPositionSample = DateTime.MinValue;
    private DateTime lastReplaySettingWarn = DateTime.MinValue;
    private DateTime lastReplayKick = DateTime.MinValue;
    private bool replayKickDone;

    private void OnFrameworkUpdate(IFramework framework) {
        // If we are already inside a duty when the plugin loads / the setting is already ON,
        // no zone-in packet will fire - kick the .dat recorder directly, and keep checking
        // every few seconds (module status bit may only be set after login settles).
        if (Service.ClientState.IsLoggedIn && Config.RecordPacketReplay && Config.RecordingEnabled &&
            (DateTime.UtcNow - lastReplayKick).TotalSeconds >= 5) {
            lastReplayKick = DateTime.UtcNow;
            replayKickDone = true;
            try {
                ArrRecorder.OnReplaySettingEnabled();
            } catch (Exception e) {
                DvLog.Error(e, "OnReplaySettingEnabled failed");
            }
        }

        // Sample player positions ~5x/s for the top-down replay (independent of the 2s janitor cadence).
        if ((DateTime.UtcNow - lastPositionSample).TotalMilliseconds >= 200) {
            lastPositionSample = DateTime.UtcNow;
            Timeline.Sample();
        }

        if ((DateTime.UtcNow - lastJanitorRun).TotalSeconds < 2)
            return;
        lastJanitorRun = DateTime.UtcNow;
        DvLog.Debug($"framework tick: recording={Engine.IsRunning}, ffmpeg={Engine.FfmpegPath ?? "none"}, playback={ReplayPlayer.InPlayback}");

        // Keep re-asserting the in-game Contents Replay setting while .dat recording is
        // enabled - the write at plugin load can be too early and not stick.
        if (Config.RecordPacketReplay && !ArrRecorder.ReplaySettingOn()) {
            if (ArrRecorder.EnsureReplaySettingOn()) {
                DvLog.Info("in-game Contents Replay recording setting is now ON - .dat recording active");
                try {
                    ArrRecorder.OnReplaySettingEnabled();
                } catch (Exception e) {
                    DvLog.Error(e, "OnReplaySettingEnabled failed");
                }
            } else if ((DateTime.UtcNow - lastReplaySettingWarn).TotalSeconds >= 30) {
                lastReplaySettingWarn = DateTime.UtcNow;
                DvLog.Warn("Contents Replay setting still reads OFF - .dat recording inactive (use the button in /deathviewer)");
            }
        }

        Engine.Janitor();
        ArrRecorder.ScanForNewReplays();
        CombatCapture.Cleanup(TimeSpan.FromSeconds(Math.Max(30, Config.BufferSeconds) + 10));
        UpdateDtrEntry();

        // New zone/instance: start a fresh encounter death list.
        var territory = Service.ClientState.TerritoryType;
        if (territory != lastTerritory) {
            if (lastTerritory != 0)
                Notifier.ClearEncounter();
            lastTerritory = territory;
        }

        // Auto-open the party camera panel when a .dat playback starts.
        var inPlayback = ReplayPlayer.InPlayback;
        if (inPlayback && !wasInPlayback) {
            PartyPanel.IsOpen = true;
            Service.ChatGui.Print("[DeathViewer] Replay playback started - party camera panel opened (/dv party).");
        }

        if (wasInPlayback && !inPlayback)
            ReplayPlayer.RestoreSlotFile();
        wasInPlayback = inPlayback;
    }

    private void OnCommand(string command, string arguments) {
        switch (arguments.Trim().ToLowerInvariant()) {
            case "replay":
                lock (Notifier.Deaths) {
                    if (Notifier.Deaths.Count > 0)
                        ReplayWindow.ShowDeath(Notifier.Deaths[0]);
                }

                break;
            case "recordings":
                RecordingsWindow.Toggle();
                break;
            case "datview":
            case var dv when dv.StartsWith("datview ", StringComparison.OrdinalIgnoreCase): {
                var arg = arguments.Trim().Substring("datview".Length).Trim();
                var path = arg.Length > 0 && File.Exists(arg)
                    ? arg
                    : (Directory.Exists(Config.OutputDirectory)
                        ? Directory.GetFiles(Config.OutputDirectory, "*.dat").OrderByDescending(File.GetLastWriteTime).FirstOrDefault()
                        : null);
                if (path != null)
                    DatViewerWindow.Open(path);
                else
                    Service.ChatGui.PrintError("[DeathViewer] No .dat file found. Usage: /dv datview <path-to.dat>");
                break;
            }
            case "party":
                PartyPanel.Toggle();
                break;
            case "record on":
                Config.RecordingEnabled = true;
                Config.Save();
                _ = StartRecordingAsync();
                if (Config.RecordPacketReplay && !ArrRecorder.ArrLoaded) {
                    try {
                        ArrRecorder.OnReplaySettingEnabled();
                    } catch (Exception e) {
                        DvLog.Error(e, "OnReplaySettingEnabled failed");
                    }
                }
                break;
            case "record off":
                Config.RecordingEnabled = false;
                Config.Save();
                Engine.Stop();
                if (Config.RecordPacketReplay && !ArrRecorder.ArrLoaded)
                    ArrRecorder.FlushRecording(restart: false);
                break;
            case "dat flush":
                ArrRecorder.FlushRecording(restart: false);
                break;
            default:
                ConfigWindow.Toggle();
                break;
        }
    }

    public void Dispose() {
        Service.Framework.Update -= OnFrameworkUpdate;
        Service.ClientState.Login -= OnLogin;
        Service.PluginInterface.UiBuilder.Draw -= windowSystem.Draw;
        Service.PluginInterface.UiBuilder.Draw -= PublishMirrorFrame;
        Mirror?.Dispose();
        Mirror = null;
        Service.PluginInterface.UiBuilder.OpenConfigUi -= ConfigWindow.Toggle;
        Service.PluginInterface.UiBuilder.OpenMainUi -= ConfigWindow.Toggle;
        Service.CommandManager.RemoveHandler("/deathviewer");
        Service.CommandManager.RemoveHandler("/dv");
        try {
            dtrEntry?.Dispose();
        } catch {
            // ignored
        }
        windowSystem.RemoveAllWindows();
        CombatCapture.DeathDetected -= Notifier.OnDeath;
        CombatCapture.Dispose();
        Notifier.Dispose();
        Engine.Dispose();
        ArrRecorder.Dispose();
        ReplayPlayer.Dispose();
        FakeServer.Dispose();
    }
}
