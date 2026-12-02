using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Interface.Windowing;
using DeathViewer.Game;

namespace DeathViewer.UI;

/// <summary>
/// fflogs-style replay of a death: a damage-over-time chart plus a table of the
/// events that led to it, with the death marked at the end.
/// </summary>
public class ReplayWindow : Window {
    private readonly Plugin plugin;
    private DeathRecord? selected;

    public ReplayWindow(Plugin plugin) : base("Death Replay###deathviewerReplay") {
        this.plugin = plugin;
        SizeConstraints = new WindowSizeConstraints {
            MinimumSize = new Vector2(640, 420),
            MaximumSize = new Vector2(float.MaxValue, float.MaxValue),
        };
    }

    public void ShowDeath(DeathRecord death) {
        selected = death;
        IsOpen = true;
    }

    public override void Draw() {
        List<DeathRecord> source;
        lock (plugin.Notifier.Deaths) {
            // DeathRecap-style: list the deaths of the current encounter/instance first.
            source = plugin.Notifier.EncounterDeaths.Count > 0
                ? plugin.Notifier.EncounterDeaths
                : plugin.Notifier.Deaths;
            if (selected == null || !source.Contains(selected))
                selected = source.FirstOrDefault();
        }

        if (source.Count == 0) {
            ImGui.TextDisabled("No deaths recorded yet.");
            return;
        }

        var isEncounter = plugin.Notifier.EncounterDeaths.Count > 0;
        ImGui.TextDisabled(isEncounter
            ? $"Deaths in this instance ({source.Count}):"
            : "No deaths this instance - showing recent deaths:");

        // Death list (newest first)
        foreach (var d in source) {
            ImGui.PushID((int)d.TimeOfDeath.Ticks);
            var isSel = ReferenceEquals(d, selected);
            if (ImGui.Selectable($"{d.TimeOfDeath:HH:mm:ss}  {d.PlayerName}##sel", isSel))
                selected = d;
            ImGui.SameLine();
            if (d.VideoPath is { } vp && File.Exists(vp)) {
                if (ImGui.Button("▶##vid"))
                    System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo { FileName = vp, UseShellExecute = true });
                if (ImGui.IsItemHovered())
                    ImGui.SetTooltip(vp);
            } else if (d.VideoTask is { IsCompleted: false }) {
                ImGui.SameLine();
                ImGui.TextDisabled("(saving…)");
            }

            ImGui.PopID();
        }

        ImGui.Separator();
        if (selected == null)
            return;

