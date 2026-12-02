using System.Diagnostics;
using Dalamud.Game.Text;
using Dalamud.Game.Text.SeStringHandling;
using Dalamud.Game.Text.SeStringHandling.Payloads;
using DeathViewer.Game;
using Newtonsoft.Json;

namespace DeathViewer;

/// <summary>
/// Receives deaths from <see cref="CombatEventCapture"/>, triggers the recording
/// finalization and prints the clickable chat links (video / replay / folder).
/// </summary>
public class DeathNotifier {
    private readonly Plugin plugin;
    private DalamudLinkPayload linkPayload = null!;

    public readonly List<DeathRecord> Deaths = new();

    /// <summary>Deaths in the current zone/instance (cleared on territory change).</summary>
    public readonly List<DeathRecord> EncounterDeaths = new();

    public void ClearEncounter() {
        lock (Deaths)
            EncounterDeaths.Clear();
    }

    public DeathNotifier(Plugin plugin) {
        this.plugin = plugin;
    }

    public void Initialize() {
        linkPayload = Service.ChatGui.AddChatLinkHandler(0, OnLinkClick);
    }

    public void Dispose() {
        Service.ChatGui.RemoveChatLinkHandler(0);
    }

    public void OnDeath(DeathRecord death) {
        DvLog.Info($"Death detected: {death.PlayerName} ({death.PlayerId:X8}), {death.Events.Count} events captured");
        lock (Deaths) {
            Deaths.Insert(0, death);
            if (Deaths.Count > Math.Max(1, plugin.Config.KeepDeaths))
                Deaths.RemoveRange(Math.Max(1, plugin.Config.KeepDeaths), Deaths.Count - Math.Max(1, plugin.Config.KeepDeaths));
            EncounterDeaths.Insert(0, death);
        }

        // Kick off video assembly in the background, delayed so the cut includes
        // PostDeathSeconds of footage after the death; the chat link waits on this task.
        if (plugin.Engine.IsRunning) {
            DvLog.Info($"video finalize scheduled for {death.PlayerName} (rolls {plugin.Config.PostDeathSeconds}s past the death)");
            death.VideoTask = Task.Run(async () => {
                var delay = Math.Clamp(plugin.Config.PostDeathSeconds, 0, 30);
                if (delay > 0)
                    await Task.Delay(TimeSpan.FromSeconds(delay));
                death.VideoPath = await plugin.Engine.FinalizeRecordingAsync(death.PlayerName, death.TimeOfDeath);
                if (death.VideoPath == null)
                    DvLog.Warn($"no video produced for {death.PlayerName} - see finalize messages above");
                WriteSidecar(death);
            });
        } else {
            DvLog.Warn($"engine not running at death of {death.PlayerName} - no video captured (start recording via the DTR bar toggle)");
        }

        if (ShouldAnnounceInChat(death))
            PrintLinks(death);

        // Persist the sampled actor positions around the death so the top-down replay
        // still works after relog / once the rolling timeline has moved on.
        try {
            var dir = plugin.Config.OutputDirectory;
            Directory.CreateDirectory(dir);
            var sidecar = Path.Combine(dir, $"Death_{SanitizeName(death.PlayerName)}_{death.TimeOfDeath:yyyyMMdd-HHmmss}.positions.json");
            var start = death.TimeOfDeath - TimeSpan.FromSeconds(Math.Max(5, plugin.Config.BufferSeconds));
            var end = death.TimeOfDeath + TimeSpan.FromSeconds(Math.Clamp(plugin.Config.PostDeathSeconds, 0, 30));
            death.PositionsPath = plugin.Timeline.SaveWindow(sidecar, start, end);
        } catch (Exception e) {
            DvLog.Error(e, "failed to save positions sidecar");
        }

        // Flush the in-progress .dat right at the death instead of waiting for duty end.
        if (plugin.Config.RecordPacketReplay && !plugin.ArrRecorder.ArrLoaded)
            plugin.ArrRecorder.FlushRecording();
    }

    private static string SanitizeName(string name) =>
        string.Concat(name.Select(c => char.IsLetterOrDigit(c) ? c : '_'));

    private bool ShouldAnnounceInChat(DeathRecord death) {
        var cfg = plugin.Config;
        if (!cfg.AnnounceInChat)
            return false;
        if (cfg.RequireDeathRecap && !DeathRecapPresent())
            return false;
        return cfg.AnnounceFor switch {
            AnnounceScope.Self => Service.ObjectTable.LocalPlayer?.EntityId == death.PlayerId,
            AnnounceScope.Party => IsInParty(death.PlayerId),
            _ => true,
        };
    }

    private static bool DeathRecapPresent() =>
        Service.PluginInterface.InstalledPlugins.Any(p =>
            p.InternalName.Equals("DeathRecap", StringComparison.OrdinalIgnoreCase) && p.IsLoaded);

