using System.Numerics;

namespace DeathViewer.Game.Engine;

/// <summary>Asset access abstraction so the engine core stays Dalamud-free and headless-testable.</summary>
public interface IAssetSource {

    /// <summary>Load an .mdl into bind-pose meshes (TexturePath set to the diffuse .tex game path). Returns null if unavailable.</summary>
    Mesh[]? LoadMdl(string path);
    /// <summary>Load a .tex into RGBA. Returns null if unavailable.</summary>
    SwTexture? LoadTex(string path);
    /// <summary>Raw file bytes (for .lgb/.lvb layout files). Returns null if unavailable.</summary>
    byte[]? GetRaw(string path);
    /// <summary>Map texture for a territory map row (e.g. row 864, id "z5d2/01"), plus world mapping params from the Map sheet.</summary>
    (SwTexture? tex, float sizeFactor, float offX, float offY) LoadMapImage(uint mapRowId, string territoryBg, string mapId);
    /// <summary>Resolve the sqpack .mdl path for an actor (NPC via ModelChara row, player via customize tribe/sex).</summary>
    string? ResolveModelPath(DatActor a);
}

/// <summary>
/// Builds and renders the 3D scene for a .dat replay at a given timestamp using the
/// software renderer: textured ground plane from the game's own map image, one mesh per
/// actor (real .mdl for NPCs and players), positioned by the replay's position tracks.
///
/// FFXIV world axes: X/Y are the ground plane, Z is height. The renderer is Y-up, so world
/// (x, y, z) maps to render (x, z, y).
/// </summary>
public sealed class ReplayScene {

    public DatReplay Replay = null!;
    public IAssetSource Assets = null!;

    // ground
    private SwTexture? groundTex;
    private float sizeFactor = 100f, mapOffX, mapOffY; // from the Map sheet row
    private float mapWorldExtent = 2048f; // world units spanned by the full 2048px map image
    private bool groundReady;

    // caches
    private readonly Dictionary<uint, Mesh[]?> actorMeshes = new();
    private readonly Dictionary<string, SwTexture?> texCache = new();
    private readonly Dictionary<string, Mesh[]?> levelMdlCache = new();
    private readonly List<(Mesh[] meshes, Matrix4x4 world)> levelParts = new();
    private readonly List<(Vector3 Min, Vector3 Max)> levelBoxes = new();
    private bool levelReady;
    /// <summary>Lowest world Z of placed level parts (render Y), if the level loaded.</summary>
    public float LevelFloorZ = float.MaxValue;
    /// <summary>Vertical (render-Y) offset applied to all level parts so the level floor aligns with the actors' height.</summary>
    public float LevelZOffset;

    public uint TerritoryMapRowId;
    public string TerritoryBg = "";
    public string MapId = "";
    /// <summary>Render the real dungeon level .mdl (bg/&lt;territoryBg&gt;.mdl) under the actors.</summary>
    public bool RenderLevelBg = true;

    /// <summary>World Z of the ground plane (FFXIV Z is height). Defaults to the lowest actor.</summary>
    public float GroundZ;

    public void InitGround() {
        if (groundReady) return;
        groundReady = true;
        try {
            var (tex, sf, offX, offY) = Assets.LoadMapImage(TerritoryMapRowId, TerritoryBg, MapId);
            groundTex = tex;
            if (sf > 0) sizeFactor = sf;
            mapOffX = offX; mapOffY = offY;
            if (tex != null)
                mapWorldExtent = tex.W * 100f / sizeFactor;
        } catch { }
        if (Replay.Actors.Count > 0)
            GroundZ = Replay.Actors.Min(a => a.Z);
        if (LevelFloorZ != float.MaxValue)
            GroundZ = Math.Min(GroundZ, LevelFloorZ);
    }

    private SwTexture? Tex(string path) {
        if (texCache.TryGetValue(path, out var t)) return t;
        t = Assets.LoadTex(path);
        texCache[path] = t;
        return t;
    }

    private Mesh[]? ModelFor(DatActor a) {
        if (actorMeshes.TryGetValue(a.EntityId, out var m)) return m;
        try {
            var path = Assets.ResolveModelPath(a);
            m = path != null ? Assets.LoadMdl(path) : null;
        } catch { m = null; }
        actorMeshes[a.EntityId] = m;
        return m;
    }

    /// <summary>World (x, y ground, z up) -> renderer (x, z, y) with Y up.</summary>
    public static Vector3 WorldToRender(float x, float y, float z) => new(x, z, y);

    /// <summary>World position -> map image UV (0..1). Map sheet: px = 1024 + (world + Offset) * SizeFactor / 100.</summary>
    public Vector2 WorldToMapUv(float wx, float wy) {
        var u = (1024f + (wx + mapOffX) * sizeFactor / 100f) / 2048f;
        var v = (1024f + (wy + mapOffY) * sizeFactor / 100f) / 2048f;
        return new Vector2(u, v);
    }

