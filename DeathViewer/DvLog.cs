using Serilog.Events;

namespace DeathViewer;

/// <summary>
/// Central logging for DeathViewer. Everything is prefixed [DeathViewer] so it can be
/// grepped in the Dalamud log. Debug/Verbose messages are gated by the DebugLogging
/// config toggle (which also lowers IPluginLog.MinimumLogLevel).
/// </summary>
internal static class DvLog {
    public static bool DebugEnabled => Plugin.Instance?.Config.DebugLogging ?? false;

    public static void ApplyLevel() {
        try {
            Service.PluginLog.MinimumLogLevel = DebugEnabled ? LogEventLevel.Debug : LogEventLevel.Information;
        } catch {
            // ignored
        }
    }

    public static void Info(string msg) => Service.PluginLog.Information($"[DeathViewer] {msg}");

    public static void Warn(string msg) => Service.PluginLog.Warning($"[DeathViewer] {msg}");

    public static void Error(string msg) => Service.PluginLog.Error($"[DeathViewer] {msg}");

    public static void Error(Exception e, string msg) => Service.PluginLog.Error(e, $"[DeathViewer] {msg}");

    public static void Debug(string msg) {
        if (DebugEnabled)
            Service.PluginLog.Debug($"[DeathViewer] {msg}");
    }

    public static void Verbose(string msg) {
        if (DebugEnabled)
            Service.PluginLog.Verbose($"[DeathViewer] {msg}");
    }
}