    private static bool IsInParty(uint entityId) {
        var party = Service.PartyList;
        if (party.Length == 0)
            return entityId == Service.ObjectTable.LocalPlayer?.EntityId;
        for (var i = 0; i < party.Length; i++)
            if (party[i] is { } member && member.EntityId == entityId)
                return true;
        return false;
    }

    private void PrintLinks(DeathRecord death) {
        var cfg = plugin.Config;
        // Single clickable link: opens the DeathRecap-style death list window, where the
        // video recording, fflogs-style replay and .dat playback can be opened from.
        var msg = new SeString(
            new TextPayload("[DeathViewer] "),
            linkPayload, new UIForegroundPayload(710), new TextPayload("[Deaths]"), new UIForegroundPayload(0),
            new DeathViewerLinkPayload(death.TimeOfDeath.Ticks, DeathViewerLinkPayload.ActionReplay), RawPayload.LinkTerminator,
            new TextPayload(" "),
            new UIForegroundPayload(1), new TextPayload(death.PlayerName), new UIForegroundPayload(0),
            new TextPayload(" has died"));
        Service.ChatGui.Print(new XivChatEntry { Message = msg, Type = cfg.ChatType });
        DvLog.Info($"chat link printed for {death.PlayerName}");
    }

    public void OnLinkClick(uint cmdId, SeString msg) {
        try {
            // The clicked link's payload region ends with RawPayload.LinkTerminator, so
            // don't just take the last RawPayload - find the one that is actually ours.
            DeathViewerLinkPayload? payload = null;
            foreach (var raw in msg.Payloads.OfType<RawPayload>()) {
                if (DeathViewerLinkPayload.Decode(raw) is { } decoded) {
                    payload = decoded;
                    break;
                }
            }

            if (payload == null) {
                DvLog.Debug($"link click ignored, payloads: {string.Join(",", msg.Payloads.Select(p => p.Type))}");
                return;
            }

            DeathRecord? death;
            lock (Deaths)
                death = Deaths.FirstOrDefault(d => d.TimeOfDeath.Ticks == payload.DeathTicks);
            if (death == null)
                return;

            switch (payload.Action) {
                case DeathViewerLinkPayload.ActionVideo:
                    OpenVideo(death);
                    break;
                case DeathViewerLinkPayload.ActionReplay:
                    plugin.ReplayWindow.ShowDeath(death);
                    break;
                case DeathViewerLinkPayload.ActionFolder:
                    OpenFolder(plugin.Config.OutputDirectory);
                    break;
            }
        } catch (Exception e) {
            DvLog.Error(e, "link click failed");
        }
    }

    private void OpenVideo(DeathRecord death) {
        var task = death.VideoTask;
        if (task != null) {
            try {
                if (!task.Wait(TimeSpan.FromSeconds(60)))
                    Service.ChatGui.PrintError("[DeathViewer] Recording is still being saved, try again in a moment.");
            } catch (Exception e) {
                DvLog.Error(e, "waiting for recording failed");
            }
        }

        if (death.VideoPath is { } path && File.Exists(path)) {
            try {
                Process.Start(new ProcessStartInfo { FileName = path, UseShellExecute = true });
            } catch (Exception e) {
                Service.ChatGui.PrintError($"[DeathViewer] Could not open video: {e.Message}");
            }
        } else if (plugin.Engine.IsRunning) {
            Service.ChatGui.PrintError("[DeathViewer] No recording was captured for this death.");
        } else {
            Service.ChatGui.PrintError("[DeathViewer] Recording is disabled or ffmpeg was not found - see /deathviewer config.");
        }
    }

    public static void OpenFolder(string path) {
        try {
            Directory.CreateDirectory(path);
            Process.Start(new ProcessStartInfo { FileName = path, UseShellExecute = true });
        } catch (Exception e) {
            Service.ChatGui.PrintError($"[DeathViewer] Could not open folder: {e.Message}");
        }
    }

    private static void WriteSidecar(DeathRecord death) {
        try {
            if (death.VideoPath == null)
                return;
            var sidecar = Path.ChangeExtension(death.VideoPath, ".death.json");
            var data = new {
                death.PlayerName,
                death.TimeOfDeath,
                Video = Path.GetFileName(death.VideoPath),
                Events = death.Events.Select(e => new {
                    e.Time, e.Source, e.Action, e.Amount, e.Crit, e.DirectHit, Kind = e.Kind.ToString(),
                }),
            };
            File.WriteAllText(sidecar, JsonConvert.SerializeObject(data, Formatting.Indented));
        } catch (Exception e) {
            DvLog.Error(e, "failed to write sidecar json");
        }
    }
}