    // world (x, y ground, z up) -> render (x, z, y): row-vector matrix swapping Y/Z
    private static readonly Matrix4x4 WorldToRenderMat = new() {
        M11 = 1, M23 = 1, M32 = 1, M44 = 1,
    };

    private void InitLevel() {
        if (levelReady) return;
        levelReady = true;
        if (!RenderLevelBg || string.IsNullOrEmpty(TerritoryBg)) return;
        try {
            // bg/<territoryBg up to last '/'>/bg.lgb  (e.g. bg/ex4/05_zon_z5/dun/z5d2/level/bg.lgb)
            var slash = TerritoryBg.LastIndexOf('/');
            var lgbPath = slash > 0 ? $"bg/{TerritoryBg[..slash]}/bg.lgb" : $"bg/{TerritoryBg}/bg.lgb";
            var raw = Assets.GetRaw(lgbPath);
            if (raw == null) return;
            var placements = LgbParser.Parse(raw);
            if (placements.Count == 0) return;

            // keep only parts near the fight (actor cluster) so software rendering stays fast
            // actor ground coords are (X, Z); height is Y. lgb ground coords are (Pos.X, Pos.Y); height is Pos.Z.
            // .dat actor pos is FFXIV Z-up: (X, Y) = ground plane, Z = height
            var cx = Replay.Actors.Count > 0 ? Replay.Actors.Average(a => a.X) : 0f;
            var cy = Replay.Actors.Count > 0 ? Replay.Actors.Average(a => a.Y) : 0f;
            const float keepRadius = 220f;
            var minZ = float.MaxValue;

            // pass 1: keep placements near the fight and load their meshes
            var kept = new List<(LgbPlacement P, Mesh[] Meshes)>();
            foreach (var p in placements) {
                var dx = p.Pos.X - cx; var dy = p.Pos.Y - cy;
                if (dx * dx + dy * dy > keepRadius * keepRadius) continue;
                minZ = Math.Min(minZ, p.Pos.Z);
                if (!levelMdlCache.TryGetValue(p.ModelPath, out var meshes)) {
                    try { meshes = Assets.LoadMdl(p.ModelPath); } catch { meshes = null; }
                    levelMdlCache[p.ModelPath] = meshes;
                }
                if (meshes is not { Length: > 0 }) continue;
                kept.Add((p, meshes));
            }

            // Align level height with the actors: the walking surface of an lgb placement is
            // origin.Z + modelTopY * scale (models are Y-up, world is Z-up). Pick the highest surface
            // below the actor median height that is close to an actor in ground X/Y, then shift the
            // whole level so that surface sits exactly at actor height.
            if (Replay.Actors.Count > 0) {
                var az = Replay.Actors.Select(a => a.Z).OrderBy(v => v).ElementAt(Replay.Actors.Count / 2);
                float bestFloor = float.NegativeInfinity;
                foreach (var (q, mm) in kept) {
                    var topY = mm.Max(m => m.Verts.Length > 0 ? m.Verts.Max(v => v.Y) : 0f);
                    var surfaceZ = q.Pos.Z + topY * q.Scale.Y;
                    if (surfaceZ > az + 5f) continue;
                    var dmin = Replay.Actors.Min(a => {
                        var ddx = q.Pos.X - a.X; var ddy = q.Pos.Y - a.Y; return ddx * ddx + ddy * ddy;
                    });
                    if (dmin > 40f * 40f) continue;
                    if (surfaceZ > bestFloor) bestFloor = surfaceZ;
                }
                LevelZOffset = float.IsFinite(bestFloor) ? az - bestFloor : 0f;
            } else LevelZOffset = 0f;

            // pass 2: build world matrices with the final height alignment
            foreach (var (p, meshes) in kept) {
                // v_render = v_model * S * R * T * M_map   (row-vector convention)
                var place = Matrix4x4.CreateScale(p.Scale)
                    * Matrix4x4.CreateFromYawPitchRoll(p.Rot.Y, p.Rot.X, p.Rot.Z)
                    * Matrix4x4.CreateTranslation(p.Pos)
                    * WorldToRenderMat
                    * Matrix4x4.CreateTranslation(0, LevelZOffset, 0);
                foreach (var m in meshes) {
                    levelParts.Add((new[] { m }, place));
                    // world-space AABB for camera occlusion tests
                    if (m.Verts.Length > 0) {
                        var mn = new Vector3(float.MaxValue); var mx = new Vector3(float.MinValue);
                        foreach (var v in m.Verts) {
                            var w = Vector3.Transform(v, place);
                            mn = Vector3.Min(mn, w); mx = Vector3.Max(mx, w);
                        }
                        levelBoxes.Add((mn, mx));
                    }
                }
            }
            if (minZ != float.MaxValue) LevelFloorZ = minZ;
        } catch (Exception) { /* level is best-effort */ }
    }

