using System.Numerics;

namespace DeathViewer.Game.Engine;

/// <summary>A triangle mesh in bind pose.</summary>
public sealed class Mesh {
    public Vector3[] Verts = [];
    public Vector3[] Normals = [];
    public Vector2[] Uv = [];
    public int[] Indices = [];
    public string? TexturePath;
}

/// <summary>A decoded RGBA texture.</summary>
public sealed class SwTexture {
    public int W, H;
    public byte[] Rgba = [];
    public SwTexture(int w, int h, byte[] rgba) { W = w; H = h; Rgba = rgba; }
    public (byte r, byte g, byte b, byte a) Sample(float u, float v) {
        if (W <= 0 || H <= 0 || Rgba.Length < W * H * 4) return (255, 255, 255, 255);
        u = u - MathF.Floor(u); v = v - MathF.Floor(v);
        var x = (int)(u * W) % W; if (x < 0) x += W;
        var y = (int)(v * H) % H; if (y < 0) y += H;
        var o = (y * W + x) * 4;
        return (Rgba[o], Rgba[o + 1], Rgba[o + 2], Rgba[o + 3]);
    }
}

/// <summary>
/// Pure-C# software rasterizer used by the in-plugin .dat replay engine.
/// No GPU / no Dalamud dependency, so the exact same code renders inside the
/// plugin (drawn into an ImGui image) and in the headless test harness (PNG out).
/// </summary>
public sealed class SwRenderer {
    public int W, H;
    public byte[] Pix;   // RGBA
    public float[] Z;    // depth buffer

    public Vector3 CamPos;
    public float Yaw, Pitch, FovDeg = 60f;

    private Matrix4x4 viewProj;
    private Vector3 lightDir = Vector3.Normalize(new Vector3(0.45f, 0.8f, 0.35f));

    public SwRenderer(int w, int h) { W = w; H = h; Pix = new byte[w * h * 4]; Z = new float[w * h]; }

    public void Clear(byte r, byte g, byte b) {
        for (var i = 0; i < W * H; i++) {
            var o = i * 4;
            Pix[o] = r; Pix[o + 1] = g; Pix[o + 2] = b; Pix[o + 3] = 255;
            Z[i] = float.MaxValue;
        }
    }

    // vertical-gradient sky (dungeon backdrop)
    public Vector3 SkyTop = new(30, 10, 16);
    public Vector3 SkyBottom = new(96, 34, 40);
    public float FogStart = 120f, FogEnd = 420f;
    public Vector3 FogColor = new(60, 22, 28);

    public void ClearSky() {
        for (var y = 0; y < H; y++) {
            var t = y / (float)(H - 1);
            var r = SkyTop.X + (SkyBottom.X - SkyTop.X) * t;
            var g = SkyTop.Y + (SkyBottom.Y - SkyTop.Y) * t;
            var b = SkyTop.Z + (SkyBottom.Z - SkyTop.Z) * t;
            for (var x = 0; x < W; x++) {
                var o = (y * W + x) * 4;
                Pix[o] = (byte)Math.Clamp(r, 0, 255);
                Pix[o + 1] = (byte)Math.Clamp(g, 0, 255);
                Pix[o + 2] = (byte)Math.Clamp(b, 0, 255);
                Pix[o + 3] = 255;
                Z[y * W + x] = float.MaxValue;
            }
        }
    }

    public void UpdateCamera() {
        var cp = MathF.Cos(Pitch); var sp = MathF.Sin(Pitch);
        var cy = MathF.Cos(Yaw); var sy = MathF.Sin(Yaw);
        var fwd = new Vector3(-sy * cp, sp, -cy * cp); // yaw=0 looks -Z... wait: use +Z convention below
        // Use convention: forward = (sin(yaw)*cos(pitch), sin(pitch), cos(yaw)*cos(pitch))
        fwd = new Vector3(sy * cp, sp, cy * cp);
        var f = Vector3.Normalize(fwd);
        var up0 = Vector3.UnitY;
        var r = Vector3.Normalize(Vector3.Cross(up0, f));
        var u = Vector3.Cross(f, r);
        var view = Matrix4x4.CreateLookAt(CamPos, CamPos + f, u);
        var proj = Matrix4x4.CreatePerspectiveFieldOfView(FovDeg * MathF.PI / 180f, (float)W / H, 0.1f, 4000f);
        viewProj = view * proj;
    }

