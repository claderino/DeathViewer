using Dalamud.Hooking;
using FFXIVClientStructs.FFXIV.Client.System.Framework;
using Hypostasis.Game.Structures;
using Lumina.Excel.Sheets;

namespace DeathViewer.Game;

/// <summary>
/// Records an ARR-style packet replay (.dat) using the game's own ContentsReplayModule
/// (the same mechanism ARealmRecorded drives). When ARealmRecorded is installed and loaded
/// we skip hooking and just collect the .dat files it produces. New .dat files in the game's
/// replay folder are copied into the configured output directory.
/// </summary>
public unsafe class ArrRecorder : IDisposable {
    // Same whitelist ARealmRecorded uses (ContentType row ids: 1=Raid? 2=Dungeon, 3=Trial, ...)
    private static readonly HashSet<uint> WhitelistedContentTypes = [1, 2, 3, 4, 5, 9, 28, 29, 30, 37, 39];

    private readonly Plugin plugin;
    private Hook<ContentsReplayModule.OnZoneInPacketDelegate>? zoneInHook;
    private readonly HashSet<string> copiedFiles = new(StringComparer.OrdinalIgnoreCase);
    private DateTime lastScan = DateTime.MinValue;

    public ArrRecorder(Plugin plugin) {
        this.plugin = plugin;
    }

    public static string ReplayFolder {
        get {
            var fw = Framework.Instance();
            return fw == null ? string.Empty : Path.Combine(fw->UserPathString, "replay");
        }
    }

    public bool ArrLoaded => Service.PluginInterface.InstalledPlugins.Any(p =>
        p.InternalName.Equals("ARealmRecorded", StringComparison.OrdinalIgnoreCase) && p.IsLoaded);

    public void Initialize() {
        if (!plugin.Config.RecordPacketReplay)
            return;

        try {
            Hypostasis.Hypostasis.Initialize(plugin, Service.PluginInterface);
            Hypostasis.Dalamud.DalamudApi.SigScanner.InjectSignatures();

            if (plugin.Config.SkipPacketReplayIfArrLoaded && ArrLoaded) {
                Service.PluginLog.Information("DeathViewer: ARealmRecorded is loaded - it drives the .dat recording, DeathViewer will just collect the files.");
                return;
            }

            if (!Common.IsValid(Common.ContentsReplayModule)) {
                Service.PluginLog.Warning("DeathViewer: ContentsReplayModule signature not resolved - .dat recording disabled.");
                return;
            }

            ContentsReplayModule.onZoneInPacket.CreateHook(OnZoneInPacketDetour);
            zoneInHook = ContentsReplayModule.onZoneInPacket.Hook;
            zoneInHook?.Enable();
            Service.PluginLog.Information("DeathViewer: packet replay (.dat) recording enabled.");
        } catch (Exception e) {
            Service.PluginLog.Error(e, "DeathViewer: failed to initialize packet replay recording");
        }
    }

    private void OnZoneInPacketDetour(ContentsReplayModule* module, uint objectId, nint packet) {
        ContentsReplayModule.onZoneInPacket.Original(module, objectId, packet);

        try {
            if (module == null)
                return;
            var id = module->initZonePacket.contentFinderCondition;
            if (id == 0)
                return;
            var cfc = Service.DataManager.GetExcelSheet<ContentFinderCondition>().GetRowOrDefault(id);
            if (cfc == null || !WhitelistedContentTypes.Contains(cfc.Value.ContentType.RowId))
                return;

            // Force the game's duty recorder on for this instance (same as ARealmRecorded).
            ContentsReplayModule.initializeRecording.Original(module);
            module->BeginRecording();
            var header = module->replayHeader;
            header.localCID = 0; // don't bind the replay to our character
            module->replayHeader = header;
        } catch (Exception e) {
            Service.PluginLog.Error(e, "DeathViewer: error in OnZoneInPacket detour");
        }
    }

    /// <summary>Copies any new .dat files from the game replay folder into the output directory.</summary>
    public void ScanForNewReplays() {
        if (!plugin.Config.RecordPacketReplay)
            return;
        if ((DateTime.UtcNow - lastScan).TotalSeconds < 5)
            return;
        lastScan = DateTime.UtcNow;

        try {
            var folder = ReplayFolder;
            if (folder.Length == 0 || !Directory.Exists(folder))
                return;
            var files = Directory.GetFiles(folder, "*.dat", SearchOption.AllDirectories);
            foreach (var f in files) {
                if (copiedFiles.Contains(f))
                    continue;
                copiedFiles.Add(f);
                var dest = Path.Combine(plugin.Config.OutputDirectory,
                    $"Replay_{Path.GetFileNameWithoutExtension(f)}_{File.GetLastWriteTime(f):yyyyMMdd-HHmmss}.dat");
                Directory.CreateDirectory(plugin.Config.OutputDirectory);
                File.Copy(f, dest, overwrite: false);
                Service.PluginLog.Information($"DeathViewer: saved packet replay {dest}");
            }
        } catch (Exception e) {
            Service.PluginLog.Error(e, "DeathViewer: failed to collect replay .dat");
        }
    }

    public void Dispose() {
        try {
            zoneInHook?.Dispose();
        } catch {
            // ignored
        }
    }
}
