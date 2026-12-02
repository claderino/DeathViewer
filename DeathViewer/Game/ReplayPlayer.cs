using System.Runtime.InteropServices;
using Dalamud.Hooking;
using Hypostasis;
using Hypostasis.Game;
using Hypostasis.Game.Structures;

namespace DeathViewer.Game;

/// <summary>
/// Native playback of ARR-style .dat packet replays, using the game's own
/// ContentsReplayModule (minimal port of ARealmRecorded's ReplayManager path):
/// hook requestPlayback to swap in our file's header, feed data segments from the
/// loaded file via the GetReplayDataSegment hook, and load/unload on the playback
/// begin/end actor-control packet (opcode 931).
/// </summary>
public unsafe class ReplayPlayer : IDisposable {
    private const byte CustomSlot = 100;

    private readonly Plugin plugin;
    private bool initialized;
    private FFXIVReplay* loadedReplay;
    private FFXIVReplay.Header selectedHeader;
    private string? selectedPath;

    private Hook<ContentsReplayModule.RequestPlaybackDelegate>? requestPlaybackHook;
    private Hook<ContentsReplayModule.ReceiveActorControlPacketDelegate>? receiveActorControlHook;
    private Hook<ContentsReplayModule.InitializeRecordingDelegate>? playbackUpdateHook;
    private Hook<ContentsReplayModule.GetReplayDataSegmentDelegate>? getSegmentHook;
    private AsmPatch? segmentRedirectPatch;

    // displaySelectedDutyRecording (call target of "E8 ?? ?? ?? ?? E9 ?? ?? ?? ?? 39 6E 34"),
    // resolved manually because Dalamud's [Signature] does not follow E8 call sites.
    private delegate void DisplaySelectedDutyRecordingDelegate(nint agent);
    private DisplaySelectedDutyRecordingDelegate? displaySelectedDutyRecording;

    // Seek-speed patches (same as ARealmRecorded) - created lazily, a failed scan must never break plugin load.
    private AsmPatch? removeProcessingLimitPatch;
    private AsmPatch? removeProcessingLimitPatch2;
    private AsmPatch? forceFastForwardPatch;

    public ReplayPlayer(Plugin plugin) {
        this.plugin = plugin;
    }

    public bool InPlayback {
        get {
            var module = Common.ContentsReplayModule;
            return module != null && module->InPlayback;
        }
    }

    public void Initialize() {
        if (initialized)
            return;
        try {
            if (!Common.IsValid(Common.ContentsReplayModule)) {
                DvLog.Warn("ContentsReplayModule not valid - .dat playback disabled.");
                return;
            }

            TryHook(ContentsReplayModule.requestPlayback, RequestPlaybackDetour, h => requestPlaybackHook = h);
            TryHook(ContentsReplayModule.receiveActorControlPacket, ReceiveActorControlPacketDetour, h => receiveActorControlHook = h);
            TryHook(ContentsReplayModule.playbackUpdate, PlaybackUpdateDetour, h => playbackUpdateHook = h);

            // Redirect the game's GetReplayDataSegment call to our hook (same trick as ARealmRecorded).
            try {
                var address = Service.SigScanner.ScanModule("48 39 43 38 0F 83 ?? ?? ?? ?? 48 8B 4B 30");
                var functionAddress = ContentsReplayModule.onLogin.Address;
                getSegmentHook = Service.GameInteropProvider.HookFromAddress<ContentsReplayModule.GetReplayDataSegmentDelegate>(functionAddress, GetReplayDataSegmentDetour);
                segmentRedirectPatch = TryPatch(address, [
                    0x48, 0x8B, 0xCB, // mov rcx, rbx
                    0xE8, .. BitConverter.GetBytes((int)(functionAddress - (address + 0x8))), // call onLogin (hooked)
                    0x4C, 0x8B, 0xF0, // mov r14, rax
                    0xEB, 0x3A, // jmp
                    0x90,
                ]);
                getSegmentHook?.Enable();
            } catch (Exception e) {
                DvLog.Warn($"DeathViewer: GetReplayDataSegment redirect unavailable ({e.Message}) - seeking may be slow.");
            }

            removeProcessingLimitPatch = TryPatch("41 FF C7 48 39 43 38", new byte?[] { 0x90, 0x90, 0x90 });
            removeProcessingLimitPatch2 = TryPatch("0F 87 ?? ?? ?? ?? 48 8B 0D ?? ?? ?? ?? 33 F6", new byte?[] { 0x90, 0x90, 0x90, 0x90, 0x90, 0x90 });
            forceFastForwardPatch = TryPatch("0F 83 ?? ?? ?? ?? 41 0F B7 46 02 4D 8D 46 0C", new byte?[] { 0x90, 0x90, 0x90, 0x90, 0x90, 0x90 });

            // Resolve displaySelectedDutyRecording (call target of the E8 pattern).
            try {
                var callSite = Service.SigScanner.ScanModule("E8 ?? ?? ?? ?? E9 ?? ?? ?? ?? 39 6E 34");
                var rel = Marshal.ReadInt32(callSite + 1);
                displaySelectedDutyRecording = Marshal.GetDelegateForFunctionPointer<DisplaySelectedDutyRecordingDelegate>(callSite + 5 + rel);
            } catch (Exception e) {
                DvLog.Warn($"DeathViewer: displaySelectedDutyRecording not resolved ({e.Message}) - playback falls back to direct requestPlayback");
            }

            initialized = true;
            DvLog.Info("native .dat playback ready.");
        } catch (Exception e) {
            DvLog.Error(e, "failed to initialize .dat playback - video recording is unaffected");
        }
    }

