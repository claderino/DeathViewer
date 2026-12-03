using System.Numerics;

using Dalamud.Interface.Textures;
using Dalamud.Interface.Textures.TextureWraps;

using Lumina.Data.Files;

namespace DeathViewer.Game;

/// <summary>
/// Visual assets for the standalone .dat viewer, loaded straight from the game's sqpack
/// (via Lumina / TextureProvider) - no live game objects needed:
/// - player job icons (ui/icon/0621xx.tex, icon id = 62100 + ClassJob id)
/// - NPC thumbnails: the monster .mdl is parsed with Lumina's MdlFile and the bind pose
///   is software-rasterized (flat shaded) into a small RGBA texture.
/// Everything is cached and falls back to plain markers on any failure.
/// </summary>
public static class ActorVisuals {
    private static readonly Dictionary<uint, IDalamudTextureWrap?> jobIcons = new();
    private static readonly Dictionary<uint, IDalamudTextureWrap?> npcThumbs = new();
    private static readonly Dictionary<uint, IDalamudTextureWrap?> statusIcons = new();
    private static readonly Dictionary<uint, IDalamudTextureWrap?> actionIcons = new();

    /// <summary>Status (buff/debuff) icon texture from sqpack ui/icon, or null.</summary>
    public static IDalamudTextureWrap? GetStatusIcon(uint statusId) {
        if (statusId == 0)
            return null;
        if (statusIcons.TryGetValue(statusId, out var cached))
            return cached;
        IDalamudTextureWrap? w = null;
        try {
            var icon = Service.DataManager.GetExcelSheet<Lumina.Excel.Sheets.Status>().GetRowOrDefault(statusId)?.Icon ?? 0;
            if (icon != 0)
                w = Service.TextureProvider.GetFromGame($"ui/icon/{icon / 1000:D3}/{icon:D6}.tex").GetWrapOrDefault();
        } catch (Exception e) {
            DvLog.Warn($"status icon {statusId} failed: {e.Message}");
        }
        statusIcons[statusId] = w;
        return w;
    }

    /// <summary>Action (ability/spell) icon texture from sqpack ui/icon, or null.</summary>
    public static IDalamudTextureWrap? GetActionIcon(uint actionId) {
        if (actionId == 0)
            return null;
        if (actionIcons.TryGetValue(actionId, out var cached))
            return cached;
        IDalamudTextureWrap? w = null;
        try {
            var icon = Service.DataManager.GetExcelSheet<Lumina.Excel.Sheets.Action>().GetRowOrDefault(actionId)?.Icon ?? 0;
            if (icon != 0)
                w = Service.TextureProvider.GetFromGame($"ui/icon/{icon / 1000:D3}/{icon:D6}.tex").GetWrapOrDefault();
        } catch (Exception e) {
            DvLog.Warn($"action icon {actionId} failed: {e.Message}");
        }
        actionIcons[actionId] = w;
        return w;
    }

    /// <summary>Job icon texture for a ClassJob id, or null.</summary>
    public static IDalamudTextureWrap? GetJobIcon(byte job) {
        if (job == 0)
            return null;
        if (jobIcons.TryGetValue(job, out var cached))
            return cached;
        IDalamudTextureWrap? w = null;
        try {
            var iconId = 62100u + job;
            var path = $"ui/icon/{iconId / 1000:D3}/{iconId:D6}.tex";
            w = Service.TextureProvider.GetFromGame(path).GetWrapOrDefault();
        } catch (Exception e) {
            DvLog.Warn($"job icon for job {job} failed: {e.Message}");
        }
        jobIcons[job] = w;
        return w;
    }

    /// <summary>Software-rendered bind-pose thumbnail of an NPC model, or null.
    /// <paramref name="bnpcBaseId"/> is the BNpcBase row id from the spawn packet (u32 @+0xC);
    /// the actual model comes from BNpcBase -> ModelChara -> (Model, Base, Type).</summary>
    public static IDalamudTextureWrap? GetNpcThumbnail(uint bnpcBaseId) {
        if (bnpcBaseId == 0)
            return null;
        if (npcThumbs.TryGetValue(bnpcBaseId, out var cached))
            return cached;
        IDalamudTextureWrap? w = null;
        try {
            var gd = Service.DataManager.GameData;
            var bnpcBase = Service.DataManager.GetExcelSheet<Lumina.Excel.Sheets.BNpcBase>().GetRowOrDefault(bnpcBaseId);
            if (bnpcBase == null) {
                DvLog.Warn($"npc thumbnail: no BNpcBase row {bnpcBaseId}");
            } else {
                var mc = bnpcBase.Value.ModelChara.Value;
                if (mc.RowId != 0) {
                    var model = mc.Model;
                    var bodyBase = mc.Base;
                    var candidates = new[] {
                        $"chara/monster/m{model:D4}/obj/body/b{bodyBase:D4}/model/m{model:D4}.mdl",
                        $"chara/monster/m{model:D4}/obj/body/b0001/model/m{model:D4}.mdl",
                        $"chara/monster/m{model:D4}/model/m{model:D4}.mdl",
                    };
                    MdlFile? mdl = null;
                    var tried = new List<string>();
                    foreach (var c in candidates) {
                        tried.Add(c);
                        if (gd.FileExists(c)) {
                            mdl = gd.GetFile<MdlFile>(c);
                            if (mdl != null) {
                                DvLog.Info($"npc {bnpcBaseId} (modelChara {mc.RowId}, type {mc.Type}) -> {c}");
                                break;
                            }
                        }
                    }
                    if (mdl == null)
                        DvLog.Warn($"npc {bnpcBaseId} model not found (modelChara {mc.RowId}); tried: {string.Join(" | ", tried)}");
                    else
                        w = Rasterize(new Lumina.Models.Models.Model(mdl, Lumina.Models.Models.Model.ModelLod.High, 1), 128);
                }
            }
        } catch (Exception e) {
            DvLog.Warn($"npc thumbnail {bnpcBaseId} failed: {e.Message}");
        }
        npcThumbs[bnpcBaseId] = w;
        return w;
    }

