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
public unsafe class DatViewerWindow : Window {
    private readonly Plugin plugin;
    private DatReplay? replay;
    private float scrubMs;
    private bool playing;
    private float speed = 1f;
    private bool view3D;
    private float yaw = 0.6f, pitch = 0.9f, dist = 60f;
    private uint followId;
    private Dalamud.Interface.Textures.TextureWraps.IDalamudTextureWrap? mapBg;
    private Dalamud.Interface.Textures.ISharedImmediateTexture? mapBgTex; // polled until the wrap is ready
    private Lumina.Excel.Sheets.Map? mapRow;
    private string mapBgPath = "";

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
        followId = 0;
        IsOpen = true;
        mapBg = null;
        mapBgTex = null;
        mapRow = null;
        mapBgPath = "";
        DvLog.Info($"dat viewer: opened {Path.GetFileName(path)} (content {replay?.ContentId})");
        if (replay == null) {
            Service.ChatGui.PrintError($"[DeathViewer] Could not parse {path}");
            return;
        }

        // resolve NPC names/models: the spawn's u32 @+0xC is a BNpcName row id
        // (fall back to BNpcBase, whose id space the field may also carry on some builds)
        try {
            var bnpcBase = Service.DataManager.GetExcelSheet<Lumina.Excel.Sheets.BNpcBase>();
            var bnpcName = Service.DataManager.GetExcelSheet<Lumina.Excel.Sheets.BNpcName>();
            var dbg = new List<string>();
            foreach (var a in replay.Actors) {
                if (a.IsPlayer || a.NameId == 0)
                    continue;
                var n = bnpcName?.GetRowOrDefault(a.NameId)?.Singular.ToString();
                if (string.IsNullOrWhiteSpace(n) && dbg.Count < 3)
                    dbg.Add($"{a.NameId}->no BNpcName row (BNpcBase row exists: {bnpcBase?.GetRowOrDefault(a.NameId) != null})");
                if (!string.IsNullOrWhiteSpace(n)) {
                    a.Name = n;
                    if (dbg.Count < 3) dbg.Add($"{a.NameId}->{n}");
                }
            }
            DvLog.Info($"dat viewer: resolved {replay.Actors.Count(a => !a.IsPlayer && !a.Name.StartsWith("NPC 0x"))} NPC names (sample: {string.Join(", ", dbg)})");
        } catch (Exception e) {
            DvLog.Warn($"dat viewer: NPC name resolution failed: {e.Message}");
        }

