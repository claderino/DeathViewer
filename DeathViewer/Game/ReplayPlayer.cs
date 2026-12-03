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
            // Also a code patch - skipped in safe mode (playback still works, seeking is just slower).
            try {
                if (Plugin.Instance?.Config.SafeMode == true)
                    throw new Exception("safe mode: segment redirect patch disabled");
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

            // Code patches are the main crash risk on a game build change (CFG enabled) - skip in safe mode.
            if (Plugin.Instance?.Config.SafeMode == true)
                DvLog.Info("safe mode: code patches disabled");
            else {
            removeProcessingLimitPatch = TryPatch("41 FF C7 48 39 43 38", new byte?[] { 0x90, 0x90, 0x90 });
            removeProcessingLimitPatch2 = TryPatch("0F 87 ?? ?? ?? ?? 48 8B 0D ?? ?? ?? ?? 33 F6", new byte?[] { 0x90, 0x90, 0x90, 0x90, 0x90, 0x90 });
            forceFastForwardPatch = TryPatch("0F 83 ?? ?? ?? ?? 41 0F B7 46 02 4D 8D 46 0C", new byte?[] { 0x90, 0x90, 0x90, 0x90, 0x90, 0x90 });
            }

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

    // Slot-file staging: the game's dataLoadType=7 load (header+chapters) reads the .dat
    // from the replay folder slot file, NOT from memory - so for native playback we must
    // stage our file as slot 000 (backing up the existing one) and restore it afterwards.
    private string? stagedSlotPath;
    private string? stagedSlotBackup;

    private void StageSlotFile(string path) {
        try {
            var folder = ArrRecorder.ReplayFolder;
            Directory.CreateDirectory(folder);
            var slot = Path.Combine(folder, $"FFXIV_{Service.PlayerState.ContentId:X16}_000.dat");
            if (File.Exists(slot)) {
                stagedSlotBackup = slot + ".DeathViewerBak";
                File.Copy(slot, stagedSlotBackup, overwrite: true);
            }
            File.Copy(path, slot, overwrite: true);
            stagedSlotPath = slot;
            DvLog.Info($"playback: staged {Path.GetFileName(path)} as slot file {slot}");
        } catch (Exception e) {
            DvLog.Warn($"playback: slot staging failed: {e.Message}");
        }
    }

    public void RestoreSlotFile() {
        try {
            if (stagedSlotPath != null && stagedSlotBackup != null && File.Exists(stagedSlotBackup)) {
                File.Copy(stagedSlotBackup, stagedSlotPath, overwrite: true);
                DvLog.Info("playback: restored original slot file");
            }
        } catch (Exception e) {
            DvLog.Warn($"playback: slot restore failed: {e.Message}");
        }
        stagedSlotPath = null;
        stagedSlotBackup = null;
    }

    // Raw function pointers into ffxiv_dx11.exe for gate instrumentation (build 14363655,
    // RVAs from Ghidra decomp of requestPlayback @ 0x849E80 / inner begin @ 0x8497a0).
    private static nint ImageBase => System.Diagnostics.Process.GetCurrentProcess().MainModule!.BaseAddress;
    private delegate nint ContentLookupDelegate(nint globalPlus, nint sheet, uint key); // 0x5F54B0
    private delegate nint ContentRowLookupDelegate(uint contentId);                       // 0x83C820
    private delegate nint GetUiModuleDelegate();                                          // 0xB7A9B0
    private delegate byte UiIdleDelegate(nint ui);                                        // 0xB86BB0
    private delegate int CurrentBuildDelegate(nint module);                               // 0x850460
    private delegate void BeginPlaybackDelegate(nint module, byte param2);                // 0x84E570
    private delegate void OpenReplayUiDelegate(nint a, nint b, nint c, nint d, nint e);   // 0xB367D0
    private delegate void AgentCallDelegate(nint agentTable, int agentId, int arg);       // 0xE17280

    /// <summary>
    /// Drives the success path of requestPlayback directly, skipping its guard gates:
    /// beginPlayback (0x84E570) only requires controls bit1 set and status bit4 clear;
    /// it then sets the in-playback bit, arms the segment reader and sets dataLoadType=7.
    /// We call it with param2=1 because param2=0 takes an early-return path.
    /// </summary>
    private unsafe bool PlayDirect() {
        var module = Common.ContentsReplayModule;
        if (module == null)
            return false;
        try {
            var modulePtr = (nint)module;
            module->status &= 0xFB;        // clear "saving packets"
            module->dataLoadType = 0;
            module->playbackControls = (byte)((module->playbackControls & ~1) | 1); // waiting-to-enter
            module->currentReplaySlot = 0;
            var begin = Marshal.GetDelegateForFunctionPointer<BeginPlaybackDelegate>(ImageBase + 0x84E570);
            begin(modulePtr, 1);
            // parity with requestPlayback's success path (exe+0x849E80): notify the
            // replay-menu agent (0x56) and open the replay UI before the update loop runs
            var agentCall = Marshal.GetDelegateForFunctionPointer<AgentCallDelegate>(ImageBase + 0xE17280);
            agentCall(ImageBase + 0x2AFD8F0, 0x56, 1);
            var openUi = Marshal.GetDelegateForFunctionPointer<OpenReplayUiDelegate>(ImageBase + 0xB367D0);
            openUi(0x7bc, 0, 0, 0, 0);
            // beginPlayback only arms the reader (dataLoadType=7); the actual header/chapters
            // must be in the module or playbackUpdate derefs empty buffers and crashes
            // (observed: C0000005 at playbackUpdate+0xA5A via our detour)
            if (module->InPlayback && selectedPath != null)
                LoadReplay(selectedPath);
            DvLog.Info($"playback: DIRECT beginPlayback done, controls=0x{module->playbackControls:X2} InPlayback={module->InPlayback} replayLoaded={loadedReplay != null}");
            return module->InPlayback;
        } catch (Exception e) {
            DvLog.Warn($"playback: direct beginPlayback failed: {e.Message}");
            return false;
        }
    }

    private static string GateReport(nint modulePtr, ushort territory, ushort contentId) {
        try {
            // DAT_14290de90 holds the ContentsReplayModule heap pointer (== module param);
            // the lookup arg is *(module + 0x2b40). Heap pointers are valid - only reject
            // null/unaligned/absurd values (a bad deref here crashes the game with C0000005
            // inside ExdModule.GetRowBySheetIndexAndRowId).
            bool Sane(nint p) => p > 0x10000 && p < 0x0000_7FFF_FFFF_FFFFL;
            // Safe struct reads first (always safe):
            var m0 = (ContentsReplayModule*)modulePtr;
            var fields = $"controls=0x{m0->playbackControls:X2} dataLoadType={m0->dataLoadType} status=0x{m0->status:X2}";
            // Raw calls into game functions can native-crash on a wrong pointer - only in debug mode:
            if (Plugin.Instance?.Config.DebugLogging != true)
                return fields + " (raw gate calls skipped; enable debug logging for them)";
            if (!Sane(modulePtr))
                return "gate report unavailable: bad module pointer";
            var globalPlus = Marshal.ReadIntPtr(modulePtr + 0x2b40);
            if (!Sane(globalPlus))
                return $"gate report unavailable: module+0x2b40 -> 0x{globalPlus:X} not sane";
            var cl = Marshal.GetDelegateForFunctionPointer<ContentLookupDelegate>(ImageBase + 0x5F54B0);
            string LookupDesc(uint key) {
                var r = cl(globalPlus, 0x5e, key);
                if (r == 0)
                    return $"key {key}: null";
                var inner = Marshal.ReadIntPtr(r);
                if (!Sane(inner))
                    return $"key {key}: entry 0x{r:X} *unreadable";
                if (inner == 0)
                    return $"key {key}: *null";
                return $"key {key}: entry 0x{inner:X} byte@+0x31={Marshal.ReadByte(inner + 0x31)}";
            }
            var cr = Marshal.GetDelegateForFunctionPointer<ContentRowLookupDelegate>(ImageBase + 0x83C820);
            var ce = cr(contentId);
            var contentDesc = ce == 0 ? $"content {contentId}: null"
                : !Sane(ce) ? $"content {contentId}: entry 0x{ce:X} unreadable"
                : $"content {contentId}: entry 0x{ce:X} byte@+0x7c={Marshal.ReadByte(ce + 0x7c)}";
            var ui = Marshal.GetDelegateForFunctionPointer<GetUiModuleDelegate>(ImageBase + 0xB7A9B0)();
            var idle = Marshal.GetDelegateForFunctionPointer<UiIdleDelegate>(ImageBase + 0xB86BB0)(ui);
            var build = Marshal.GetDelegateForFunctionPointer<CurrentBuildDelegate>(ImageBase + 0x850460)(modulePtr);
            return fields + $" | {LookupDesc(territory)} | {LookupDesc(contentId)} | {contentDesc} | uiIdle={idle} currentBuild={build}";
        } catch (Exception e) {
            return $"gate report failed: {e.Message}";
        }
    }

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
            // Direct ffxiv_dx11.exe launches hit the boot check ("launch using ffxivboot.exe"),
            // but the game's config reader (exe+0xB9A60) honors SkipBootupVercheck in
            // ffxiv.cfg, which skips exactly that check. The running client already read its
            // config, so we can safely add the key just for the new process and restore the
            // file right after.
            var args = string.Join(" ", Environment.GetCommandLineArgs().Skip(1)
                .Select(a => a.Contains(' ') ? $"\"{a}\"" : a));
            var cfgPath = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
                "My Games", "FINAL FANTASY XIV - A Realm Reborn", "ffxiv.cfg");
            string? cfgBackup = null;
            try {
                if (File.Exists(cfgPath)) {
                    cfgBackup = File.ReadAllText(cfgPath);
                    if (!cfgBackup.Contains("SkipBootupVercheck"))
                        File.WriteAllText(cfgPath, cfgBackup + "\nSkipBootupVercheck = 1\n");
                }
            } catch (Exception e) {
                DvLog.Warn($"could not set SkipBootupVercheck in ffxiv.cfg: {e.Message}");
            }
            try {
                var psi = new System.Diagnostics.ProcessStartInfo(exe, args) {
                    UseShellExecute = true,
                    WorkingDirectory = gameDir,
                };
                System.Diagnostics.Process.Start(psi);
                DvLog.Info($"launched second client via {exe} args='{args}' (SkipBootupVercheck=1)");
            } finally {
                try {
                    if (cfgBackup != null)
                        File.WriteAllText(cfgPath, cfgBackup);
                } catch { }
            }

            Service.ChatGui.Print("[DeathViewer] Second game client launched with the replay staged as slot 1 - log in there and open Main Menu -> Duty Replay. (Your current slot-1 replay was backed up to .DeathViewerBak)");
            return true;
        } catch (Exception e) {
            DvLog.Error(e, "PlayInSeparateClient failed");
            Service.ChatGui.PrintError($"[DeathViewer] Failed to launch second client: {e.Message}");
            return false;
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
            if (Service.Condition[Dalamud.Game.ClientState.Conditions.ConditionFlag.BoundByDuty]) {
                Service.ChatGui.PrintError("[DeathViewer] Native replay playback must be started OUTSIDE the duty (it zones you into the replay instance). While inside, use the 👁 View button for the standalone viewer instead.");
                return false;
            }
            var replay = ReadReplay(path);
            if (replay == null) {
                Service.ChatGui.PrintError($"[DeathViewer] Could not read replay file: {path}");
                return false;
            }

            // The game loads header/chapters from the on-disk slot file during playback
            // (dataLoadType=7) - stage our file as slot 000 so it reads THIS replay.
            StageSlotFile(path);
            weInitiated = true;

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

            // Force the gates requestPlayback checks (from Ghidra decomp of the game binary:
            // requestPlayback @ 0x849E80, inner begin @ 0x8497a0):
            //   status&4==0 (not saving packets - this is what blocks while recording),
            //   playbackControls&7==0, dataLoadType==0, the content lookup keyed by
            //   initZonePacket.territoryType (0x5D2) must resolve, the replay-menu agent
            //   (0x56) must exist (the first call auto-creates it, so invoke twice), and
            //   savedReplayHeaders[slot] must be version 5, info&1, localCID == ours.
            var cfc = Service.DataManager.GetExcelSheet<Lumina.Excel.Sheets.ContentFinderCondition>().GetRowOrDefault(selectedHeader.contentID);
            var territoryId = cfc?.TerritoryType.RowId ?? 0;

            var savedStatus = module->status;
            var savedControls = module->playbackControls;
            var savedTerritory = module->initZonePacket.territoryType;
            var savedCfc = module->initZonePacket.contentFinderCondition;
            var savedLoadType = module->dataLoadType;
            var prevHeader = module->savedReplayHeaders[0];

            try {
            module->status &= 0xFB;           // clear "saving packets" bit
            module->playbackControls &= 0xF8; // clear low 3 bits
            if (territoryId != 0)
                module->initZonePacket.territoryType = (ushort)territoryId;
            module->initZonePacket.contentFinderCondition = selectedHeader.contentID;
            module->dataLoadType = 0;
            selectedHeader.info |= 1; // "up to date" bit required by the inner begin
            selectedHeader.localCID = Service.PlayerState.ContentId;
            module->savedReplayHeaders[0] = selectedHeader;

            DvLog.Info($"playback: forced invoke (territory={territoryId}, content={selectedHeader.contentID}, status was 0x{savedStatus:X2})");
            DvLog.Info($"playback: gates: {GateReport((nint)module, module->initZonePacket.territoryType, selectedHeader.contentID)}");
            var ret = ContentsReplayModule.requestPlayback.Invoke(module, 0);
            DvLog.Info($"playback: requestPlayback pass 1 -> {ret}, InPlayback={module->InPlayback}");
            if (!ret)
                ret = ContentsReplayModule.requestPlayback.Invoke(module, 0); // pass 2: agent 0x56 now exists
            DvLog.Info($"playback: requestPlayback pass 2 -> {ret}, InPlayback={module->InPlayback}");

            // Adaptive retry: if the outer content lookup is keyed by the content id rather
            // than the territory (sheet 0x5e), point the initZonePacket key at the content id.
            if (!ret && territoryId != 0 && selectedHeader.contentID != territoryId) {
                module->initZonePacket.territoryType = selectedHeader.contentID;
                DvLog.Info($"playback: gates with content-as-key: {GateReport((nint)module, selectedHeader.contentID, selectedHeader.contentID)}");
                ret = ContentsReplayModule.requestPlayback.Invoke(module, 0);
                DvLog.Info($"playback: requestPlayback pass 3 (content-as-key) -> {ret}, InPlayback={module->InPlayback}");
                if (!ret)
                    module->initZonePacket.territoryType = (ushort)territoryId;
            }

            // Maximal pass: also zero the uiIdle blocker fields (ui module +0x3f78/+0x3f88/+0x4508
            // and global DAT_1428c66b8, per the decompiled uiIdle @ 0xB86BB0) and clear ALL
            // playbackControls bits for the duration of the call. Everything is restored after.
            if (!ret) {
                nint ui = 0;
                nint[] savedUi = { 0, 0, 0 };
                nint savedGlobal = 0;
                byte savedControlsAll = 0;
                try {
                    ui = Marshal.GetDelegateForFunctionPointer<GetUiModuleDelegate>(ImageBase + 0xB7A9B0)();
                    if (ui != 0) {
                        savedUi[0] = Marshal.ReadIntPtr(ui + 0x3f78);
                        savedUi[1] = Marshal.ReadIntPtr(ui + 0x3f88);
                        savedUi[2] = Marshal.ReadIntPtr(ui + 0x4508);
                        Marshal.WriteIntPtr(ui + 0x3f78, 0);
                        Marshal.WriteIntPtr(ui + 0x3f88, 0);
                        Marshal.WriteIntPtr(ui + 0x4508, 0);
                    }
                    var g = ImageBase + 0x28c66b8;
                    savedGlobal = Marshal.ReadIntPtr(g);
                    Marshal.WriteIntPtr(g, 0);
                    savedControlsAll = module->playbackControls;
                    module->playbackControls = 0;
                    if (selectedHeader.contentID != territoryId)
                        module->initZonePacket.territoryType = selectedHeader.contentID;
                    DvLog.Info($"playback: gates maximal: {GateReport((nint)module, module->initZonePacket.territoryType, selectedHeader.contentID)}");
                    ret = ContentsReplayModule.requestPlayback.Invoke(module, 0);
                    DvLog.Info($"playback: requestPlayback pass 4 (maximal) -> {ret}, InPlayback={module->InPlayback}");
                } catch (Exception e) {
                    DvLog.Warn($"playback: maximal pass failed: {e.Message}");
                } finally {
                    try {
                        if (ui != 0) {
                            Marshal.WriteIntPtr(ui + 0x3f78, savedUi[0]);
                            Marshal.WriteIntPtr(ui + 0x3f88, savedUi[1]);
                            Marshal.WriteIntPtr(ui + 0x4508, savedUi[2]);
                        }
                        Marshal.WriteIntPtr(ImageBase + 0x28c66b8, savedGlobal);
                        module->playbackControls = savedControlsAll;
                        if (!ret && selectedHeader.contentID != territoryId)
                            module->initZonePacket.territoryType = (ushort)territoryId;
                    } catch { }
                }
            }

            // Final fallback: drive beginPlayback directly, skipping requestPlayback's gates
            // (the header is already swapped into slot 0 at this point).
            if (!module->InPlayback)
                PlayDirect();
            } finally {
                // ALWAYS restore the module fields + condition flags if playback did not
                // start - including on exception, otherwise we leave the game's replay
                // module in a corrupted state (source of later crashes).
                if (!module->InPlayback) {
                    module->savedReplayHeaders[0] = prevHeader;
                    module->status = savedStatus;
                    module->playbackControls = savedControls;
                    module->initZonePacket.territoryType = savedTerritory;
                    module->initZonePacket.contentFinderCondition = savedCfc;
                    module->dataLoadType = savedLoadType;
                    RestoreConditions(condFlags, savedFlags);
                    RestoreSlotFile();
                }
            }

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

    // True while a playback WE started via Play() is active - the 931 detour only
    // swaps the in-memory replay then, so vanilla menu playback is untouched.
    private bool weInitiated;

    private void ReceiveActorControlPacketDetour(ContentsReplayModule* module, uint gameObjectId, nint packet) {
        ContentsReplayModule.receiveActorControlPacket.Original(module, gameObjectId, packet);
        try {
            if (!weInitiated || *(ushort*)packet != 931)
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

        if (weInitiated && !module->InPlayback)
            weInitiated = false; // playback ended - stop swapping replays in the 931 detour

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

        // NOTE: do NOT reset dataLoadType/dataOffset here. The game's own
        // receiveActorControlPacket (931) / writePacket drive dataLoadType 0->7->...
        // to load the staged slot file from disk; zeroing it every frame starves
        // that state machine and the replay hangs on the loading screen.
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
            var replay = (FFXIVReplay*)ptr;
            // Clamp the header's replayLength to the bytes actually present: a truncated
            // file (flushed mid-duty) would otherwise make GetDataSegment read past the buffer.
            if (replay->header.IsValid) {
                var dataLen = (int)fs.Length - 0x36C;
                if (replay->header.replayLength > dataLen)
                    replay->header.replayLength = Math.Max(0, dataLen);
            }
            return replay;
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