    private static void TryHook<T>(GameFunction<T> func, T detour, Action<Hook<T>> assign) where T : Delegate {
        try {
            func.CreateHook(detour);
            var hook = func.Hook;
            if (hook != null) {
                hook.Enable();
                assign(hook);
            }
        } catch (Exception e) {
            DvLog.Warn($"DeathViewer: hook failed for {func.Signature}: {e.Message}");
        }
    }

    private static AsmPatch? TryPatch(string sig, byte?[] bytes) => Patches.TryPatch(sig, bytes);

    private static AsmPatch? TryPatch(nint address, byte?[] bytes) => Patches.TryPatch(address, bytes);

    private DateTime lastPlayRequest = DateTime.MinValue;

    /// <summary>
    /// Plays a .dat in a SEPARATE game client: copies the file into the game's replay folder
    /// as slot 0 for the current character (backing up any existing slot file) and launches a
    /// second ffxiv_dx11.exe. The replay then appears in that client's Main Menu -> Duty Replay
    /// list and plays natively there - the main client (even inside the duty) is untouched.
    /// </summary>
    public bool PlayInSeparateClient(string path) {
        try {
            if (!File.Exists(path)) {
                Service.ChatGui.PrintError($"[DeathViewer] File not found: {path}");
                return false;
            }

            var cid = Service.PlayerState.ContentId;
            var folder = ArrRecorder.ReplayFolder;
            Directory.CreateDirectory(folder);
            var slotPath = Path.Combine(folder, $"FFXIV_{cid:X16}_000.dat");
            if (File.Exists(slotPath))
                File.Copy(slotPath, slotPath + ".DeathViewerBak", overwrite: true);
            File.Copy(path, slotPath, overwrite: true);
            DvLog.Info($"staged {path} as replay slot file {slotPath}");

            var exe = System.Diagnostics.Process.GetCurrentProcess().MainModule?.FileName;
            if (string.IsNullOrEmpty(exe) || !exe.EndsWith("ffxiv_dx11.exe", StringComparison.OrdinalIgnoreCase)) {
                Service.ChatGui.PrintError($"[DeathViewer] Could not locate ffxiv_dx11.exe (got '{exe}') - launch the second client manually; the replay is staged as slot 1.");
                return false;
            }

            var gameDir = Path.GetDirectoryName(exe)!;
            // ffxiv_dx11.exe refuses direct launches ("launch using the ffxivboot.exe file") -
            // prefer <root>\boot\ffxivboot.exe (boot/ is a SIBLING of game/, not inside it),
            // otherwise reuse the current process's own command line (session ticket).
            var bootExe = Path.GetFullPath(Path.Combine(gameDir, "..", "boot", "ffxivboot.exe"));
            if (File.Exists(bootExe)) {
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(bootExe) {
                    UseShellExecute = true,
                    WorkingDirectory = Path.GetDirectoryName(bootExe),
                });
                DvLog.Info($"launched second client via {bootExe}");
            } else {
                var args = string.Join(" ", Environment.GetCommandLineArgs().Skip(1)
                    .Select(a => a.Contains(' ') ? $"\"{a}\"" : a));
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(exe, args) {
                    UseShellExecute = true,
                    WorkingDirectory = gameDir,
                });
                DvLog.Info($"launched second client via {exe} with the current session args");
            }