    /// <summary>Draw a mesh with a world transform. Texture may be null (flat grey).</summary>
    public void DrawMesh(Mesh mesh, Matrix4x4 world, SwTexture? tex, Vector3? tint = null) {
        if (mesh.Verts.Length == 0 || mesh.Indices.Length < 3) return;
        var wvp = world * viewProj;
        var n = mesh.Verts.Length;
        var sx = new float[n]; var sy = new float[n]; var sz = new float[n]; var sw = new float[n];
        var nx = new float[n]; var ny = new float[n]; var nz = new float[n];
        var inv = Matrix4x4.Invert(world, out var wInv) ? wInv : Matrix4x4.Identity;
        var normalMat = Matrix4x4.Transpose(inv);
        for (var i = 0; i < n; i++) {
            var v = mesh.Verts[i];
            var p = Vector4.Transform(new Vector4(v, 1f), wvp);
            sx[i] = p.X; sy[i] = p.Y; sz[i] = p.Z; sw[i] = p.W;
            if (mesh.Normals.Length == n) {
                var nv = Vector3.TransformNormal(mesh.Normals[i], normalMat);
                nx[i] = nv.X; ny[i] = nv.Y; nz[i] = nv.Z;
            } else { nx[i] = 0; ny[i] = 1; nz[i] = 0; }
        }
        var idx = mesh.Indices;
        for (var i = 0; i + 2 < idx.Length; i += 3) {
            var i0 = idx[i]; var i1 = idx[i + 1]; var i2 = idx[i + 2];
            if (i0 >= n || i1 >= n || i2 >= n) continue;
            if (sw[i0] <= 0 || sw[i1] <= 0 || sw[i2] <= 0) continue;
            var x0 = sx[i0] / sw[i0] * (W / 2f) + W / 2f;
            var y0 = -sy[i0] / sw[i0] * (H / 2f) + H / 2f;
            var x1 = sx[i1] / sw[i1] * (W / 2f) + W / 2f;
            var y1 = -sy[i1] / sw[i1] * (H / 2f) + H / 2f;
            var x2 = sx[i2] / sw[i2] * (W / 2f) + W / 2f;
            var y2 = -sy[i2] / sw[i2] * (H / 2f) + H / 2f;
            // backface cull in screen space
            var area = (x1 - x0) * (y2 - y0) - (x2 - x0) * (y1 - y0);
            if (area <= 0) continue;
            // world normal for lighting (average of vertex normals)
            var wnx = nx[i0] + nx[i1] + nx[i2];
            var wny = ny[i0] + ny[i1] + ny[i2];
            var wnz = nz[i0] + nz[i1] + nz[i2];
            var wl = MathF.Sqrt(wnx * wnx + wny * wny + wnz * wnz);
            var shade = 1f;
            if (wl > 1e-6f) {
                wnx /= wl; wny /= wl; wnz /= wl;
                var ndl = wnx * lightDir.X + wny * lightDir.Y + wnz * lightDir.Z;
                var hemi = 0.5f + 0.5f * wny;
                shade = Math.Clamp(0.38f * hemi + 0.72f * Math.Max(0f, ndl) + 0.22f, 0f, 1f);
            }
            var z0 = sz[i0] / sw[i0]; var z1 = sz[i1] / sw[i1]; var z2 = sz[i2] / sw[i2];
            RasterTri(x0, y0, z0, x1, y1, z1, x2, y2, z2,
                sw[i0], sw[i1], sw[i2],
                mesh.Uv.Length == n ? mesh.Uv[i0] : Vector2.Zero,
                mesh.Uv.Length == n ? mesh.Uv[i1] : Vector2.Zero,
                mesh.Uv.Length == n ? mesh.Uv[i2] : Vector2.Zero,
                tex, shade, tint);
        }
    }