    // Orthographic front-view rasterizer with a z-buffer and simple lambert shading.
    private static IDalamudTextureWrap? Rasterize(Lumina.Models.Models.Model model, int size) {
        var tris = new List<(Vector3 a, Vector3 b, Vector3 c)>();
        foreach (var mesh in model.Meshes) {
            var verts = mesh.Vertices;
            var idx = mesh.Indices;
            if (verts == null || idx == null || verts.Length == 0 || idx.Length < 3)
                continue;
            for (var i = 0; i + 2 < idx.Length; i += 3) {
                var p0 = verts[idx[i]].Position;
                var p1 = verts[idx[i + 1]].Position;
                var p2 = verts[idx[i + 2]].Position;
                if (p0 == null || p1 == null || p2 == null)
                    continue;
                tris.Add((new Vector3(p0.Value.X, p0.Value.Y, p0.Value.Z),
                          new Vector3(p1.Value.X, p1.Value.Y, p1.Value.Z),
                          new Vector3(p2.Value.X, p2.Value.Y, p2.Value.Z)));
            }
        }
        if (tris.Count == 0)
            return null;

        var minX = tris.Min(t => Math.Min(t.a.X, Math.Min(t.b.X, t.c.X)));
        var maxX = tris.Max(t => Math.Max(t.a.X, Math.Max(t.b.X, t.c.X)));
        var minY = tris.Min(t => Math.Min(t.a.Y, Math.Min(t.b.Y, t.c.Y)));
        var maxY = tris.Max(t => Math.Max(t.a.Y, Math.Max(t.b.Y, t.c.Y)));
        var range = Math.Max(maxX - minX, maxY - minY);
        if (range < 1e-6f)
            return null;
        var scale = (size - 8) / range;
        var cx = (minX + maxX) / 2f;
        var cy = (minY + maxY) / 2f;

        var px = new byte[size * size * 4]; // transparent
        var zb = new float[size * size];
        for (var i = 0; i < zb.Length; i++)
            zb[i] = float.MaxValue;

        var light = Vector3.Normalize(new Vector3(0.4f, 0.8f, 0.45f));

        foreach (var (a, b, c) in tris) {
            var n = Vector3.Cross(b - a, c - a);
            var nl = n.Length();
            if (nl < 1e-9f)
                continue;
            n /= nl;
            var shade = Math.Clamp(Vector3.Dot(n, light), 0f, 1f) * 0.75f + 0.25f;
            // hash a stable color per triangle from the normal
            var r = 0.45f + 0.5f * MathF.Abs(MathF.Sin(n.X * 12.9898f));
            var g = 0.45f + 0.5f * MathF.Abs(MathF.Sin(n.Y * 78.233f));
            var bl = 0.45f + 0.5f * MathF.Abs(MathF.Sin(n.Z * 37.719f));

            var ax = (a.X - cx) * scale + size / 2f; var ay = size / 2f - (a.Y - cy) * scale; var az = a.Z;
            var bx = (b.X - cx) * scale + size / 2f; var by = size / 2f - (b.Y - cy) * scale; var bz = b.Z;
            var cxx = (c.X - cx) * scale + size / 2f; var cyy = size / 2f - (c.Y - cy) * scale; var cz = c.Z;

            var minBx = (int)MathF.Floor(Math.Min(ax, Math.Min(bx, cxx)));
            var maxBx = (int)MathF.Ceiling(Math.Max(ax, Math.Max(bx, cxx)));
            var minBy = (int)MathF.Floor(Math.Min(ay, Math.Min(by, cyy)));
            var maxBy = (int)MathF.Ceiling(Math.Max(ay, Math.Max(by, cyy)));
            var d = (bx - ax) * (cyy - ay) - (cxx - ax) * (by - ay);
            if (MathF.Abs(d) < 1e-9f)
                continue;
            for (var y = Math.Max(0, minBy); y <= Math.Min(size - 1, maxBy); y++) {
                for (var x = Math.Max(0, minBx); x <= Math.Min(size - 1, maxBx); x++) {
                    var w0 = ((bx - ax) * (y - ay) - (x - ax) * (by - ay)) / d;
                    var w1 = ((cxx - bx) * (y - by) - (x - bx) * (cyy - by)) / d;
                    var w2 = 1f - w0 - w1;
                    if (w0 < 0 || w1 < 0 || w2 < 0)
                        continue;
                    var z = w0 * az + w1 * bz + w2 * cz;
                    var pi = y * size + x;
                    if (z >= zb[pi])
                        continue;
                    zb[pi] = z;
                    var o = pi * 4;
                    px[o] = (byte)Math.Clamp(r * shade * 255f, 0, 255);
                    px[o + 1] = (byte)Math.Clamp(g * shade * 255f, 0, 255);
                    px[o + 2] = (byte)Math.Clamp(bl * shade * 255f, 0, 255);
                    px[o + 3] = 255;
                }
            }
        }

        return Service.TextureProvider.CreateFromRaw(RawImageSpecification.Rgba32(size, size), px);
    }
}
