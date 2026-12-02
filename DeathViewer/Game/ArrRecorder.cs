using Dalamud.Game.Config;
using Dalamud.Hooking;
using FFXIVClientStructs.FFXIV.Client.System.Framework;
using Hypostasis.Game;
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

    // Same patches ARealmRecorded applies to make the game's duty recorder start
    // immediately and silently (no "commence record ready check" toast).
    private AsmPatch? alwaysRecordPatch;
    private AsmPatch? removeRecordReadyToastPatch;
    private AsmPatch? removeReplayableContentCheckPatch;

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
                DvLog.Info("ARealmRecorded is loaded - it drives the .dat recording, DeathViewer will just collect the files.");
                return;
            }

            if (!Common.IsValid(Common.ContentsReplayModule)) {
                DvLog.Warn("ContentsReplayModule signature not resolved - .dat recording disabled.");
                return;
            }

            ContentsReplayModule.onZoneInPacket.CreateHook(OnZoneInPacketDetour);
            zoneInHook = ContentsReplayModule.onZoneInPacket.Hook;
            zoneInHook?.Enable();
            DvLog.Info("packet replay (.dat) recording hook installed (activates only when the in-game Contents Replay setting is ON).");

            // The user asked for .dat recording via the config - turn the game setting on
            // ourselves instead of nagging. The detour still refuses to touch the game's
            // recorder while the setting is OFF, because that crashes the game.
            if (!ReplaySettingOn()) {
                try {
                    Service.GameConfig.Set(UiConfigOption.ContentsReplayEnable, 1u);
                    DvLog.Info("auto-enabled the in-game Contents Replay recording setting (UiConfig ContentsReplayEnable = 1)");
                } catch (Exception e) {
                    DvLog.Warn($"could not auto-enable the Contents Replay setting: {e.Message}");
                }
            }

            WarnIfReplaySettingOff();
        } catch (Exception e) {
            DvLog.Error(e, "failed to initialize packet replay recording");
        }
    }

    private bool patchesApplied;

    private static bool ReplaySettingOn() =>
        Service.GameConfig.TryGet(UiConfigOption.ContentsReplayEnable, out uint v) && v != 0;

    private static void WarnIfReplaySettingOff() {
        if (!ReplaySettingOn())
            DvLog.Warn("In-game 'Contents Replay' recording setting (UiConfig ContentsReplayEnable) is OFF - .dat recording stays inactive (the game crashes if forced while off). Enable it in the config window or System Configuration.");
    }

    private void OnZoneInPacketDetour(ContentsReplayModule* module, uint objectId, nint packet) {
        ContentsReplayModule.onZoneInPacket.Original(module, objectId, packet);

        try {
            // Never touch the game's recorder while its setting is off - the module is
            // not initialized then and driving it crashes the game on zone-in.
            if (module == null || !ReplaySettingOn())
                return;

            // Apply the gate-skipping patches lazily, only when we will actually record.
            if (!patchesApplied) {
                patchesApplied = true;
                alwaysRecordPatch = Patches.TryPatch("24 06 3C 02 75 29", new byte?[] { 0xEB, 0x25 });
                removeRecordReadyToastPatch = Patches.TryPatch("BA CB 07 00 00 48 8B CF E8",
                    new byte?[] { 0x90, 0x90, 0x90, 0x90, 0x90, 0x90, 0x90, 0x90, 0x90, 0x90, 0x90, 0x90, 0x90, 0x90 });
                removeReplayableContentCheckPatch = Patches.TryPatch("F6 40 ?? 02 74 04 B0 01 EB 02 32 C0 40 84 FF",
                    new byte?[] { 0x90, 0x90, 0x90, 0x90, 0x90, 0x90 });
            }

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
            DvLog.Info($"packet replay: recording started for content {id} (IsRecording={module->IsRecording})");
        } catch (Exception e) {
            DvLog.Error(e, "error in OnZoneInPacket detour");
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
                DvLog.Info($"DeathViewer: saved packet replay {dest}");
            }
        } catch (Exception e) {
            DvLog.Error(e, "failed to collect replay .dat");
        }
    }

    public void Dispose() {
        try {
            zoneInHook?.Dispose();
            alwaysRecordPatch?.Dispose();
            removeRecordReadyToastPatch?.Dispose();
            removeReplayableContentCheckPatch?.Dispose();
        } catch {
            // ignored
        }
    }
}