        var death = selected;
        ImGui.Text($"{death.PlayerName} died at {death.TimeOfDeath:HH:mm:ss}");
        if (death.VideoPath is { } video && File.Exists(video)) {
            ImGui.SameLine();
            if (ImGui.Button("▶ Open video"))
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo { FileName = video, UseShellExecute = true });
        }

        // ARR-style .dat playback for this encounter (newest .dat in the output folder).
        var latestDat = GetLatestDat();
        if (latestDat != null) {
            ImGui.SameLine();
            if (ImGui.Button("▶ Play .dat (ARR-style replay)"))
                plugin.ReplayPlayer.Play(latestDat);

            if (ImGui.IsItemHovered())
                ImGui.SetTooltip(latestDat);
        }

        ImGui.Separator();
        DrawChart(death);
        ImGui.Separator();
        DrawEventTable(death);
    }

    private string? GetLatestDat() {
        try {
            var dir = plugin.Config.OutputDirectory;
            return Directory.Exists(dir)
                ? Directory.GetFiles(dir, "*.dat").OrderByDescending(File.GetLastWriteTime).FirstOrDefault()
                : null;
        } catch {
            return null;
        }
    }

    private static void DrawChart(DeathRecord death) {
        var events = death.Events.Where(e => e.Kind is EventKind.Damage or EventKind.DoT).ToList();
        if (events.Count == 0) {
            ImGui.TextDisabled("No damage events captured for this death.");
            return;
        }

        var start = events.Min(e => e.Time);
        var end = death.TimeOfDeath;
        var span = Math.Max(1.0, (end - start).TotalSeconds);
        const double bucket = 0.5;
        var buckets = new double[(int)Math.Ceiling(span / bucket) + 1];
        foreach (var e in events) {
            var b = Math.Min(buckets.Length - 1, (int)((e.Time - start).TotalSeconds / bucket));
            buckets[b] += e.Amount;
        }

        var max = Math.Max(1.0, buckets.Max());
        var avail = ImGui.GetContentRegionAvail();
        var size = new Vector2(Math.Max(100, avail.X), 120);
        var draw = ImGui.GetWindowDrawList();
        var origin = ImGui.GetCursorScreenPos();
        ImGui.InvisibleButton("chart", size);
        var hovered = ImGui.IsItemHovered();
        var tl = origin;
        var br = origin + size;
        draw.AddRectFilled(tl, br, ImGui.GetColorU32(new Vector4(0.10f, 0.10f, 0.12f, 1f)));
        draw.AddRect(tl, br, ImGui.GetColorU32(new Vector4(0.4f, 0.4f, 0.45f, 1f)));

        var barW = size.X / buckets.Length;
        for (var i = 0; i < buckets.Length; i++) {
            if (buckets[i] <= 0)
                continue;
            var h = (float)(buckets[i] / max * (size.Y - 16));
            var x0 = tl.X + i * barW;
            var crit = events.Any(e => (int)((e.Time - start).TotalSeconds / bucket) == i && e.Crit);
            var color = crit
                ? ImGui.GetColorU32(new Vector4(0.95f, 0.45f, 0.15f, 1f))
                : ImGui.GetColorU32(new Vector4(0.85f, 0.25f, 0.25f, 1f));
            draw.AddRectFilled(new Vector2(x0 + 0.5f, br.Y - 8 - h), new Vector2(x0 + barW - 0.5f, br.Y - 8), color);
        }

        // death marker at the right edge
        draw.AddLine(new Vector2(br.X - 1, tl.Y), new Vector2(br.X - 1, br.Y - 8), ImGui.GetColorU32(new Vector4(1f, 1f, 1f, 1f)), 2f);
        ImGui.SetCursorScreenPos(tl + new Vector2(0, size.Y + 4));
        ImGui.TextDisabled($"damage taken over time ({span:N1}s before death, red = damage, orange = crit)");
        if (hovered) {
            var mx = ImGui.GetMousePos().X;
            var i = (int)Math.Clamp((mx - tl.X) / barW, 0, buckets.Length - 1);
            ImGui.SetTooltip($"t-{(span - i * bucket):N1}s: {buckets[i]:N0} damage");
        }
    }

    private static void DrawEventTable(DeathRecord death) {
        if (!ImGui.BeginTable("events", 5, ImGuiTableFlags.Borders | ImGuiTableFlags.RowBg | ImGuiTableFlags.ScrollY)) {
            return;
        }

        ImGui.TableSetupColumn("t-", ImGuiTableColumnFlags.WidthFixed, 60);
        ImGui.TableSetupColumn("", ImGuiTableColumnFlags.WidthFixed, 26);
        ImGui.TableSetupColumn("Source", ImGuiTableColumnFlags.WidthFixed, 150);
        ImGui.TableSetupColumn("Action", ImGuiTableColumnFlags.WidthStretch);
        ImGui.TableSetupColumn("Amount", ImGuiTableColumnFlags.WidthFixed, 100);
        ImGui.TableHeadersRow();

        foreach (var e in death.Events.OrderByDescending(e => e.Time)) {
            ImGui.TableNextRow();
            ImGui.TableNextColumn();
            ImGui.Text($"{(death.TimeOfDeath - e.Time).TotalSeconds:N1}s");
            ImGui.TableNextColumn();
            DrawIcon(e.Icon);
            ImGui.TableNextColumn();
            ImGui.Text(e.Source);
            ImGui.TableNextColumn();
            ImGui.Text(e.Action + (e.Parried ? " (parried)" : e.Blocked ? " (blocked)" : ""));
            ImGui.TableNextColumn();
            var color = e.Kind switch {
                EventKind.Heal or EventKind.HoT => new Vector4(0.35f, 0.85f, 0.4f, 1f),
                _ when e.Crit => new Vector4(0.95f, 0.55f, 0.15f, 1f),
                _ => new Vector4(0.9f, 0.35f, 0.35f, 1f),
            };
            ImGui.TextColored(color, $"{e.Amount:N0}{(e.DirectHit ? " DH" : "")}");
        }

        ImGui.EndTable();
    }

    private static void DrawIcon(uint icon) {
        if (icon == 0)
            return;
        if (Service.TextureProvider.TryGetIconPath(icon, out var path)) {
            var wrap = Service.TextureProvider.GetFromGame(path).GetWrapOrDefault();
            if (wrap != null)
                ImGui.Image(wrap.Handle, new Vector2(20, 20));
        }
    }
}