    private void RasterTri(float x0, float y0, float z0, float x1, float y1, float z1, float x2, float y2, float z2,
        float d0, float d1, float d2,
        Vector2 uv0, Vector2 uv1, Vector2 uv2, SwTexture? tex, float shade, Vector3? tint) {
        var minX = (int)MathF.Floor(Math.Min(x0, Math.Min(x1, x2)));
        var maxX = (int)MathF.Ceiling(Math.Max(x0, Math.Max(x1, x2)));
        var minY = (int)MathF.Floor(Math.Min(y0, Math.Min(y1, y2)));
        var maxY = (int)MathF.Ceiling(Math.Max(y0, Math.Max(y1, y2)));
        var d = (x1 - x0) * (y2 - y0) - (x2 - x0) * (y1 - y0);
        if (MathF.Abs(d) < 1e-9f) return;
        var tr = tint.HasValue ? tint.Value.X : 1f;
        var tg = tint.HasValue ? tint.Value.Y : 1f;
        var tb = tint.HasValue ? tint.Value.Z : 1f;
        for (var y = Math.Max(0, minY); y <= Math.Min(H - 1, maxY); y++) {
            for (var x = Math.Max(0, minX); x <= Math.Min(W - 1, maxX); x++) {
                var w0 = ((x1 - x0) * (y - y0) - (x - x0) * (y1 - y0)) / d;
                var w1 = ((x2 - x1) * (y - y1) - (x - x1) * (y2 - y1)) / d;
                var w2 = 1f - w0 - w1;
                if (w0 < -1e-4f || w1 < -1e-4f || w2 < -1e-4f) continue;
                var z = w0 * z0 + w1 * z1 + w2 * z2;
                var pi = y * W + x;
                if (z >= Z[pi]) continue;
                Z[pi] = z;
                var depth = w0 * d0 + w1 * d1 + w2 * d2;
                var fog = Math.Clamp((depth - FogStart) / (FogEnd - FogStart), 0f, 1f);
                byte r, g, b;
                if (tex != null) {
                    var u = w0 * uv0.X + w1 * uv1.X + w2 * uv2.X;
                    var v = w0 * uv0.Y + w1 * uv1.Y + w2 * uv2.Y;
                    var c = tex.Sample(u, v);
                    r = (byte)Math.Clamp(c.r * shade * tr, 0, 255);
                    g = (byte)Math.Clamp(c.g * shade * tg, 0, 255);
                    b = (byte)Math.Clamp(c.b * shade * tb, 0, 255);
                } else {
                    r = (byte)Math.Clamp(170 * shade * tr, 0, 255);
                    g = (byte)Math.Clamp(170 * shade * tg, 0, 255);
                    b = (byte)Math.Clamp(180 * shade * tb, 0, 255);
                }
                if (fog > 0f) {
                    r = (byte)(r + (FogColor.X - r) * fog);
                    g = (byte)(g + (FogColor.Y - g) * fog);
                    b = (byte)(b + (FogColor.Z - b) * fog);
                }
                var o = pi * 4;
                Pix[o] = r; Pix[o + 1] = g; Pix[o + 2] = b; Pix[o + 3] = 255;
            }
        }
    }

    /// <summary>Draw a camera-facing textured quad (billboard) at a world position.</summary>
    public void DrawBillboard(Vector3 pos, float size, SwTexture? tex, Vector3? tint = null) {
        // build camera-aligned quad
        var cp = MathF.Cos(Pitch); var sp = MathF.Sin(Pitch);
        var cy = MathF.Cos(Yaw); var sy = MathF.Sin(Yaw);
        var fwd = Vector3.Normalize(new Vector3(sy * cp, sp, cy * cp));
        var right = Vector3.Normalize(Vector3.Cross(Vector3.UnitY, fwd));
        var up = Vector3.Cross(fwd, right);
        var h = size / 2f;
        var mesh = new Mesh {
            Verts = [pos - right * h - up * h, pos + right * h - up * h, pos + right * h + up * h, pos - right * h + up * h],
            Normals = [fwd, fwd, fwd, fwd],
            Uv = [new Vector2(0, 1), new Vector2(1, 1), new Vector2(1, 0), new Vector2(0, 0)],
            Indices = [0, 1, 2, 0, 2, 3],
        };
        DrawMesh(mesh, Matrix4x4.Identity, tex, tint);
    }
}
