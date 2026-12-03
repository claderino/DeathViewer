using Dalamud.Configuration;
using Dalamud.Game.Text;

namespace DeathViewer;

public enum AnnounceScope {
    Self,
    Party,
    All,
}

public enum CaptureSourceMode {
    MirrorWindow, // MoK-style clean mirror window (game backbuffer without overlays) - default
    GameWindow,
    PickedWindow,
    Display,
}

[Serializable]
public class Configuration : IPluginConfiguration {
    public int Version { get; set; } = 1;

    // --- Recording ---
    public bool RecordingEnabled { get; set; } = true;
    public int BufferSeconds { get; set; } = 30;
    public int PostDeathSeconds { get; set; } = 1; // keep recording this long after the death before cutting the video
    public int Fps { get; set; } = 30;
    public int Crf { get; set; } = 23;
    public int ScalePercent { get; set; } = 100;
    public CaptureSourceMode CaptureSource { get; set; } = CaptureSourceMode.MirrorWindow;
    public bool MirrorStartMinimized { get; set; } = true;
    public string OutputDirectory { get; set; } =
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "DeathViewer");
    public string FfmpegPath { get; set; } = string.Empty;
    public bool AutoDownloadFfmpeg { get; set; } = true;
    public int KeepRecordingsDays { get; set; } = 0; // 0 = keep forever

    // --- Chat announcements ---
    public bool AnnounceInChat { get; set; } = true;
    public XivChatType ChatType { get; set; } = XivChatType.Notice;
    public AnnounceScope AnnounceFor { get; set; } = AnnounceScope.All;
    public bool RequireDeathRecap { get; set; } = false;

    // --- Replay ---
    public int KeepDeaths { get; set; } = 25;

    // --- Toggle bar ---
    public bool ShowDtrToggle { get; set; } = true;

    // --- Packet replay (.dat, ARealmRecorded-style) ---
    public bool RecordPacketReplay { get; set; } = true;
    public bool SkipPacketReplayIfArrLoaded { get; set; } = true;

    // --- Logging ---
    public bool DebugLogging { get; set; } = false;

    /// <summary>When on, no code patches are applied (segment redirect / seek-limit NOPs) and no raw
    /// game-function calls are made - safest against crashes on game build changes, at the cost of slower seeking.</summary>
    public bool SafeMode { get; set; } = false;

    public void Save() => Service.PluginInterface.SavePluginConfig(this);
}
