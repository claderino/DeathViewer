using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Windowing;
using DeathViewer.Game;

namespace DeathViewer.UI;

/// <summary>
/// Lightweight standalone .dat viewer: parses the replay file ourselves and renders a
/// top-down view of the fight (players/enemies, deaths) on an ImGui canvas. Runs entirely
/// inside the plugin - no login, no zone change, works while inside a live duty.
/// </summary>
public class DatViewerWindow : Window {
    private readonly Plugin plugin;
    private DatReplay? replay;
    private float scrubMs;
    private bool playing;
    private float speed = 1f;

    public DatViewerWindow(Plugin plugin) : base("DeathViewer .dat replay###deathviewerDatViewer") {
        this.plugin = plugin;
        SizeConstraints = new WindowSizeConstraints {
            MinimumSize = new Vector2(560, 420),
            MaximumSize = new Vector2(float.MaxValue, float.MaxValue),
        };
    }

    public void Open(string path) {
        replay = DatReplay.Load(path);
        scrubMs = 0;
        playing = replay != null;
        IsOpen = true;
        if (replay == null)
            Service.ChatGui.PrintError($"[DeathViewer] Could not parse {path}");
    }

    public override void Draw() {
        if (replay == null) {
            ImGui.TextDisabled("No .dat loaded. Use the 👁 View button on a .dat in the Recordings window.");
            return;
        }

        ImGui.Text($"{Path.GetFileName(replay.Path)}  (content {replay.ContentId}, {replay.TotalMs / 1000f:F1}s, build {replay.GameBuild})");
        ImGui.SameLine();
        ImGui.TextDisabled($"{replay.Actors.Count(a => a.IsPlayer)} players, {replay.Actors.Count(a => !a.IsPlayer)} enemies, {replay.Deaths.Count} deaths");

        if (ImGui.Button(playing ? "⏸ Pause" : "▶ Play"))
            playing = !playing;
        ImGui.SameLine();
        ImGui.SetNextItemWidth(120);
        ImGui.DragFloat("Speed", ref speed, 0.1f, 0.1f, 8f, "%.1fx");
        ImGui.SameLine();
        ImGui.SetNextItemWidth(Math.Max(100, ImGui.GetContentRegionAvail().X - 110));
        var scrub = scrubMs;
        if (ImGui.SliderFloat("##scrub", ref scrub, 0, Math.Max(1, replay.TotalMs), "%.1fs"))
            playing = false;
        scrubMs = scrub;
        if (playing) {
            scrubMs += ImGui.GetIO().DeltaTime * 1000f * speed;
            if (scrubMs >= replay.TotalMs) {
                scrubMs = replay.TotalMs;
                playing = false;
            }
        }

        DrawCanvas();
    }