        // Texture the 3D ground plane with the game's own map image for the replay's
        // territory. We compute the ui/map/... path from the TerritoryType Bg path
        // (same components the game's builder at 0xFC5BF0 uses) and validate it against
        // the sqpack index via Lumina - no AgentMap, so the in-game map window never opens.
        try {
            var cfc = Service.DataManager.GetExcelSheet<Lumina.Excel.Sheets.ContentFinderCondition>().GetRowOrDefault(replay.ContentId);
            var territory = cfc?.TerritoryType.RowId ?? 0;
            if (territory == 0) {
                DvLog.Warn($"dat viewer: no territory for content {replay.ContentId} - plain grid");
                return;
            }

            var tt = Service.DataManager.GetExcelSheet<Lumina.Excel.Sheets.TerritoryType>().GetRowOrDefault(territory);
            mapRow = tt?.Map.Value;
            var bg = tt?.Bg.ToString() ?? "";
            DvLog.Info($"dat viewer: territory {territory} bg='{bg}' mapRow={mapRow?.RowId}");

            var comps = bg.Split('/', StringSplitOptions.RemoveEmptyEntries);
            var candidates = new List<string>();
            if (comps.Length >= 2) {
                var x = comps[^2];
                var y = comps[^1];
                // game builder (exe+0xFC5BF0): "ui/map/%s/%s/%sm%s" over the bg path with
                // the last two components split off; empirically that yields the map image
                // next to the "level" dir, e.g. bg ex4/05_zon_z5/dun/z5d2/level/z5d2 ->
                // ui/map/ex4/05_zon_z5/dun/z5d2/z5d2m_m.tex (and the with-level variant)
                var dirAll = string.Join('/', comps.Take(comps.Length - 2));
                if (dirAll.Length > 0) {
                    candidates.Add($"ui/map/{dirAll}/{y}/{y}m_m.tex");
                    candidates.Add($"ui/map/{dirAll}/{y}/{x}{y}m_m.tex");
                }
                var dir1 = string.Join('/', comps.Take(comps.Length - 1));
                candidates.Add($"ui/map/{dir1}/{y}/{y}m_m.tex");
                candidates.Add($"ui/map/{dir1}/{y}m_m.tex");
                candidates.Add($"ui/map/{x}/{y}/{x}{y}m_m.tex");
                candidates.Add($"ui/map/{x}/{y}/{y}{x}m_m.tex");
                candidates.Add($"ui/map/{y}/{x}/{y}{x}m_m.tex");
                candidates.Add($"ui/map/{x}/{y}/{x}m{y}.tex");
                candidates.Add($"ui/map/{x}/{y}/{y}m{x}.tex");
            }
            if (mapRow is { } mr) {
                var id = mr.Id.ToString();
                var dir = id.Length >= 2 ? id[..2] : id;
                candidates.Add($"ui/map/{dir}/{id}/{id}m_m.tex");
                candidates.Add($"ui/map/{id}/{id}m_m.tex");
            }
            var gd = Service.DataManager.GameData;
            foreach (var c in candidates) {
                if (gd.FileExists(c)) {
                    mapBgPath = c;
                    break;
                }
            }
            if (mapBgPath == "")
                DvLog.Warn($"dat viewer: no map file found for territory {territory}; tried: {string.Join(" | ", candidates)}");
            else {
                mapBgTex = Service.TextureProvider.GetFromGame(mapBgPath); // wrap loads async; polled in Draw
                DvLog.Info($"dat viewer: map background '{mapBgPath}' requested");
            }
        } catch (Exception e) {
            DvLog.Warn($"dat viewer: map background unavailable ({e.Message}) - using plain grid");
        }
    }

    private void PollMapBackground() {
        // the game loads textures asynchronously - poll until the wrap is ready
        if (mapBg == null && mapBgTex != null) {
            try {
                mapBg = mapBgTex.GetWrapOrDefault();
                if (mapBg != null)
                    DvLog.Info($"dat viewer: map background '{mapBgPath}' texture ready");
            } catch (Exception e) {
                DvLog.Warn($"dat viewer: map poll failed: {e.Message}");
                mapBgTex = null;
            }
        }
    }

    public override void Draw() {
        PollMapBackground();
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
        if (ImGui.Button(view3D ? "3D: on" : "3D: off"))
            view3D = !view3D;
        if (view3D) {
            ImGui.SameLine();
            ImGui.SetNextItemWidth(90);
            ImGui.DragFloat("Yaw", ref yaw, 0.02f, -6.3f, 6.3f, "%.2f");
            ImGui.SameLine();
            ImGui.SetNextItemWidth(90);
            ImGui.DragFloat("Pitch", ref pitch, 0.02f, 0.05f, 1.5f, "%.2f");
            ImGui.SameLine();
            ImGui.SetNextItemWidth(90);
            ImGui.DragFloat("Dist", ref dist, 0.5f, 10f, 400f, "%.0f");
        }
        ImGui.SameLine();
        ImGui.SetNextItemWidth(120);
        ImGui.DragFloat("Speed", ref speed, 0.1f, 0.1f, 8f, "%.1fx");
        ImGui.SameLine();
        ImGui.SetNextItemWidth(Math.Max(100, ImGui.GetContentRegionAvail().X - 110));
        var scrub = scrubMs;
        if (ImGui.SliderFloat("##scrub", ref scrub, 0, Math.Max(1, replay.TotalMs), "%.1fs"))
            playing = false;
        scrubMs = scrub;

        // party list parsed from the .dat: click to swing the 3D camera to that player
        var players = replay.Actors.Where(a => a.IsPlayer).ToList();
        if (players.Count > 0) {
            ImGui.TextDisabled("Camera focus:");
            ImGui.SameLine();
            if (ImGui.Button("Free##follow"))
                followId = 0;
            foreach (var p in players) {
                ImGui.SameLine();
                ImGui.PushID((int)p.EntityId);
                var icon = ActorVisuals.GetJobIcon(p.Job);
                if (icon != null) {
                    ImGui.Image(icon.Handle, new Vector2(18, 18));
                    ImGui.SameLine();
                }
                if (ImGui.Button($"🎥 {p.Name}##follow"))
                    followId = followId == p.EntityId ? 0u : p.EntityId;
                ImGui.PopID();
            }
        }
        if (playing) {
            scrubMs += ImGui.GetIO().DeltaTime * 1000f * speed;
            if (scrubMs >= replay.TotalMs) {
                scrubMs = replay.TotalMs;
                playing = false;
            }
        }

        if (view3D)
            DrawCanvas3D();
        else
            DrawCanvas();

        DrawEvents();
        DrawDeathRecap();
        DrawOpcodeHistogram();
    }

    // ActorControl / status events around the scrub position; click an event to scrub to it
    private void DrawEvents() {
        if (replay!.Events.Count == 0)
            return;
        if (!ImGui.CollapsingHeader($"Events ({replay.Events.Count})##datevents"))
            return;
        var statusSheet = Service.DataManager.GetExcelSheet<Lumina.Excel.Sheets.Status>();
        var upTo = replay.Events.Where(e => e.Ms <= scrubMs).ToList();
        var shown = upTo.Count > 14 ? upTo[^14..] : upTo;
        foreach (var e in shown) {
            var actor = replay.Actors.FirstOrDefault(a => a.EntityId == e.EntityId);
            var name = actor?.Name ?? $"0x{e.EntityId:X8}";
            var desc = DescribeEvent(e, statusSheet);
            ImGui.PushID((int)e.Ms * 31 + (int)e.EntityId);
            if (ImGui.SmallButton($"t={e.Ms / 1000f,7:F1}s##jump"))
                scrubMs = e.Ms;
            ImGui.SameLine();
            ImGui.Text($"{name}: {desc}");
            ImGui.PopID();
        }
    }

    private string DescribeEvent(DatEvent e, Lumina.Excel.ExcelSheet<Lumina.Excel.Sheets.Status>? statusSheet) {
        if (e.Kind == "damage") {
            var actionSheet = Service.DataManager.GetExcelSheet<Lumina.Excel.Sheets.Action>();
            var aname = actionSheet?.GetRowOrDefault(e.Category)?.Name.ToString();
            var caster = replay!.Actors.FirstOrDefault(a => a.EntityId == e.P1);
            return $"⚔ {(string.IsNullOrWhiteSpace(aname) ? $"action {e.Category}" : aname)} from {caster?.Name ?? $"0x{e.P1:X8}"} for {e.P2:N0}";
        }
        if (e.Kind == "status") {
            var sname = statusSheet?.GetRowOrDefault(e.Category)?.Name.ToString();
            return $"buff {(string.IsNullOrWhiteSpace(sname) ? $"#{e.Category}" : sname)}";
        }
        var desc = Enum.IsDefined(typeof(ActorControlCategory), (uint)e.Category)
            ? ((ActorControlCategory)e.Category).ToString()
            : $"cat {e.Category}";
        if (e.Category == DatReplay.ActorControlDeath)
            desc = "💀 death";
        else if (e.P1 != 0 || e.P2 != 0)
            desc += $"  [{e.P1:X8} {e.P2:X8} {e.P3:X8} {e.P4:X8}]";
        return desc;
    }

    // Death-recap style panel: for every death, the events in the 10s leading up to it
    private void DrawDeathRecap() {
        if (replay!.Deaths.Count == 0)
            return;
        if (!ImGui.CollapsingHeader($"Deaths ({replay.Deaths.Count}) - what happened before each##datdeaths"))
            return;
        var statusSheet = Service.DataManager.GetExcelSheet<Lumina.Excel.Sheets.Status>();
        foreach (var (ms, oid) in replay.Deaths) {
            var actor = replay.Actors.FirstOrDefault(a => a.EntityId == oid);
            var name = actor?.Name ?? $"0x{oid:X8}";
            ImGui.PushID((int)ms * 7 + (int)oid);
            if (ImGui.SmallButton($"▶ t={ms / 1000f:F1}s##deathjump"))
                scrubMs = Math.Max(0, ms - 10000);
            ImGui.SameLine();
            ImGui.TextColored(new Vector4(1f, 0.3f, 0.3f, 1f), $"💀 {name} died at t={ms / 1000f:F1}s");
            if (ImGui.IsItemHovered())
                ImGui.SetTooltip("Click ▶ to scrub to 10s before the death");
            var window = replay.Events.Where(e => e.Ms > ms - 10000 && e.Ms <= ms).ToList();
            if (ImGui.TreeNode($"{window.Count} events in the 10s before##deathwin{(int)ms}"))
            {
                foreach (var e in window.TakeLast(30)) {
                    var src = replay.Actors.FirstOrDefault(a => a.EntityId == e.EntityId);
                    ImGui.TextColored(new Vector4(0.9f, 0.85f, 0.5f, 1f), $"  t={(ms - e.Ms) / 1000f,6:F1}s ago");
                    ImGui.SameLine();
                    ImGui.Text($"{src?.Name ?? $"0x{e.EntityId:X8}"}: {DescribeEvent(e, statusSheet)}");
                }
                ImGui.TreePop();
            }
            ImGui.PopID();
        }
    }

    // Opcode histogram of the loaded file (debug: identifies which packet types the .dat carries)
    private void DrawOpcodeHistogram() {
        if (!ImGui.CollapsingHeader("Opcode histogram (debug)##datops"))
            return;
        foreach (var (op, count) in replay!.OpcodeCounts.OrderByDescending(kv => kv.Value).Take(24))
            ImGui.Text($"  0x{op:X4}  x{count}");
    }

    // Simple software 3D projection: orbit camera looking at the fight's center,
    // ground plane grid, actors as poles with a head marker + name label.
    private (float x, float y, float z) PosOf(DatActor a) {
        var p = replay!.GetPosAt(a.EntityId, (uint)Math.Max(0, scrubMs));
        return p.HasValue ? (p.Value.x, p.Value.y, p.Value.z) : (a.X, a.Y, a.Z);
    }

    private void DrawCanvas3D() {
        var actors = replay!.Actors.Where(a => a.SpawnMs <= scrubMs).ToList();
        var all = replay.Actors;
        if (all.Count == 0) {
            ImGui.TextDisabled("No actors found in this replay.");
            return;
        }

        // camera center: followed player if selected, else fight bbox center
        float cx, cy, cz;
        var span = Math.Max(Math.Max(all.Max(a => a.X) - all.Min(a => a.X), all.Max(a => a.Z) - all.Min(a => a.Z)), 20f);
        if (followId != 0 && all.FirstOrDefault(a => a.EntityId == followId) is { } fa) {
            var fp = PosOf(fa);
            cx = fp.x; cy = fp.y; cz = fp.z;
            span = Math.Max(span, 30f);
        } else {
            cx = (all.Min(a => a.X) + all.Max(a => a.X)) / 2f;
            cz = (all.Min(a => a.Z) + all.Max(a => a.Z)) / 2f;
            cy = (all.Min(a => a.Y) + all.Max(a => a.Y)) / 2f;
        }

        var avail = ImGui.GetContentRegionAvail();
        var size = new Vector2(Math.Max(100, avail.X), Math.Min(560, Math.Max(260, avail.Y - 8)));
        var origin = ImGui.GetCursorScreenPos();
        ImGui.InvisibleButton("##datcanvas3d", size);
        var draw = ImGui.GetWindowDrawList();
        var tl = origin;
        var br = origin + size;
        draw.AddRectFilled(tl, br, ImGui.GetColorU32(new Vector4(0.06f, 0.07f, 0.10f, 1f)));
        draw.AddRect(tl, br, ImGui.GetColorU32(new Vector4(0.4f, 0.4f, 0.45f, 1f)));

        var aspect = size.X / size.Y;
        var fov = 60f * MathF.PI / 180f;
        var tanF = MathF.Tan(fov / 2f);
        // camera position on a sphere around the center
        var camX = cx + dist * MathF.Cos(pitch) * MathF.Sin(yaw);
        var camY = cy + dist * MathF.Sin(pitch);
        var camZ = cz + dist * MathF.Cos(pitch) * MathF.Cos(yaw);
        // forward = normalize(center - cam)
        var f = Norm(cx - camX, cy - camY, cz - camZ);
        var up = Norm(0f, 1f, 0f);
        var r = Cross(f, up);
        var u = Cross(r, f);

        Vector2? Project(float wx, float wy, float wz) {
            var dx = wx - camX; var dy = wy - camY; var dz = wz - camZ;
            var z = dx * f.X + dy * f.Y + dz * f.Z;
            if (z < 0.5f)
                return null;
            var x = dx * r.X + dy * r.Y + dz * r.Z;
            var y = dx * u.X + dy * u.Y + dz * u.Z;
            var sx = tl.X + size.X / 2f + (x / (z * tanF * aspect)) * size.X / 2f;
            var sy = tl.Y + size.Y / 2f - (y / (z * tanF)) * size.Y / 2f;
            return new Vector2(sx, sy);
        }

        // ground plane: the game's map image if available, else a plain grid
        var groundY = cy - 10f;
        if (mapBg != null && mapRow is { } mr) {
            // map image is 2048px; world->pixel: px = 1024 + (x + OffsetX) * SizeFactor/100
            var scale = Math.Max(1u, mr.SizeFactor);
            float WorldAtPx(float px, int offset) => (px - 1024f) * 100f / scale - offset;
            var x0 = WorldAtPx(0, mr.OffsetX);
            var x1 = WorldAtPx(2048, mr.OffsetX);
            var z0 = WorldAtPx(0, mr.OffsetY);
            var z1 = WorldAtPx(2048, mr.OffsetY);
            var c1 = Project(x0, groundY, z0);
            var c2 = Project(x1, groundY, z0);
            var c3 = Project(x1, groundY, z1);
            var c4 = Project(x0, groundY, z1);
            if (c1 is { } q1 && c2 is { } q2 && c3 is { } q3 && c4 is { } q4)
                draw.AddImageQuad(mapBg.Handle, q1, q2, q3, q4,
                    new Vector2(0, 0), new Vector2(1, 0), new Vector2(1, 1), new Vector2(0, 1),
                    ImGui.GetColorU32(new Vector4(1f, 1f, 1f, 0.9f)));
        }

        var grid = ImGui.GetColorU32(new Vector4(1f, 1f, 1f, 0.07f));
        var half = span * 0.7f;
        for (var g = -half; g <= half; g += 10f) {
            var a1 = Project(cx + g, groundY, cz - half);
            var a2 = Project(cx + g, groundY, cz + half);
            if (a1 is { } p1 && a2 is { } p2)
                draw.AddLine(p1, p2, grid);
            var b1 = Project(cx - half, groundY, cz + g);
            var b2 = Project(cx + half, groundY, cz + g);
            if (b1 is { } p3 && b2 is { } p4)
                draw.AddLine(p3, p4, grid);
        }

        // tethers (ActorControl 0x23: oid -- P1) between live actors
        foreach (var e in replay.Events) {
            if (e.Ms > scrubMs || e.Kind != "actorctl" || e.Category != 0x23)
                continue;
            var a1 = all.FirstOrDefault(x => x.EntityId == e.EntityId);
            var a2 = all.FirstOrDefault(x => x.EntityId == e.P1);
            if (a1 == null || a2 == null)
                continue;
            var p1 = Project(PosOf(a1).x, PosOf(a1).y + 1f, PosOf(a1).z);
            var p2 = Project(PosOf(a2).x, PosOf(a2).y + 1f, PosOf(a2).z);
            if (p1 is { } q1 && p2 is { } q2)
                draw.AddLine(q1, q2, ImGui.GetColorU32(new Vector4(0.9f, 0.6f, 1f, 0.9f)), 2f);
        }

        // death markers
        foreach (var (ms, oid) in replay.Deaths) {
            if (ms > scrubMs)
                continue;
            var a = all.FirstOrDefault(x => x.EntityId == oid);
            if (a == null)
                continue;
            var dp = PosOf(a);
            var p = Project(dp.x, dp.y, dp.z);
            if (p is not { } pp)
                continue;
            draw.AddLine(pp + new Vector2(-7, -7), pp + new Vector2(7, 7), ImGui.GetColorU32(new Vector4(1f, 0.15f, 0.15f, 1f)), 2.5f);
            draw.AddLine(pp + new Vector2(-7, 7), pp + new Vector2(7, -7), ImGui.GetColorU32(new Vector4(1f, 0.15f, 0.15f, 1f)), 2.5f);
        }

        // actors: pole from ground to actor height + head dot + name (at their live position)
        foreach (var a in actors) {
            var ap = PosOf(a);
            var baseP = Project(ap.x, cy - 10f, ap.z);
            var headP = Project(ap.x, ap.y + 2f, ap.z);
            if (headP is not { } hp)
                continue;
            var dead = a.DeathMs is { } dm && dm <= scrubMs;
            var followed = a.EntityId == followId;
            var color = dead
                ? new Vector4(0.95f, 0.2f, 0.2f, 1f)
                : a.IsPlayer
                    ? new Vector4(0.35f, 0.6f, 0.95f, 1f)
                    : new Vector4(0.95f, 0.55f, 0.15f, 1f);
            if (baseP is { } bp)
                draw.AddLine(bp, hp, ImGui.GetColorU32(new Vector4(color.X, color.Y, color.Z, 0.5f)), 2f);
            var img = a.IsPlayer ? ActorVisuals.GetJobIcon(a.Job)?.Handle : ActorVisuals.GetNpcThumbnail(a.NameId)?.Handle;
            if (img is { } ih) {
                var isz = a.IsPlayer ? 22f : 44f;
                draw.AddImage(ih, hp + new Vector2(-isz / 2, -isz - 6), hp + new Vector2(isz / 2, -6));
            }
            draw.AddCircleFilled(hp, a.IsPlayer ? 6f : 7f, ImGui.GetColorU32(color));
            draw.AddCircle(hp, followed ? 10f : (a.IsPlayer ? 6f : 7f), ImGui.GetColorU32(new Vector4(0, 0, 0, 0.8f)));
            if (followed)
                draw.AddCircle(hp, 10f, ImGui.GetColorU32(new Vector4(0.2f, 1f, 0.4f, 1f)), 2f);
            var ls = ImGui.CalcTextSize(a.Name);
            draw.AddText(hp + new Vector2(8, -ls.Y), ImGui.GetColorU32(color), a.Name);

            // buffs/debuffs active on this actor at the scrub time (from status packets + ActorControl gain/lose)
            var buffs = ActiveBuffs(a.EntityId, scrubMs);
            var bx = hp.X - (buffs.Count * 18f) / 2f;
            foreach (var (sid, _) in buffs) {
                if (ActorVisuals.GetStatusIcon(sid) is { } sw) {
                    draw.AddImage(sw.Handle, new Vector2(bx, hp.Y - 26), new Vector2(bx + 16, hp.Y - 10));
                    bx += 18f;
                }
            }
            // target ring (ActorControl 0x22)
            var tgt = ActiveTarget(a.EntityId, scrubMs);
            if (tgt != 0 && all.FirstOrDefault(x => x.EntityId == tgt) is { } ta) {
                if (Project(PosOf(ta).x, PosOf(ta).y + 2.5f, PosOf(ta).z) is { } tp)
                    draw.AddCircle(tp, 12f, ImGui.GetColorU32(new Vector4(1f, 0.8f, 0.2f, 1f)), 2f);
            }
        }

        // floating damage numbers at the target's position (last 1.5s, fade out)
        foreach (var d in replay.Damages) {
            if (d.Ms > scrubMs || d.Ms < scrubMs - 1500 || d.Amount == 0)
                continue;
            var ta = all.FirstOrDefault(x => x.EntityId == d.TargetId);
            if (ta == null)
                continue;
            var tp = PosOf(ta);
            if (Project(tp.x, tp.y + 3f, tp.z) is not { } dp)
                continue;
            var age = (scrubMs - d.Ms) / 1500f;
            var col = ta.IsPlayer
                ? new Vector4(1f, 0.25f, 0.25f, 1f - age)
                : new Vector4(1f, 0.75f, 0.2f, 1f - age);
            draw.AddText(dp + new Vector2(-20, -10 - age * 30), ImGui.GetColorU32(col), $"{d.Amount:N0}");
        }

        ImGui.SetCursorScreenPos(tl + new Vector2(0, size.Y + 4));
        ImGui.TextDisabled($"t={scrubMs / 1000f:F1}s / {replay.TotalMs / 1000f:F1}s - 3D view (drag yaw/pitch/dist; actors move from 0x03C2 position packets{(followId != 0 ? "; following " + (replay.Actors.FirstOrDefault(a => a.EntityId == followId)?.Name ?? "?") : "")})");

        // damage timeline strip: red ticks = damage to players, orange = to enemies; click to scrub
        var tlAvail = ImGui.GetContentRegionAvail();
        var stripH = 26f;
        var stripW = Math.Max(100, tlAvail.X);
        var stripPos = ImGui.GetCursorScreenPos();
        ImGui.InvisibleButton("##dmgstrip", new Vector2(stripW, stripH));
        if (ImGui.IsItemClicked())
            scrubMs = Math.Clamp((float)(ImGui.GetIO().MousePos.X - stripPos.X) / stripW * replay.TotalMs, 0, replay.TotalMs);
        var sd = ImGui.GetWindowDrawList();
        sd.AddRectFilled(stripPos, stripPos + new Vector2(stripW, stripH), ImGui.GetColorU32(new Vector4(0.08f, 0.08f, 0.1f, 1f)));
        sd.AddRect(stripPos, stripPos + new Vector2(stripW, stripH), ImGui.GetColorU32(new Vector4(0.4f, 0.4f, 0.45f, 1f)));
        foreach (var d in replay.Damages) {
            var x = stripPos.X + (float)d.Ms / Math.Max(1, replay.TotalMs) * stripW;
            var ta = all.FirstOrDefault(a => a.EntityId == d.TargetId);
            var c = ta is { IsPlayer: true } ? new Vector4(1f, 0.2f, 0.2f, 1f) : new Vector4(1f, 0.7f, 0.2f, 0.8f);
            sd.AddLine(new Vector2(x, stripPos.Y + 2), new Vector2(x, stripPos.Y + stripH - 2), ImGui.GetColorU32(c), d.Amount > 10000 ? 3f : 1.5f);
        }
        // scrub cursor
        var cxp = stripPos.X + scrubMs / Math.Max(1, replay.TotalMs) * stripW;
        sd.AddLine(new Vector2(cxp, stripPos.Y), new Vector2(cxp, stripPos.Y + stripH), ImGui.GetColorU32(new Vector4(0.3f, 0.8f, 1f, 1f)), 2f);
        ImGui.SetCursorScreenPos(stripPos + new Vector2(0, stripH + 4));
        ImGui.TextDisabled($"damage timeline ({replay.Damages.Count(d => d.Amount > 0):N0} hits) - click to scrub");
    }

    // buffs active on an actor at time ms: status packets (0x0175) + ActorControl gain(0x14)/lose(0x15)
    private List<(uint statusId, uint sinceMs)> ActiveBuffs(uint entityId, float ms) {
        var map = new Dictionary<uint, uint>();
        foreach (var e in replay!.Events) {
            if (e.Ms > ms)
                break;
            if (e.Kind == "status" && e.EntityId == entityId)
                map[e.Category] = e.Ms;
            else if (e.Kind == "actorctl" && e.EntityId == entityId) {
                if (e.Category == 0x14) map[e.P1] = e.Ms;       // GainEffect
                else if (e.Category == 0x15) map.Remove(e.P1); // LoseEffect
            }
        }
        return map.Select(kv => (kv.Key, kv.Value)).ToList();
    }

    // current target of an actor (ActorControl 0x22 TargetIcon: P1 = target entity id)
    private uint ActiveTarget(uint entityId, float ms) {
        uint t = 0;
        foreach (var e in replay!.Events) {
            if (e.Ms > ms)
                break;
            if (e.Kind == "actorctl" && e.EntityId == entityId && e.Category == 0x22)
                t = e.P1;
        }
        return t;
    }

    private static (float X, float Y, float Z) Norm(float x, float y, float z) {
        var l = MathF.Sqrt(x * x + y * y + z * z);
        return l > 0 ? (x / l, y / l, z / l) : (0, 0, 1);
    }

    private static (float X, float Y, float Z) Cross((float X, float Y, float Z) a, (float X, float Y, float Z) b) =>
        (a.Y * b.Z - a.Z * b.Y, a.Z * b.X - a.X * b.Z, a.X * b.Y - a.Y * b.X);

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
            var dpos = PosOf(a);
            var p = Map(dpos.x, dpos.z);
            draw.AddLine(p + new Vector2(-7, -7), p + new Vector2(7, 7), ImGui.GetColorU32(new Vector4(1f, 0.15f, 0.15f, 1f)), 2.5f);
            draw.AddLine(p + new Vector2(-7, 7), p + new Vector2(7, -7), ImGui.GetColorU32(new Vector4(1f, 0.15f, 0.15f, 1f)), 2.5f);
            draw.AddText(p + new Vector2(9, -7), ImGui.GetColorU32(new Vector4(1f, 0.3f, 0.3f, 1f)), $"{a.Name} died {ms / 1000f:F1}s");
        }

        // actors visible from their spawn time, drawn at their live interpolated position
        foreach (var a in actors) {
            if (a.SpawnMs > scrubMs)
                continue;
            var ap = PosOf(a);
            var p = Map(ap.x, ap.z);
            var dead = a.DeathMs is { } dm && dm <= scrubMs;
            var followed = a.EntityId == followId;
            var color = dead
                ? new Vector4(0.95f, 0.2f, 0.2f, 1f)
                : a.IsPlayer
                    ? new Vector4(0.35f, 0.6f, 0.95f, 1f)
                    : new Vector4(0.95f, 0.55f, 0.15f, 1f);
            var img2 = a.IsPlayer ? ActorVisuals.GetJobIcon(a.Job)?.Handle : ActorVisuals.GetNpcThumbnail(a.NameId)?.Handle;
            if (img2 is { } ih2) {
                var isz = a.IsPlayer ? 20f : 36f;
                draw.AddImage(ih2, p + new Vector2(-isz / 2, -isz - 4), p + new Vector2(isz / 2, -4));
            }
            if (a.IsPlayer) {
                draw.AddCircleFilled(p, 6f, ImGui.GetColorU32(color));
                draw.AddCircle(p, 6f, ImGui.GetColorU32(new Vector4(0, 0, 0, 0.8f)));
            } else {
                draw.AddRectFilled(p - new Vector2(6, 6), p + new Vector2(6, 6), ImGui.GetColorU32(color));
                draw.AddRect(p - new Vector2(6, 6), p + new Vector2(6, 6), ImGui.GetColorU32(new Vector4(0, 0, 0, 0.8f)));
            }
            if (followed)
                draw.AddCircle(p, 10f, ImGui.GetColorU32(new Vector4(0.2f, 1f, 0.4f, 1f)), 2f);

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
