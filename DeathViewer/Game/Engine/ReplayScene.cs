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
    private bool levelReady;
    /// <summary>Lowest world Z of placed level parts (render Y), if the level loaded.</summary>
    public float LevelFloorZ = float.MaxValue;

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
            var cx = Replay.Actors.Count > 0 ? Replay.Actors.Average(a => a.X) : 0f;
            var cy = Replay.Actors.Count > 0 ? Replay.Actors.Average(a => a.Y) : 0f;
            const float keepRadius = 220f;
            var minZ = float.MaxValue;

            foreach (var p in placements) {
                var dx = p.Pos.X - cx; var dy = p.Pos.Y - cy;
                if (dx * dx + dy * dy > keepRadius * keepRadius) continue;
                minZ = Math.Min(minZ, p.Pos.Z);
                if (!levelMdlCache.TryGetValue(p.ModelPath, out var meshes)) {
                    try { meshes = Assets.LoadMdl(p.ModelPath); } catch { meshes = null; }
                    levelMdlCache[p.ModelPath] = meshes;
                }
                if (meshes is not { Length: > 0 }) continue;
                // v_render = v_model * S * R * T * M_map   (row-vector convention)
                var place = Matrix4x4.CreateScale(p.Scale)
                    * Matrix4x4.CreateFromYawPitchRoll(p.Rot.Y, p.Rot.X, p.Rot.Z)
                    * Matrix4x4.CreateTranslation(p.Pos)
                    * WorldToRenderMat;
                foreach (var m in meshes)
                    levelParts.Add((new[] { m }, place));
            }
            if (minZ != float.MaxValue) LevelFloorZ = minZ;
        } catch (Exception) { /* level is best-effort */ }
    }

    public void Render(SwRenderer r, uint ms) {
        InitLevel();
        InitGround();
        r.Clear(24, 26, 34);
        r.UpdateCamera();

        // real dungeon level geometry placed by bg.lgb
        foreach (var (meshes, lw) in levelParts)
            foreach (var m in meshes) {
                var tex = m.TexturePath != null ? Tex(m.TexturePath) : null;
                r.DrawMesh(m, lw, tex);
            }

        // ground plane: quad spanning the full map image, textured with the game's map
        if (groundTex != null) {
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
            if (meshes is { Length: > 0 }) {
                foreach (var m in meshes) {
                    var tex = m.TexturePath != null ? Tex(m.TexturePath) : null;
                    // mdl model space is already Y-up; just rotate to heading and translate
                    r.DrawMesh(m, world, tex, dead ? new Vector3(0.6f, 0.6f, 0.65f) : null);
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