    private void DrawCanvas() {
        var actors = replay!.Actors;
        if (actors.Count == 0) {
            ImGui.TextDisabled("No actors found in this replay.");
            return;
        }

        var minX = actors.Min(a => a.X);
        var maxX = actors.Max(a => a.X);
        var minZ = actors.Min(a => a.Z);
        var maxZ = actors.Max(a => a.Z);
        var padX = Math.Max(10f, (maxX - minX) * 0.08f);
        var padZ = Math.Max(10f, (maxZ - minZ) * 0.08f);
        minX -= padX; maxX += padX; minZ -= padZ; maxZ += padZ;
        var rangeX = Math.Max(1f, maxX - minX);
        var rangeZ = Math.Max(1f, maxZ - minZ);

        var avail = ImGui.GetContentRegionAvail();
        var size = new Vector2(Math.Max(100, avail.X), Math.Min(520, Math.Max(240, avail.Y - 8)));
        var origin = ImGui.GetCursorScreenPos();
        ImGui.InvisibleButton("##datcanvas", size);
        var draw = ImGui.GetWindowDrawList();
        var tl = origin;
        var br = origin + size;
        draw.AddRectFilled(tl, br, ImGui.GetColorU32(new Vector4(0.08f, 0.09f, 0.11f, 1f)));
        draw.AddRect(tl, br, ImGui.GetColorU32(new Vector4(0.4f, 0.4f, 0.45f, 1f)));

        Vector2 Map(float wx, float wz) => new(tl.X + (wx - minX) / rangeX * size.X, tl.Y + (wz - minZ) / rangeZ * size.Y);

        // grid every 10 world units
        var grid = ImGui.GetColorU32(new Vector4(1f, 1f, 1f, 0.05f));
        for (var gx = (float)Math.Ceiling(minX / 10) * 10; gx <= maxX; gx += 10)
            draw.AddLine(Map(gx, minZ), Map(gx, maxZ), grid);
        for (var gz = (float)Math.Ceiling(minZ / 10) * 10; gz <= maxZ; gz += 10)
            draw.AddLine(Map(minX, gz), Map(maxX, gz), grid);

        // death markers (only deaths up to the scrub time)
        foreach (var (ms, oid) in replay.Deaths) {
            if (ms > scrubMs)
                continue;
            if (replay.Actors.FirstOrDefault(a => a.EntityId == oid) is not { } a)
                continue;
            var p = Map(a.X, a.Z);
            draw.AddLine(p + new Vector2(-7, -7), p + new Vector2(7, 7), ImGui.GetColorU32(new Vector4(1f, 0.15f, 0.15f, 1f)), 2.5f);
            draw.AddLine(p + new Vector2(-7, 7), p + new Vector2(7, -7), ImGui.GetColorU32(new Vector4(1f, 0.15f, 0.15f, 1f)), 2.5f);
            draw.AddText(p + new Vector2(9, -7), ImGui.GetColorU32(new Vector4(1f, 0.3f, 0.3f, 1f)), $"{a.Name} died {ms / 1000f:F1}s");
        }

        // actors visible from their spawn time
        foreach (var a in actors) {
            if (a.SpawnMs > scrubMs)
                continue;
            var p = Map(a.X, a.Z);
            var dead = a.DeathMs is { } dm && dm <= scrubMs;
            var color = dead
                ? new Vector4(0.95f, 0.2f, 0.2f, 1f)
                : a.IsPlayer
                    ? new Vector4(0.35f, 0.6f, 0.95f, 1f)
                    : new Vector4(0.95f, 0.55f, 0.15f, 1f);
            if (a.IsPlayer) {
                draw.AddCircleFilled(p, 6f, ImGui.GetColorU32(color));
                draw.AddCircle(p, 6f, ImGui.GetColorU32(new Vector4(0, 0, 0, 0.8f)));
            } else {
                draw.AddRectFilled(p - new Vector2(6, 6), p + new Vector2(6, 6), ImGui.GetColorU32(color));
                draw.AddRect(p - new Vector2(6, 6), p + new Vector2(6, 6), ImGui.GetColorU32(new Vector4(0, 0, 0, 0.8f)));
            }

            var labelSize = ImGui.CalcTextSize(a.Name);
            draw.AddText(p + new Vector2(8, -labelSize.Y / 2), ImGui.GetColorU32(color), a.Name);
        }

        // time cursor
        var frac = replay.TotalMs > 0 ? scrubMs / replay.TotalMs : 0;
        draw.AddLine(new Vector2(tl.X + frac * size.X, tl.Y), new Vector2(tl.X + frac * size.X, br.Y),
            ImGui.GetColorU32(new Vector4(1f, 1f, 1f, 0.5f)), 1.5f);

        ImGui.SetCursorScreenPos(tl + new Vector2(0, size.Y + 4));
        ImGui.TextDisabled($"t={scrubMs / 1000f:F1}s / {replay.TotalMs / 1000f:F1}s - top-down from the .dat packets (spawn positions; red ✕ = death)");
    }
}
