using System.Numerics;

namespace DeathViewer.Game.Engine;

/// <summary>Asset access abstraction so the engine core stays Dalamud-free and headless-testable.</summary>
public interface IAssetSource {

    /// <summary>Load an .mdl into bind-pose meshes (TexturePath set to the diffuse .tex game path). Returns null if unavailable.</summary>
    Mesh[]? LoadMdl(string path);
    /// <summary>Load a .tex into RGBA. Returns null if unavailable.</summary>
    SwTexture? LoadTex(string path);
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
    private Mesh[]? levelMeshes;
    private Vector3 levelOffset;
    private bool levelReady;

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

    private void InitLevel() {
        if (levelReady) return;
        levelReady = true;
        if (!RenderLevelBg || string.IsNullOrEmpty(TerritoryBg)) return;
        try {
            var path = $"bg/{TerritoryBg}.mdl";
            levelMeshes = Assets.LoadMdl(path);
            if (levelMeshes is not { Length: > 0 }) { levelMeshes = null; return; }
            // center the level's plan bbox on the actors' plan center; rest its base on the ground
            float mx0 = float.MaxValue, mx1 = float.MinValue, my0 = float.MaxValue, mz0 = float.MaxValue, mz1 = float.MinValue;
            foreach (var m in levelMeshes)
                foreach (var v in m.Verts) {
                    mx0 = Math.Min(mx0, v.X); mx1 = Math.Max(mx1, v.X);
                    my0 = Math.Min(my0, v.Y); mz0 = Math.Min(mz0, v.Z); mz1 = Math.Max(mz1, v.Z);
                }
            var aCx = Replay.Actors.Count > 0 ? Replay.Actors.Average(a => a.X) : 0f;
            var aCy = Replay.Actors.Count > 0 ? Replay.Actors.Average(a => a.Y) : 0f;
            // level mdl is Y-up like render space: model X = plan X, model Z = plan Y(ground), model Y = height
            levelOffset = new Vector3(aCx - (mx0 + mx1) / 2f, GroundZ - my0, aCy - (mz0 + mz1) / 2f);
        } catch { levelMeshes = null; }
    }

    public void Render(SwRenderer r, uint ms) {
        InitGround();
        InitLevel();
        r.Clear(24, 26, 34);
        r.UpdateCamera();

        // real dungeon level geometry (bg/&lt;territory&gt;.mdl from sqpack), placed under the actors
        if (levelMeshes != null) {
            var lw = Matrix4x4.CreateTranslation(levelOffset);
            foreach (var m in levelMeshes) {
                var tex = m.TexturePath != null ? Tex(m.TexturePath) : null;
                r.DrawMesh(m, lw, tex);
            }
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
