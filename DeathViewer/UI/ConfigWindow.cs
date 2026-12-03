using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Windowing;
using DeathViewer.Capture;

namespace DeathViewer.UI;

public class ConfigWindow : Window {
    private readonly Plugin plugin;

    public ConfigWindow(Plugin plugin) : base("DeathViewer Config###deathviewerConfig") {
        this.plugin = plugin;
        SizeConstraints = new WindowSizeConstraints {
            MinimumSize = new System.Numerics.Vector2(480, 400),
            MaximumSize = new System.Numerics.Vector2(float.MaxValue, float.MaxValue),
        };
    }

    /// <summary>Opens a file picker over the output dir + the game's replay folder and plays the chosen .dat natively.</summary>
    private void PickAndPlayDat() {
        try {
            var cfg = plugin.Config;
            var initial = Directory.Exists(cfg.OutputDirectory)
                ? cfg.OutputDirectory
                : (Directory.Exists(Game.ArrRecorder.ReplayFolder) ? Game.ArrRecorder.ReplayFolder : Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments));
            using var ofd = new System.Windows.Forms.OpenFileDialog {
                Filter = "Duty replay (*.dat)|*.dat|All files (*.*)|*.*",
                Title = "Play back a .dat recording",
                InitialDirectory = initial,
                Multiselect = false,
            };
            if (ofd.ShowDialog() != System.Windows.Forms.DialogResult.OK || string.IsNullOrEmpty(ofd.FileName))
                return;
            plugin.ReplayPlayer.Play(ofd.FileName);
        } catch (Exception e) {
            DvLog.Error(e, "dat picker failed");
            Service.ChatGui.PrintError($"[DeathViewer] Could not open the file picker: {e.Message} - use the recordings window instead.");
        }
    }

    public override void Draw() {
        var cfg = plugin.Config;

        if (ImGui.CollapsingHeader("Recording", ImGuiTreeNodeFlags.DefaultOpen)) {
            var enabled = cfg.RecordingEnabled;
            if (ImGui.Checkbox("Record continuously (rolling buffer)", ref enabled)) {
                cfg.RecordingEnabled = enabled;
                cfg.Save();
                if (enabled)
                    _ = plugin.Engine.StartAsync();
                else
                    plugin.Engine.Stop();
            }

            ImGui.TextDisabled(plugin.Engine.IsRunning
                ? $"Recording: ACTIVE ({plugin.Engine.FfmpegPath})"
                : $"Recording: {(plugin.Engine.LastError ?? "inactive")}");

            var showDtr = cfg.ShowDtrToggle;
            if (ImGui.Checkbox("Show toggle in the server info bar (DTR bar, top of screen)", ref showDtr)) {
                cfg.ShowDtrToggle = showDtr;
                cfg.Save();
            }

            var buffer = cfg.BufferSeconds;
            if (ImGui.SliderInt("Buffer length (seconds of video kept for each death)##buffer", ref buffer, 5, 300)) {
                cfg.BufferSeconds = buffer;
                cfg.Save();
            }

            var post = cfg.PostDeathSeconds;
            if (ImGui.SliderInt("Also record this many seconds AFTER the death##post", ref post, 0, 10)) {
                cfg.PostDeathSeconds = post;
                cfg.Save();
            }

            var fps = cfg.Fps;
            if (ImGui.SliderInt("Capture FPS##fps", ref fps, 10, 60)) {
                cfg.Fps = fps;
                cfg.Save();
            }

            var crf = cfg.Crf;
            if (ImGui.SliderInt("Quality (CRF, lower = bigger file)##crf", ref crf, 18, 35)) {
                cfg.Crf = crf;
                cfg.Save();
            }

            var scale = cfg.ScalePercent;
            if (ImGui.SliderInt("Resolution scale %##scale", ref scale, 25, 100)) {
                cfg.ScalePercent = scale;
                cfg.Save();
            }

            ImGui.Text("Output folder:");
            ImGui.SameLine();
            ImGui.SetNextItemWidth(320);
            var dir = cfg.OutputDirectory;
            if (ImGui.InputText("##outdir", ref dir, 512)) {
                cfg.OutputDirectory = dir;
                cfg.Save();
            }
            ImGui.SameLine();
            if (ImGui.Button("Open"))
                DeathNotifier.OpenFolder(cfg.OutputDirectory);

            ImGui.Text("ffmpeg path (empty = auto-detect):");
            ImGui.SameLine();
            ImGui.SetNextItemWidth(320);
            var ff = cfg.FfmpegPath;
            if (ImGui.InputText("##ffmpeg", ref ff, 512)) {
                cfg.FfmpegPath = ff;
                cfg.Save();
            }
            ImGui.SameLine();
            if (ImGui.Button("Auto-detect"))
                cfg.FfmpegPath = FfmpegLocator.Find(cfg.FfmpegPath) ?? string.Empty;
            ImGui.SameLine();
            if (ImGui.Button("Download ffmpeg")) {
                var configDir = Service.PluginInterface.GetPluginConfigDirectory();
                _ = Task.Run(async () => {
                    var path = await FfmpegLocator.DownloadAsync(Path.Combine(configDir, "bin"));
                    if (path != null) {
                        cfg.FfmpegPath = path;
                        cfg.Save();
                    }
                });
            }

            var keep = cfg.KeepRecordingsDays;
            if (ImGui.InputInt("Delete recordings older than (days, 0 = never)##keep", ref keep)) {
                cfg.KeepRecordingsDays = Math.Max(0, keep);
                cfg.Save();
            }

            var srcItems = new[] { CaptureSourceMode.MirrorWindow, CaptureSourceMode.GameWindow, CaptureSourceMode.PickedWindow, CaptureSourceMode.Display };
            var srcNames = new[] { "Clean mirror window (MoK-style, no overlays)", "Game window", "Picked window", "Whole display" };
            var src = Array.IndexOf(srcItems, cfg.CaptureSource);
            if (src < 0)
                src = 0;
            if (ImGui.Combo("Capture source##src", ref src, string.Join('\0', srcNames) + '\0')) {
                cfg.CaptureSource = srcItems[src];
                cfg.Save();
                _ = plugin.Engine.StartAsync();
            }

            if (cfg.CaptureSource == CaptureSourceMode.MirrorWindow) {
                var min = cfg.MirrorStartMinimized;
                if (ImGui.Checkbox("Start mirror window hidden off-screen (background, recommended)", ref min)) {
                    cfg.MirrorStartMinimized = min;
                    cfg.Save();
                }

                ImGui.TextDisabled(plugin.Mirror is { Ready: true }
                    ? "Mirror window: running (recording is overlay-free)"
                    : "Mirror window: not running");
            }

            if (cfg.CaptureSource == CaptureSourceMode.PickedWindow) {
                if (ImGui.Button("Pick window to record..."))
                    _ = plugin.Engine.PickWindowAsync();
            }
        }

        if (ImGui.CollapsingHeader("Chat links on death", ImGuiTreeNodeFlags.DefaultOpen)) {
            var announce = cfg.AnnounceInChat;
            if (ImGui.Checkbox("Print clickable links when someone dies", ref announce)) {
                cfg.AnnounceInChat = announce;
                cfg.Save();
            }

            var scope = (int)cfg.AnnounceFor;
            if (ImGui.Combo("Announce for##scope", ref scope, "Just me\0My party\0Everyone\0")) {
                cfg.AnnounceFor = (AnnounceScope)scope;
                cfg.Save();
            }

            var requireDr = cfg.RequireDeathRecap;
            if (ImGui.Checkbox("Only when DeathRecap is installed and loaded", ref requireDr)) {
                cfg.RequireDeathRecap = requireDr;
                cfg.Save();
            }

            if (ImGui.Button("Open replay of last death"))
                Service.CommandManager.ProcessCommand("/deathviewer replay");
            ImGui.SameLine();
            if (ImGui.Button("Open recordings window"))
                plugin.RecordingsWindow.Toggle();
            ImGui.SameLine();
            if (ImGui.Button("Party camera panel"))
                plugin.PartyPanel.Toggle();
        }

        if (ImGui.CollapsingHeader("Packet replay (.dat, ARealmRecorded-style)")) {
            var rec = cfg.RecordPacketReplay;
            if (ImGui.Checkbox("Record a packet replay (.dat) alongside the video", ref rec)) {
                cfg.RecordPacketReplay = rec;
                cfg.Save();
            }

            var skipArr = cfg.SkipPacketReplayIfArrLoaded;
            if (ImGui.Checkbox("Let ARealmRecorded drive the recording when it is loaded", ref skipArr)) {
                cfg.SkipPacketReplayIfArrLoaded = skipArr;
                cfg.Save();
            }

            ImGui.TextWrapped("The .dat uses the game's own duty-replay recorder (same as ARealmRecorded). " +
                                "Files are copied from the game's replay folder into the output folder. " +
                                "Play them back with the ▶ Play button (or in ARealmRecorded), then use the party camera panel to swing the view to any party member.");

            if (ImGui.Button("▶ Play back a .dat file…"))
                PickAndPlayDat();
            ImGui.SameLine();
            if (ImGui.Button("Browse all recordings"))
                plugin.RecordingsWindow.Toggle();
            ImGui.TextDisabled("Play natively from the overworld/inn; in-duty use the 👁 View button in the recordings window.");
            var replayOn = Service.GameConfig.TryGet(Dalamud.Game.Config.UiConfigOption.ContentsReplayEnable, out uint v) && v != 0;
            ImGui.TextDisabled(replayOn
                ? "In-game 'Contents Replay' recording setting: ON"
                : "In-game 'Contents Replay' recording setting: OFF (recording will not start)");
            if (!replayOn && ImGui.Button("Enable in-game replay recording setting"))
                Service.GameConfig.Set(Dalamud.Game.Config.UiConfigOption.ContentsReplayEnable, 1u);
        }

        if (ImGui.CollapsingHeader("Logging")) {
            var dbg = cfg.DebugLogging;
            if (ImGui.Checkbox("Verbose debug logging (slower, more detail in the Dalamud log)", ref dbg)) {
                cfg.DebugLogging = dbg;
                cfg.Save();
                DvLog.ApplyLevel();
            }

            var safe = cfg.SafeMode;
            if (ImGui.Checkbox("Safe mode (no code patches, no raw calls - use if the game crashes on a new patch)", ref safe)) {
                cfg.SafeMode = safe;
                cfg.Save();
            }

            ImGui.TextWrapped("Logs are in the Dalamud log, tagged [DeathViewer]. Enable verbose logging, reproduce the issue, then share the log.");
            if (ImGui.Button("Open log window in-game (/xllog)"))
                Service.CommandManager.ProcessCommand("/xllog");
            ImGui.SameLine();
            if (ImGui.Button("Open log folder")) {
                var logDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "XIVLauncher", "logs");
                DeathNotifier.OpenFolder(logDir);
            }
        }

        if (ImGui.CollapsingHeader("Offline replay (fake server, no login)")) {
            ImGui.TextWrapped("Starts a fake lobby+zone server inside the plugin. Launching the offline client points a second game instance at it via a separate -userpath config (your main client keeps its real login). Duty replays then play natively with no server responses needed.");
            var fs = plugin.FakeServer;
            ImGui.TextDisabled(fs.IsRunning
                ? $"Fake server: RUNNING (lobby 127.0.0.1:{fs.LobbyPort}, zone 127.0.0.1:{fs.ZonePort})"
                : "Fake server: stopped");
            if (ImGui.Button(fs.IsRunning ? "Stop fake server" : "Start fake server")) {
                if (fs.IsRunning) fs.Stop(); else fs.Start();
            }
            ImGui.SameLine();
            var latestDat = Directory.Exists(cfg.OutputDirectory)
                ? Directory.GetFiles(cfg.OutputDirectory, "*.dat").OrderByDescending(File.GetLastWriteTime).FirstOrDefault()
                : null;
            if (ImGui.Button("Launch offline client (fake server)")) {
                if (!fs.IsRunning)
                    fs.Start();
                fs.LaunchOfflineClient(latestDat);
            }
            ImGui.SameLine();
            ImGui.TextDisabled(latestDat == null ? "no .dat yet" : $"replay: {Path.GetFileName(latestDat)}");
        }

        if (ImGui.CollapsingHeader("ARealmRecorded (other players' perspectives)")) {
            var arr = Service.PluginInterface.InstalledPlugins.FirstOrDefault(p => p.InternalName == "ARealmRecorded");
            ImGui.TextWrapped(arr == null
                ? "ARealmRecorded is not installed. It records your own client's view; to watch from another player's perspective, ask them for their .dat replay file and drop it into the replay folder below."
                : "ARealmRecorded is installed. Its replay folder:");
            ImGui.SameLine();
            if (ImGui.Button("Open ARR replay folder"))
                RecordingsWindow.OpenArrFolder();
            ImGui.TextDisabled(RecordingsWindow.ArrReplayFolder ?? "(unknown)");
        }
    }
}
