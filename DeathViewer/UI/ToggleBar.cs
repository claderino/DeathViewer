using System.Numerics;
using Dalamud.Bindings.ImGui;

namespace DeathViewer.UI;

/// <summary>
/// Small always-available in-game bar with a recording on/off toggle.
/// Dalamud exposes no API to inject into the game's own top server bar, so this
/// draws the plugin's own slim bar (drag it anywhere; position is remembered by ImGui).
/// </summary>
public class ToggleBar {
    private readonly Plugin plugin;

    public ToggleBar(Plugin plugin) {
        this.plugin = plugin;
    }

    public void Draw() {
        if (!plugin.Config.ShowToggleBar)
            return;

        var recording = plugin.Engine.IsRunning;
        ImGui.SetNextWindowSizeConstraints(new Vector2(180, 0), new Vector2(float.MaxValue, float.MaxValue));
        var flags = ImGuiWindowFlags.NoCollapse | ImGuiWindowFlags.AlwaysAutoResize | ImGuiWindowFlags.NoSavedSettings;
        if (!ImGui.Begin($"DeathViewer {(recording ? "● REC" : "○ off")}###deathviewerToggleBar", flags))
            return;

        var color = recording ? new Vector4(0.9f, 0.25f, 0.25f, 1f) : new Vector4(0.5f, 0.5f, 0.55f, 1f);
        ImGui.PushStyleColor(ImGuiCol.Text, color);
        if (ImGui.Button(recording ? "● Recording - click to stop" : "○ Stopped - click to record")) {
            ToggleRecording();
        }

        ImGui.PopStyleColor();
        if (ImGui.IsItemHovered())
            ImGui.SetTooltip(recording
                ? "DeathViewer is recording a rolling buffer. Click to stop."
                : $"Start recording. Buffer: {plugin.Config.BufferSeconds}s. Click to start.");

        if (recording && plugin.Engine.FfmpegPath is { } ff)
            ImGui.TextDisabled($"ffmpeg: {Path.GetFileName(ff)}");
        else if (!recording && plugin.Engine.LastError is { } err)
            ImGui.TextDisabled(err.Length > 60 ? err[..60] + "…" : err);

        ImGui.End();
    }

    public void ToggleRecording() {
        var cfg = plugin.Config;
        if (plugin.Engine.IsRunning) {
            cfg.RecordingEnabled = false;
            cfg.Save();
            plugin.Engine.Stop();
            Service.PluginLog.Information("DeathViewer: recording stopped via toggle bar");
        } else {
            cfg.RecordingEnabled = true;
            cfg.Save();
            _ = plugin.Engine.StartAsync();
            Service.PluginLog.Information("DeathViewer: recording started via toggle bar");
        }
    }
}