            Service.ChatGui.Print("[DeathViewer] Second game client launched with the replay staged as slot 1 - log in there and open Main Menu -> Duty Replay. (Your current slot-1 replay was backed up to .DeathViewerBak)");
            return true;
        } catch (Exception e) {
            DvLog.Error(e, "PlayInSeparateClient failed");
            Service.ChatGui.PrintError($"[DeathViewer] Failed to launch second client: {e.Message}");
            return false;
        }
    }

    /// <summary>
    /// Force-opens the ContentsReplaySetting addon (creating its agent) and hides it again.
    /// After this, FindAgentInterface("ContentsReplaySetting") resolves for the session.
    /// </summary>
    private static unsafe nint EnsureReplayAgent() {
        try {
            var module = FFXIVClientStructs.FFXIV.Client.UI.RaptureAtkModule.Instance();
            if (module == null) {
                DvLog.Warn("playback: RaptureAtkModule instance is null");
                return 0;
            }

            // Open by internal addon name (the Addon sheet's Text is not the internal name).
            module->OpenAddonByAgent("ContentsReplaySetting", null, 0, null, null, 0, 0);
            var agent = Service.GameGui.FindAgentInterface("ContentsReplaySetting").Address;
            DvLog.Info($"playback: force-opened the replay menu by name -> agent=0x{agent:X}");

            // hide the menu again - the agent stays registered
            var addon = Service.GameGui.GetAddonByName("ContentsReplaySetting");
            if (addon.Address != 0)
                ((FFXIVClientStructs.FFXIV.Component.GUI.AtkUnitBase*)addon.Address)->Hide(true, true, 0);
            return agent;
        } catch (Exception e) {
            DvLog.Warn($"EnsureReplayAgent failed: {e.Message}");
            return 0;
        }
    }

    private static unsafe bool[] ClearConditions(byte[] flags) {
        var saved = new bool[flags.Length];
        var cond = Service.Condition.Address;
        if (cond == 0)
            return saved;
        for (var i = 0; i < flags.Length; i++) {
            var p = (bool*)(cond + flags[i]);
            saved[i] = *p;
            *p = false;
        }

        return saved;
    }

    private static unsafe void RestoreConditions(byte[] flags, bool[] saved) {
        var cond = Service.Condition.Address;
        if (cond == 0)
            return;
        for (var i = 0; i < flags.Length; i++)
            *(bool*)(cond + flags[i]) = saved[i];
    }

    /// <summary>Starts playback of the given .dat file through the game's replay system.</summary>
    public bool Play(string path) {
        try {
            if (!initialized) {
                Service.ChatGui.PrintError("[DeathViewer] Native playback is unavailable (ARealmRecorded is driving replays) - use 'Copy to ARR' and play it there.");
                return false;
            }

            // Debounce: repeated clicks within 2s do nothing (the game needs a moment to enter playback).
            if ((DateTime.UtcNow - lastPlayRequest).TotalSeconds < 2)
                return false;
            lastPlayRequest = DateTime.UtcNow;

            var module = Common.ContentsReplayModule;
            if (module == null)
                return false;
            var replay = ReadReplay(path);
            if (replay == null) {
                Service.ChatGui.PrintError($"[DeathViewer] Could not read replay file: {path}");
                return false;
            }

            UnloadReplay();
            loadedReplay = replay;
            selectedPath = path;
            selectedHeader = replay->header;
            selectedHeader.localCID = Service.PlayerState.ContentId; // game requires it to match
            SetSavedReplayCids(module, Service.PlayerState.ContentId);

            DvLog.Info($"playback: header IsValid={replay->header.IsValid} IsPlayable={replay->header.IsPlayable} fmtVer={replay->header.replayFormatVersion} gameBuild(hdr)={replay->header.gameBuildNumber} gameBuild(module)={module->gameBuildNumber} contentID={replay->header.contentID} moduleLocalCID={module->localCID} playerCID={Service.PlayerState.ContentId}");

            // Workaround for in-instance playback: the game refuses requestPlayback while
            // duty-bound condition flags are set. Clear them just for the request - if the
            // replay starts, the game re-zones us into the replay instance itself; if it
            // doesn't, restore the flags so nothing is left cleared.
            var condFlags = new byte[] { 25, 31, 32, 34, 35, 56, 58 }; // Occupied, OccupiedInEvent, OccupiedInQuestEvent, BoundByDuty, OccupiedInCutSceneEvent, BoundByDuty56, WatchingCutscene
            var savedFlags = ClearConditions(condFlags);

            // ARR-style: drive the vanilla ContentsReplaySetting menu agent. Calling
            // requestPlayback directly is refused by the game (returns false) unless the
            // menu state is set up - the agent path runs the game's own flow.
            var started = false;
            try {
                // FindAgentInterface by addon name works even when the addon isn't visible
                // (GetAddonByName returns 0 until the menu has been opened once). If the
                // agent still doesn't exist, force-open the replay menu once (which creates
                // the addon + agent) and hide it again right after.
                var agent = displaySelectedDutyRecording != null
                    ? Service.GameGui.FindAgentInterface("ContentsReplaySetting").Address
                    : 0;
                if (agent == 0)
                    agent = EnsureReplayAgent();
                DvLog.Info($"playback: delegate={(displaySelectedDutyRecording != null)} agent=0x{agent:X}");
                if (agent == 0)
                    Service.ChatGui.PrintError("[DeathViewer] The game's replay-menu agent doesn't exist yet - open Main Menu -> Duty Replay once this session (or use 'Play .dat in 2nd client'), then click Play again.");
                if (agent != 0) {
                    var prevHeader = module->savedReplayHeaders[0];
                    module->savedReplayHeaders[0] = selectedHeader;
                    *(byte*)(agent + 0x2C) = 0;  // selected slot
                    *(byte*)(agent + 0x2A) = 1;  // menu state flag
                    displaySelectedDutyRecording!(agent);
                    module->savedReplayHeaders[0] = prevHeader;
                    *(byte*)(agent + 0x2C) = CustomSlot;
                    started = true;
                }
            } catch (Exception e) {
                DvLog.Warn($"agent playback path failed ({e.Message}), falling back to direct requestPlayback");
            }

            if (!started) {
                // last-ditch same-client attempt: the game may refuse when no replay slot is
                // selected in the module - select slot 0 before invoking.
                DvLog.Info($"playback: fallback direct invoke (currentReplaySlot={module->currentReplaySlot})");
                module->currentReplaySlot = 0;
                ContentsReplayModule.requestPlayback.Invoke(module, CustomSlot);
            }

            // If the game still refuses requestPlayback (menu/agent gate), try driving
            // beginPlayback directly - our 931/segment hooks handle the actual playback.
            if (!module->InPlayback) {
                try {
                    DvLog.Info("playback: requestPlayback refused - trying direct beginPlayback");
                    ContentsReplayModule.beginPlayback.Invoke(module, true);
                    DvLog.Info($"playback: after direct beginPlayback, InPlayback={module->InPlayback}");
                } catch (Exception e) {
                    DvLog.Warn($"direct beginPlayback failed: {e.Message}");
                }
            }

            if (!module->InPlayback)
                RestoreConditions(condFlags, savedFlags); // refused - put the flags back

            DvLog.Info($"DeathViewer: playback requested for {path} (InPlayback={module->InPlayback})");
            if (!module->InPlayback)
                Service.ChatGui.PrintError("[DeathViewer] The game refused playback - make sure you are not inside the duty (replays start from the overworld/inn), then click Play .dat again.");
            return true;
        } catch (Exception e) {
            DvLog.Error(e, "failed to start playback");
            return false;
        }
    }

    private Bool RequestPlaybackDetour(ContentsReplayModule* module, byte slot) {
        var customSlot = slot == CustomSlot;
        FFXIVReplay.Header prevHeader = new();
        if (customSlot) {
            slot = 0;
            prevHeader = module->savedReplayHeaders[0];
            module->savedReplayHeaders[0] = selectedHeader;
        }

        var ret = ContentsReplayModule.requestPlayback.Original(module, slot);

        if (customSlot) {
            module->savedReplayHeaders[0] = prevHeader;
            DvLog.Info($"requestPlayback(original, slot 0) returned {ret}, InPlayback={module->InPlayback}, swappedHeader WasValid={selectedHeader.IsValid} WasPlayable={selectedHeader.IsPlayable}");
        }

        return ret;
    }

    private void ReceiveActorControlPacketDetour(ContentsReplayModule* module, uint gameObjectId, nint packet) {
        ContentsReplayModule.receiveActorControlPacket.Original(module, gameObjectId, packet);
        try {
            if (*(ushort*)packet != 931)
                return;
            if (*(Bool*)(packet + 4))
                LoadReplay(selectedPath ?? Path.Combine(ArrRecorder.ReplayFolder, $"FFXIV_{Service.PlayerState.ContentId:X16}_{module->currentReplaySlot:D3}.dat"));
            else
                UnloadReplay();
        } catch (Exception e) {
            DvLog.Error(e, "error in ReceiveActorControlPacket detour");
        }
    }

    private void PlaybackUpdateDetour(ContentsReplayModule* module) {
        getSegmentHook?.Enable();
        ContentsReplayModule.playbackUpdate.Original(module);
        getSegmentHook?.Disable();

        if (!module->InPlayback || loadedReplay == null)
            return;

        // Same fixes ARealmRecorded applies during playback: clear the "occupied in
        // cutscene" condition (blocks the replay from starting) and normalize the first
        // chapter type (dungeons drop the barrier as chapter type 5, trials as 1).
        try {
            var cond = Service.Condition.Address;
            if (cond != 0)
                *(bool*)(cond + (int)Dalamud.Game.ClientState.Conditions.ConditionFlag.OccupiedInCutSceneEvent) = false;
        } catch { }

        if (module->chapters.length > 0 && module->chapters[0] != null && module->chapters[0]->type == 1)
            module->chapters[0]->type = 5;

        module->dataLoadType = 0;
        module->dataOffset = 0;
    }

    private FFXIVReplay.DataSegment* GetReplayDataSegmentDetour(ContentsReplayModule* module) {
        if (loadedReplay == null)
            return null;

        // Keep seeking snappy (same patches as ARealmRecorded).
        if (module->seekDelta >= 100)
            removeProcessingLimitPatch2?.Disable();
        else
            removeProcessingLimitPatch2?.Enable();

        return loadedReplay->GetDataSegment((uint)module->overallDataOffset);
    }

    private bool LoadReplay(string path) {
        var replay = ReadReplay(path);
        if (replay == null)
            return false;
        UnloadReplay();
        loadedReplay = replay;
        var module = Common.ContentsReplayModule;
        if (module != null) {
            module->replayHeader = replay->header;
            module->chapters = replay->chapters;
            module->dataLoadType = 0;
        }

        return true;
    }

    private void UnloadReplay() {
        if (loadedReplay == null)
            return;
        Marshal.FreeHGlobal((nint)loadedReplay);
        loadedReplay = null;
        selectedPath = null;
    }

    private static void SetSavedReplayCids(ContentsReplayModule* module, ulong cid) {
        if (module->savedReplayHeaders == null)
            return;
        for (var i = 0; i < 3; i++) {
            var header = module->savedReplayHeaders[i];
            if (!header.IsValid)
                continue;
            header.localCID = cid;
            module->savedReplayHeaders[i] = header;
        }
    }

    private static FFXIVReplay* ReadReplay(string path) {
        try {
            using var fs = File.OpenRead(path);
            var ptr = Marshal.AllocHGlobal((int)fs.Length);
            _ = fs.Read(new Span<byte>((void*)ptr, (int)fs.Length));
            return (FFXIVReplay*)ptr;
        } catch (Exception e) {
            DvLog.Error(e, $"DeathViewer: failed to read replay {path}");
            return null;
        }
    }

    public void Dispose() {
        try {
            requestPlaybackHook?.Dispose();
            receiveActorControlHook?.Dispose();
            playbackUpdateHook?.Dispose();
            getSegmentHook?.Dispose();
            segmentRedirectPatch?.Dispose();
            removeProcessingLimitPatch?.Dispose();
            removeProcessingLimitPatch2?.Dispose();
            forceFastForwardPatch?.Dispose();
            UnloadReplay();
        } catch {
            // ignored
        }
    }
}
