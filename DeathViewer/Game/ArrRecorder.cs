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

    // No ASM patches are applied - see OnZoneInPacketDetour for why.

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
            Service.Framework.Update += OnFrameworkUpdate;
            DvLog.Info("packet replay (.dat) recording hook installed (activates only when the in-game Contents Replay setting is ON).");

            // The user asked for .dat recording via the config - turn the game setting on
            // ourselves instead of nagging. The detour still refuses to touch the game's
            // recorder while the setting is OFF, because that crashes the game.
            // (Plugin re-asserts this periodically - at plugin load the game config
            // may not be writable yet and the write does not stick.)
            if (EnsureReplaySettingOn())
                DvLog.Info("in-game Contents Replay recording setting is ON");
            else
                WarnIfReplaySettingOff();
        } catch (Exception e) {
            DvLog.Error(e, "failed to initialize packet replay recording");
        }
    }

    internal static bool ReplaySettingOn() =>
        Service.GameConfig.TryGet(UiConfigOption.ContentsReplayEnable, out uint v) && v != 0;

    /// <summary>Writes the in-game Contents Replay setting to ON (idempotent). Returns true if it reads back ON.</summary>
    internal static bool EnsureReplaySettingOn() {
        if (ReplaySettingOn())
            return true;
        try {
            Service.GameConfig.Set(UiConfigOption.ContentsReplayEnable, 1u);
        } catch (Exception e) {
            DvLog.Warn($"could not set Contents Replay setting: {e.Message}");
        }

        return ReplaySettingOn();
    }

    private static void WarnIfReplaySettingOff() {
        if (!ReplaySettingOn())
            DvLog.Warn("In-game 'Contents Replay' recording setting (UiConfig ContentsReplayEnable) is OFF - .dat recording stays inactive (the game crashes if forced while off). Enable it in the config window or System Configuration.");
    }

    private void OnZoneInPacketDetour(ContentsReplayModule* module, uint objectId, nint packet) {
        ContentsReplayModule.onZoneInPacket.Original(module, objectId, packet);

        try {
            if (module == null)
                return;

            var settingOn = ReplaySettingOn();
            var status = module->status;
            var id = module->initZonePacket.contentFinderCondition;
            DvLog.Info($"zone-in packet: settingOn={settingOn} status=0x{status:X2} content={id}");

            // Never touch the game's recorder while its setting is off - driving it then
            // crashes the game on zone-in. NOTE: we deliberately do NOT apply
            // ARealmRecorded's ASM patches here (alwaysRecord / record-ready toast /
            // replayable-content check): on current builds those byte patterns can
            // match the wrong code and corrupt the zone-in handler (0xc0000005).
            // With the in-game setting ON the game's own checks pass for duties.
            // (ARealmRecorded's extra status&1 guard is not used: on current builds the
            // status byte reads 0x00 at zone-in and would block recording forever.)
            if (!settingOn || !plugin.Config.RecordingEnabled) {
                DvLog.Info($"zone-in packet: skipping recorder (settingOn={settingOn}, recordingEnabled={plugin.Config.RecordingEnabled}, status=0x{status:X2})");
                return;
            }

            if (id == 0)
                return;
            var cfc = Service.DataManager.GetExcelSheet<ContentFinderCondition>().GetRowOrDefault(id);
            if (cfc == null || !WhitelistedContentTypes.Contains(cfc.Value.ContentType.RowId)) {
                DvLog.Info($"zone-in packet: content {id} not whitelisted - no .dat");
                return;
            }

            StartRecording(module, id);
        } catch (Exception e) {
            DvLog.Error(e, "error in OnZoneInPacket detour");
        }
    }

    /// <summary>Called periodically after login - if we are already inside a whitelisted duty, start recording now (the zone-in packet already fired before the setting was ON).</summary>
    public unsafe void OnReplaySettingEnabled() {
        try {
            if (!plugin.Config.RecordingEnabled)
                return; // user explicitly stopped recording - don't restart
            var module = Common.ContentsReplayModule;
            if (!Common.IsValid(module) || module == null)
                return;
            var status = module->status;
            var territory = Service.ClientState.TerritoryType;
            var tt = Service.DataManager.GetExcelSheet<TerritoryType>().GetRowOrDefault(territory);
            var id = tt?.ContentFinderCondition.RowId ?? 0;
            var whitelisted = false;
            if (id != 0) {
                var cfc = Service.DataManager.GetExcelSheet<ContentFinderCondition>().GetRowOrDefault(id);
                whitelisted = cfc != null && WhitelistedContentTypes.Contains(cfc.Value.ContentType.RowId);
            }

            if (territory != lastKickLogTerritory) {
                lastKickLogTerritory = territory;
                DvLog.Info($"replay kick check: territory={territory} content={id} whitelisted={whitelisted} settingOn={ReplaySettingOn()} status=0x{status:X2} isRecording={module->IsRecording}");
            }

            if (module->IsRecording)
                return;
            if (!ReplaySettingOn())
                return;
            if (!whitelisted)
                return;
            if (territory == attemptedKickTerritory)
                return; // already tried for this zone - don't spam every 5s
            attemptedKickTerritory = territory;
            DvLog.Info($"already inside whitelisted content {id} - starting .dat recording now");
            StartRecording(module, id);
        } catch (Exception e) {
            DvLog.Error(e, "OnReplaySettingEnabled failed");
        }
    }

    private uint lastKickLogTerritory;
    private uint attemptedKickTerritory;

    // Deferred restart after a flush: EndRecording's file save is processed asynchronously
    // by the game (dataLoadType=5); restarting immediately can truncate the .dat being
    // written. We wait until the save is done (or a deadline passes) on the framework tick.
    private uint pendingRestartContent;
    private DateTime pendingRestartDeadline;

    /// <summary>Flushes the in-progress .dat now by calling the game's EndRecording (the same thing the game does at duty end) - the buffered packets are written to the replay folder immediately.</summary>
    public unsafe void FlushRecording(bool restart = true) {
        try {
            var module = Common.ContentsReplayModule;
            if (!Common.IsValid(module) || module == null)
                return;
            if (!module->IsRecording) {
                DvLog.Debug("flush: recorder not active, nothing to flush");
                return;
            }

            DvLog.Info($"flush: calling EndRecording now (status 0x{module->status:X2}) - the game should write the .dat immediately");
            module->EndRecording();
            DvLog.Info($"flush: after EndRecording status=0x{module->status:X2} IsRecording={module->IsRecording}");

            // Restart so the rest of the duty keeps being captured, like the rolling video
            // buffer does (each death produces its own .dat clip) - but DEFERRED until the
            // asynchronous save has finished, otherwise the new recording truncates the
            // .dat mid-write. When the user explicitly stops recording, don't restart.
            if (!restart) {
                DvLog.Info("flush: not restarting (explicit stop)");
                return;
            }

            var id = module->initZonePacket.contentFinderCondition;
            var cfc = id != 0 ? Service.DataManager.GetExcelSheet<ContentFinderCondition>().GetRowOrDefault(id) : null;
            if (id != 0 && cfc != null && WhitelistedContentTypes.Contains(cfc.Value.ContentType.RowId)) {
                pendingRestartContent = id;
                pendingRestartDeadline = DateTime.UtcNow.AddSeconds(5);
                DvLog.Info($"flush: restart of .dat recording deferred until the save completes (content={id})");
            } else {
                DvLog.Info($"flush: not restarting (content={id})");
            }
        } catch (Exception e) {
            DvLog.Error(e, "flush failed");
        }
    }

    // Runs the deferred post-flush restart once the game's asynchronous save is done
    // (IsRecording false and dataLoadType back to 0), or after the deadline as a fallback.
    private unsafe void OnFrameworkUpdate(Dalamud.Plugin.Services.IFramework framework) {
        if (pendingRestartContent == 0)
            return;
        var module = Common.ContentsReplayModule;
        if (!Common.IsValid(module) || module == null) {
            pendingRestartContent = 0;
            return;
        }
        var saveDone = !module->IsRecording && module->dataLoadType == 0;
        if (saveDone || DateTime.UtcNow >= pendingRestartDeadline) {
            var id = pendingRestartContent;
            pendingRestartContent = 0;
            if (saveDone)
                DvLog.Info($"flush: save complete, restarting .dat recording for the rest of the duty (content={id})");
            else
                DvLog.Warn($"flush: restart deadline hit before save completed (content={id}) - restarting anyway");
            StartRecording(module, id);
        }
    }

    private unsafe void StartRecording(ContentsReplayModule* module, uint contentId) {
        // The game shows "Duty record conditions met. Commence the record ready check"
        // and BeginRecording() is a no-op until the ready check ran. ARealmRecorded skips
        // this with an ASM patch; instead of patching code we just set the status bits the
        // ready check would set (bit 4 = record ready checked, bit 2 = can record) - a
        // data-only write, far safer than patching game code.
        var before = module->status;
        module->status |= 0x12;
        ContentsReplayModule.initializeRecording.Original(module);
        module->BeginRecording();
        var header = module->replayHeader;
        header.localCID = 0; // don't bind the replay to our character
        module->replayHeader = header;
        DvLog.Info($"packet replay: recording started for content {contentId} (status 0x{before:X2} -> 0x{module->status:X2}, IsRecording={module->IsRecording})");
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
                // find a non-existing destination (timestamp collisions happen on fast deaths)
                for (var i = 0; File.Exists(dest); i++)
                    dest = Path.Combine(plugin.Config.OutputDirectory,
                        $"Replay_{Path.GetFileNameWithoutExtension(f)}_{File.GetLastWriteTime(f):yyyyMMdd-HHmmss}{(i > 0 ? $"-{i}" : "")}.dat");
                File.Copy(f, dest, overwrite: false);
                DvLog.Info($"DeathViewer: saved packet replay {dest}");
            }
        } catch (Exception e) {
            DvLog.Error(e, "failed to collect replay .dat");
        }
    }

    public void Dispose() {
        try {
            Service.Framework.Update -= OnFrameworkUpdate;
            zoneInHook?.Dispose();
        } catch {
            // ignored
        }
    }
}