    /// <summary>Count level-geometry AABBs intersected by the segment a->b (camera occlusion test).</summary>
    public int OcclusionScore(Vector3 a, Vector3 b) {
        var d = b - a;
        var len = d.Length();
        if (len < 1e-4f) return 0;
        var dir = d / len;
        var hits = 0;
        foreach (var (mn, mx) in levelBoxes) {
            // slab test
            var t0 = 0f; var t1 = len;
            var ok = true;
            for (var i = 0; i < 3; i++) {
                var av = i == 0 ? a.X : i == 1 ? a.Y : a.Z;
                var dv = i == 0 ? dir.X : i == 1 ? dir.Y : dir.Z;
                var lo = i == 0 ? mn.X : i == 1 ? mn.Y : mn.Z;
                var hi = i == 0 ? mx.X : i == 1 ? mx.Y : mx.Z;
                if (MathF.Abs(dv) < 1e-8f) {
                    if (av < lo || av > hi) { ok = false; break; }
                } else {
                    var ta = (lo - av) / dv; var tb = (hi - av) / dv;
                    if (ta > tb) (ta, tb) = (tb, ta);
                    t0 = MathF.Max(t0, ta); t1 = MathF.Min(t1, tb);
                    if (t0 > t1) { ok = false; break; }
                }
            }
            if (ok) hits++;
        }
        return hits;
    }

    public void Render(SwRenderer r, uint ms) {
        InitLevel();
        InitGround();
        r.ClearSky();
        r.UpdateCamera();

        // real dungeon level geometry placed by bg.lgb
        foreach (var (meshes, lw) in levelParts)
            foreach (var m in meshes) {
                var tex = m.TexturePath != null ? Tex(m.TexturePath) : null;
                r.DrawMesh(m, lw, tex);
            }

        // ground plane: quad spanning the full map image, textured with the game's map
        // (skipped when real level geometry is present — the level has its own floor)
        if (groundTex != null && levelParts.Count == 0) {
            var half = mapWorldExtent / 2f;
            // world coords of the map image corners: px 0..2048 -> world = (px-1024)*100/sf - offset
            var x0 = -1024f * 100f / sizeFactor - mapOffX;
            var x1 = 1024f * 100f / sizeFactor - mapOffX;
            var y0 = -1024f * 100f / sizeFactor - mapOffY; // world Y
            var y1 = 1024f * 100f / sizeFactor - mapOffY;
            var mesh = new Mesh {
                Verts = [
                    WorldToRender(x0, y0, GroundZ), WorldToRender(x1, y0, GroundZ),
                    WorldToRender(x1, y1, GroundZ), WorldToRender(x0, y1, GroundZ)],
                Normals = [Vector3.UnitY, Vector3.UnitY, Vector3.UnitY, Vector3.UnitY],
                Uv = [new Vector2(0, 0), new Vector2(1, 0), new Vector2(1, 1), new Vector2(0, 1)],
                Indices = [0, 2, 1, 0, 3, 2],
            };
            r.DrawMesh(mesh, Matrix4x4.Identity, groundTex);
        }

        // actors
        foreach (var a in Replay.Actors) {
            if (a.SpawnMs > ms) continue;
            var pos = Replay.GetPosAt(a.EntityId, ms) ?? (a.X, a.Y, a.Z, a.Heading);
            var dead = a.DeathMs is { } d && d <= ms;
            var w = WorldToRender(pos.x, pos.y, pos.z);
            var world = Matrix4x4.CreateRotationY(-pos.rot) * Matrix4x4.CreateTranslation(w);
            var meshes = ModelFor(a);
            // ground ring marker so every actor is clearly visible
            var ringColor = dead ? new Vector3(0.5f, 0.5f, 0.55f) : a.IsPlayer ? new Vector3(0.35f, 0.6f, 1f) : new Vector3(1f, 0.35f, 0.3f);
            var ring = MakeRing(a.IsPlayer ? 0.9f : 1.3f);
            r.DrawMesh(ring, Matrix4x4.CreateTranslation(w + new Vector3(0, 0.05f, 0)), null, ringColor);

            // beacon above the head so every actor reads clearly in the replay
            r.DrawBillboard(w + new Vector3(0, 2.6f, 0), 0.55f, null,
                dead ? new Vector3(0.6f, 0.6f, 0.65f) : a.IsPlayer ? new Vector3(0.45f, 0.7f, 1.3f) : new Vector3(1.35f, 0.5f, 0.45f));

            // players: procedural base body (the .dat has no equipment), tinted skin/cloth
            if (a.IsPlayer && !dead) {
                var skin = new Vector3(0.85f, 0.68f, 0.55f);
                r.DrawMesh(MakeHumanoid(), world, null, skin);
            }

            if (meshes is { Length: > 0 }) {
                foreach (var m in meshes) {
                    var tex = m.TexturePath != null ? Tex(m.TexturePath) : null;
                    // brighten actors so they read clearly against the dungeon
                    var tint = dead ? new Vector3(0.6f, 0.6f, 0.65f)
                        : a.IsPlayer ? new Vector3(1.25f, 1.25f, 1.3f)
                        : new Vector3(1.3f, 0.95f, 0.9f);
                    r.DrawMesh(m, world, tex, tint);
                }
            } else {
                // stand-in: a small box
                var s = a.IsPlayer ? 0.9f : 1.4f;
                var box = MakeBox(s, s * 2f, s);
                r.DrawMesh(box, world, null, dead ? new Vector3(0.5f, 0.5f, 0.55f) :
                    a.IsPlayer ? new Vector3(0.4f, 0.65f, 1f) : new Vector3(1f, 0.45f, 0.4f));
            }
        }
    }

