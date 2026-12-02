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
        ImGui.SameLine();

        // Action buttons - always visible so there is a clear way to open each artifact,
        // disabled with an explanation when the artifact is not available (yet).
        if (death.VideoPath is { } video && File.Exists(video)) {
            if (ImGui.Button("▶ Open video"))
                System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo { FileName = video, UseShellExecute = true });
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip(video);
        } else if (death.VideoTask is { IsCompleted: false }) {
            ImGui.TextDisabled("(recording saving…)");
        } else {
            ImGui.BeginDisabled();
            ImGui.Button("▶ Open video");
            ImGui.EndDisabled();
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip(plugin.Engine.IsRunning
                    ? "No video was produced for this death - check the [DeathViewer] log lines"
                    : "Recording was off when this death happened (start it from the DTR bar toggle)");
        }

        ImGui.SameLine();
        // ARR-style .dat playback for this encounter (newest .dat in the output folder).
        var latestDat = GetLatestDat();
        if (latestDat != null) {
            if (ImGui.Button("▶ Play .dat (ARR-style)"))
                plugin.ReplayPlayer.Play(latestDat);
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip(latestDat);
            ImGui.SameLine();
            if (ImGui.Button("▶ .dat in 2nd client"))
                plugin.ReplayPlayer.PlayInSeparateClient(latestDat);
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("Stage this .dat as replay slot 1 and launch a separate game client (needs a 2nd account) to play it natively there");
            ImGui.SameLine();
            if (ImGui.Button("👁 .dat viewer"))
                plugin.DatViewerWindow.Open(latestDat);
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("Open the lightweight in-plugin .dat viewer (top-down replay parsed from the file - works anywhere, even inside the duty)");
        } else {
            ImGui.BeginDisabled();
            ImGui.Button("▶ Play .dat (ARR-style)");
            ImGui.EndDisabled();
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("No .dat in the output folder yet - packet replay records one per duty instance (needs the in-game Contents Replay setting ON)");
        }

        ImGui.SameLine();
        if (ImGui.Button("📂 Recordings folder"))
            DeathNotifier.OpenFolder(plugin.Config.OutputDirectory);

        ImGui.Separator();
        if (ImGui.BeginTabBar("##deathreplaytabs")) {
            if (ImGui.BeginTabItem("Top-down replay")) {
                DrawTopDown(death);
                ImGui.EndTabItem();
            }

            if (ImGui.BeginTabItem("Chart & events")) {
                DrawChart(death);
                ImGui.Separator();
                DrawEventTable(death);
                ImGui.EndTabItem();
            }

            ImGui.EndTabBar();
        }
    }

    // better-deaths-style top-down view: every player as a dot on the arena, scrubbed
    // through the seconds leading up to (and just past) the death.
    private bool tdPlaying;
    private float tdOffset;
    private DateTime tdWindowStart = DateTime.MinValue;

    private void DrawTopDown(DeathRecord death) {
        var cfg = plugin.Config;
        var start = death.TimeOfDeath - TimeSpan.FromSeconds(Math.Max(5, cfg.BufferSeconds));
        var end = death.TimeOfDeath + TimeSpan.FromSeconds(Math.Max(1, cfg.PostDeathSeconds));
        var span = Math.Max(1.0, (end - start).TotalSeconds);

        if (tdWindowStart != start) {
            tdWindowStart = start;
            tdOffset = (float)span; // start at the death
            tdPlaying = false;
        }

        var samples = plugin.Timeline.GetWindow(start, end);
        if (samples.Count == 0 && death.PositionsPath is { } ppath && File.Exists(ppath))
            samples = PositionTimeline.LoadWindow(ppath, out _); // per-death sidecar (persists after relog)

        if (samples.Count == 0) {
            ImGui.TextDisabled("No position data captured in this window.");
            return;
        }

        // Where this happened: place name of the territory the samples were recorded in.
        var territoryId = samples.GroupBy(s => s.Territory).OrderByDescending(g => g.Count()).First().Key;
        var ttRow = Service.DataManager.GetExcelSheet<Lumina.Excel.Sheets.TerritoryType>().GetRowOrDefault(territoryId);
        var placeName = ttRow.HasValue && ttRow.Value.PlaceName.RowId != 0
            ? ttRow.Value.PlaceName.Value.Name.ExtractText()
            : $"territory {territoryId}";
        ImGui.TextDisabled($"📍 {placeName}");
        ImGui.SameLine();
        ImGui.TextDisabled($"(world/map coords shown on grid)");

        if (tdPlaying) {
            tdOffset += ImGui.GetIO().DeltaTime;
            if (tdOffset >= span) {
                tdOffset = (float)span;
                tdPlaying = false;
            }
        }

        // Controls: play/pause + scrub slider + time readout.
        if (ImGui.Button(tdPlaying ? "⏸ Pause##td" : "▶ Play##td"))
            tdPlaying = !tdPlaying;
        ImGui.SameLine();
        ImGui.SetNextItemWidth(Math.Max(100, ImGui.GetContentRegionAvail().X - 90));
        if (ImGui.SliderFloat("##tdscrub", ref tdOffset, 0f, (float)span, "%.1fs"))
            tdPlaying = false;
        ImGui.SameLine();
        var t = start + TimeSpan.FromSeconds(tdOffset);
        ImGui.TextDisabled($"{t:HH:mm:ss}  (t-{(death.TimeOfDeath - t).TotalSeconds:N1}s)");

        // Group samples per actor, ordered by time.
        var byActor = samples.GroupBy(s => s.EntityId)
            .ToDictionary(g => g.Key, g => g.OrderBy(s => s.Time).ToList());

        // World bounds over the whole window (with padding).
        var minX = samples.Min(s => s.X);
        var maxX = samples.Max(s => s.X);
        var minZ = samples.Min(s => s.Z);
        var maxZ = samples.Max(s => s.Z);
        var padX = Math.Max(5f, (maxX - minX) * 0.1f);
        var padZ = Math.Max(5f, (maxZ - minZ) * 0.1f);
        minX -= padX; maxX += padX; minZ -= padZ; maxZ += padZ;
        var rangeX = Math.Max(1f, maxX - minX);
        var rangeZ = Math.Max(1f, maxZ - minZ);

        var avail = ImGui.GetContentRegionAvail();
        var size = new Vector2(Math.Max(100, avail.X), Math.Min(420, Math.Max(220, avail.Y - 8)));
        var origin = ImGui.GetCursorScreenPos();
        ImGui.InvisibleButton("##tdcanvas", size);
        var draw = ImGui.GetWindowDrawList();
        var tl = origin;
        var br = origin + size;
        draw.AddRectFilled(tl, br, ImGui.GetColorU32(new Vector4(0.08f, 0.09f, 0.11f, 1f)));
        draw.AddRect(tl, br, ImGui.GetColorU32(new Vector4(0.4f, 0.4f, 0.45f, 1f)));

        Vector2 Map(float wx, float wz) =>
            new(tl.X + (wx - minX) / rangeX * size.X, tl.Y + (wz - minZ) / rangeZ * size.Y);

        // Light grid every 10 world units.
        var gridColor = ImGui.GetColorU32(new Vector4(1f, 1f, 1f, 0.05f));
        for (var gx = (float)Math.Ceiling(minX / 10) * 10; gx <= maxX; gx += 10) {
            var a = Map(gx, minZ);
            var b = Map(gx, maxZ);
            draw.AddLine(a, b, gridColor);
        }

        for (var gz = (float)Math.Ceiling(minZ / 10) * 10; gz <= maxZ; gz += 10) {
            var a = Map(minX, gz);
            var b = Map(maxX, gz);
            draw.AddLine(a, b, gridColor);
        }

        // Death time marker.
        var deathFrac = (float)((death.TimeOfDeath - start).TotalSeconds / span);
        draw.AddLine(new Vector2(tl.X + deathFrac * size.X, tl.Y), new Vector2(tl.X + deathFrac * size.X, br.Y),
            ImGui.GetColorU32(new Vector4(1f, 0.2f, 0.2f, 0.8f)), 2f);

        // Actor dots at the scrubbed time (linear interpolation between samples).
        var now = start + TimeSpan.FromSeconds(tdOffset);
        foreach (var (entityId, list) in byActor) {
            var prev = list[0];
            var next = list[^1];
            foreach (var s in list) {
                if (s.Time <= now)
                    prev = s;
                if (s.Time >= now) {
                    next = s;
                    break;
                }
            }

            float x, z, hp;
            if (next.Time > prev.Time) {
                var f = (float)((now - prev.Time).TotalSeconds / (next.Time - prev.Time).TotalSeconds);
                x = prev.X + (next.X - prev.X) * f;
                z = prev.Z + (next.Z - prev.Z) * f;
                hp = prev.HpPct + (next.HpPct - prev.HpPct) * f;
            } else {
                x = prev.X; z = prev.Z; hp = prev.HpPct;
            }

            var p = Map(x, z);
            var isDead = entityId == death.PlayerId;
            var color = isDead
                ? new Vector4(0.95f, 0.2f, 0.2f, 1f)
                : !prev.IsPlayer
                    ? new Vector4(0.95f, 0.55f, 0.15f, 1f) // enemy: orange
                    : prev.IsLocal
                        ? new Vector4(1f, 1f, 1f, 1f)
                        : new Vector4(0.35f, 0.6f, 0.95f, 1f); // player: blue
            if (prev.IsPlayer) {
                draw.AddCircleFilled(p, isDead ? 7f : 5f, ImGui.GetColorU32(color));
                draw.AddCircle(p, isDead ? 7f : 5f, ImGui.GetColorU32(new Vector4(0, 0, 0, 0.8f)));
            } else {
                // enemies as squares
                var r = isDead ? 7f : 6f;
                draw.AddRectFilled(p - new Vector2(r, r), p + new Vector2(r, r), ImGui.GetColorU32(color));
                draw.AddRect(p - new Vector2(r, r), p + new Vector2(r, r), ImGui.GetColorU32(new Vector4(0, 0, 0, 0.8f)));
            }

            if (isDead) {
                // X over the dead player
                draw.AddLine(p + new Vector2(-6, -6), p + new Vector2(6, 6), ImGui.GetColorU32(color), 2f);
                draw.AddLine(p + new Vector2(-6, 6), p + new Vector2(6, -6), ImGui.GetColorU32(color), 2f);
            }

            var label = prev.Name;
            if (hp < 1f)
                label += $" {hp * 100:N0}%";
            var labelSize = ImGui.CalcTextSize(label);
            draw.AddText(p + new Vector2(8, -labelSize.Y / 2), ImGui.GetColorU32(color), label);
        }

        ImGui.SetCursorScreenPos(tl + new Vector2(0, size.Y + 4));
        var players = byActor.Count(a => a.Value[0].IsPlayer);
        ImGui.TextDisabled($"top-down: {players} players (circles), {byActor.Count - players} enemies (squares), red line = death at {death.TimeOfDeath:HH:mm:ss} (z down)");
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