    private static Mesh MakeRing(float radius) {
        const int seg = 24;
        var verts = new Vector3[seg];
        var idx = new int[seg * 3];
        for (var i = 0; i < seg; i++) {
            var a = i * MathF.PI * 2f / seg;
            verts[i] = new Vector3(MathF.Cos(a) * radius, 0, MathF.Sin(a) * radius);
            var j = (i + 1) % seg;
            idx[i * 3] = seg; idx[i * 3 + 1] = i; idx[i * 3 + 2] = j; // center fan
        }
        var all = new Vector3[seg + 1];
        Array.Copy(verts, all, seg);
        all[seg] = Vector3.Zero;
        var norms = new Vector3[seg + 1];
        for (var i = 0; i <= seg; i++) norms[i] = Vector3.UnitY;
        return new Mesh { Verts = all, Normals = norms, Uv = new Vector2[seg + 1], Indices = idx };
    }

    /// <summary>Procedural full humanoid (~1.8 m) used as the base body for players, since the
    /// .dat carries customize data but not the equipped armor pieces.</summary>
    private static Mesh MakeHumanoid() {
        var parts = new[] {
            (0.44f, 0.95f, 0.26f, new Vector3(0, 0.475f, 0)),      // legs
            (0.52f, 0.62f, 0.30f, new Vector3(0, 1.26f, 0)),        // torso base
            (0.13f, 0.72f, 0.13f, new Vector3(-0.33f, 1.22f, 0)),   // arm L
            (0.13f, 0.72f, 0.13f, new Vector3(0.33f, 1.22f, 0)),    // arm R
            (0.26f, 0.30f, 0.26f, new Vector3(0, 1.72f, 0)),        // head
        };
        var verts = new List<Vector3>(); var norms = new List<Vector3>(); var uvs = new List<Vector2>(); var idx = new List<int>();
        foreach (var (w, h, d, c) in parts) {
            var b = MakeBox(w, h, d);
            var baseIdx = verts.Count;
            for (var i = 0; i < b.Verts.Length; i++) {
                verts.Add(b.Verts[i] + new Vector3(c.X, c.Y - h / 2f + 0f, c.Z) + new Vector3(0, 0, 0));
                // MakeBox spans y 0..h, so shift so the part is centered at c.Y
                verts[^1] = b.Verts[i] + new Vector3(c.X, c.Y - h / 2f, c.Z);
                norms.Add(b.Normals[i]); uvs.Add(Vector2.Zero);
            }
            foreach (var ii in b.Indices) idx.Add(baseIdx + ii);
        }
        return new Mesh { Verts = verts.ToArray(), Normals = norms.ToArray(), Uv = uvs.ToArray(), Indices = idx.ToArray() };
    }

    private static Mesh MakeBox(float w, float h, float d) {
        var x = w / 2; var y0 = 0f; var y1 = h; var z = d / 2;
        Vector3[] v = [
            new(-x, y0, -z), new(x, y0, -z), new(x, y1, -z), new(-x, y1, -z),
            new(-x, y0, z), new(x, y0, z), new(x, y1, z), new(-x, y1, z)];
        var norms = new Vector3[8];
        int[] idx = [0,2,1, 0,3,2, 4,5,6, 4,6,7, 0,1,5, 0,5,4, 2,3,7, 2,7,6, 1,2,6, 1,6,5, 0,4,7, 0,7,3];
        return new Mesh { Verts = v, Normals = norms, Uv = new Vector2[8], Indices = idx };
    }
}
