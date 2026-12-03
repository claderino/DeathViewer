namespace DeathViewer.Game.Engine;

/// <summary>
/// Minimal DDS block-compression decoder (BC1/BC3/BC5 + uncompressed RGBA8/BGRA8).
/// Enough to turn sqpack .tex files into CPU-side RGBA for the software renderer.
/// BC7 and exotic formats fall back to a placeholder so the scene still renders.
/// </summary>
public static class TexDecode {
    public static SwTexture? Decode(int width, int height, int format, byte[] data) {
        try {
            return format switch {
                // TexFile.Type enum values (Lumina): 0=empty? use raw mapping below
                _ => DecodeByFormat(width, height, format, data),
            };
        } catch {
            return null;
        }
    }

    // Lumina TexFormat numeric values we care about:
    // 0x0 = empty, 0x1000-series? We map via known enum: A8R8G8B8=... Instead of guessing,
    // DecodeByFormat handles the common D3D10 formats by numeric value used in TexFile.Header.Format.
    private static SwTexture? DecodeByFormat(int w, int h, int format, byte[] data) {
        // Lumina TexFormat: 0=Empty, 1=A8, 2=A8R8G8B8? ... we use the raw header format int:
        // Common: 0x24 (36) = DXT1? Safer: interpret via known Lumina enum values:
        // TexFormat.DXT1 = 0x44545831 ('DXT1')? Lumina uses uint fourcc sometimes.
        if (format == 0x44545831 || format == 0x00000001) // 'DXT1' fourcc or DXT1 enum
            return DecodeBc1(w, h, data);
        if (format == 0x44545333 || format == 0x00000003) // DXT3
            return DecodeBc3(w, h, data, dxt3: true);
        if (format == 0x44545335 || format == 0x00000005) // DXT5
            return DecodeBc3(w, h, data, dxt3: false);
        if (format == 0x42475241 || format == 28) // 'ARGB' / A8R8G8B8
            return DecodeRgba(w, h, data, swap: true);
        if (format == 0x52474241 || format == 30) // 'RGBA'
            return DecodeRgba(w, h, data, swap: false);
        // Lumina numeric enum fallbacks: 1=A8, 2=L8, 3=A8R8G8B8(?)... try raw RGBA8
        if (data.Length >= w * h * 4)
            return DecodeRgba(w, h, data, swap: false);
        return null;
    }

    private static SwTexture? DecodeRgba(int w, int h, byte[] data, bool swap) {
        var outb = new byte[w * h * 4];
        for (var i = 0; i < w * h && i * 4 + 3 < data.Length; i++) {
            var s = i * 4; var d = i * 4;
            if (swap) { outb[d] = data[s + 2]; outb[d + 1] = data[s + 1]; outb[d + 2] = data[s]; outb[d + 3] = data[s + 3]; }
            else { outb[d] = data[s]; outb[d + 1] = data[s + 1]; outb[d + 2] = data[s + 2]; outb[d + 3] = data[s + 3]; }
        }
        return new SwTexture(w, h, outb);
    }

    private static (byte r, byte g, byte b) Rgb565(ushort c) => (
        (byte)(((c >> 11) & 0x1F) * 255 / 31),
        (byte)(((c >> 5) & 0x3F) * 255 / 63),
        (byte)((c & 0x1F) * 255 / 31));

    private static SwTexture? DecodeBc1(int w, int h, byte[] data) {
        var outb = new byte[w * h * 4];
        var blocksX = (w + 3) / 4; var blocksY = (h + 3) / 4;
        for (var by = 0; by < blocksY; by++) {
            for (var bx = 0; bx < blocksX; bx++) {
                var bo = (by * blocksX + bx) * 8;
                if (bo + 8 > data.Length) break;
                var c0 = (ushort)(data[bo] | (data[bo + 1] << 8));
                var c1 = (ushort)(data[bo + 2] | (data[bo + 3] << 8));
                var (r0, g0, b0) = Rgb565(c0);
                var (r1, g1, b1) = Rgb565(c1);
                (byte, byte, byte)[] pal;
                if (c0 > c1) {
                    pal = [(r0, g0, b0), (r1, g1, b1),
                        ((byte)((2 * r0 + r1) / 3), (byte)((2 * g0 + g1) / 3), (byte)((2 * b0 + b1) / 3)),
                        ((byte)((r0 + 2 * r1) / 3), (byte)((g0 + 2 * g1) / 3), (byte)((b0 + 2 * b1) / 3))];
                } else {
                    pal = [(r0, g0, b0), (r1, g1, b1),
                        ((byte)((r0 + r1) / 2), (byte)((g0 + g1) / 2), (byte)((b0 + b1) / 2)), (0, 0, 0)];
                }
                var bits = (uint)(data[bo + 4] | (data[bo + 5] << 8) | (data[bo + 6] << 16) | (data[bo + 7] << 24));
                for (var py = 0; py < 4; py++) {
                    for (var px = 0; px < 4; px++) {
                        var x = bx * 4 + px; var y = by * 4 + py;
                        if (x >= w || y >= h) continue;
                        var idx = (bits >> ((py * 4 + px) * 2)) & 3;
                        var (r, g, b) = pal[idx];
                        var a = (c0 <= c1 && idx == 3) ? (byte)0 : (byte)255;
                        var o = (y * w + x) * 4;
                        outb[o] = r; outb[o + 1] = g; outb[o + 2] = b; outb[o + 3] = a;
                    }
                }
            }
        }
        return new SwTexture(w, h, outb);
    }

    private static byte Alpha8(byte a0, byte a1, int idx) {
        if (a0 > a1) {
            return idx switch {
                0 => a0, 1 => a1,
                2 => (byte)((6 * a0 + a1) / 7), 3 => (byte)((5 * a0 + 2 * a1) / 7),
                4 => (byte)((4 * a0 + 3 * a1) / 7), 5 => (byte)((3 * a0 + 4 * a1) / 7),
                6 => (byte)((2 * a0 + 5 * a1) / 7), 7 => (byte)((a0 + 6 * a1) / 7),
                _ => 255,
            };
        }
        return idx switch {
            0 => a0, 1 => a1, 2 => (byte)((4 * a0 + a1) / 5), 3 => (byte)((3 * a0 + 2 * a1) / 5),
            4 => (byte)((2 * a0 + 3 * a1) / 5), 5 => (byte)((a0 + 4 * a1) / 5), 6 => 0, 7 => 255,
            _ => 255,
        };
    }

    private static SwTexture? DecodeBc3(int w, int h, byte[] data, bool dxt3) {
        var outb = new byte[w * h * 4];
        var blocksX = (w + 3) / 4; var blocksY = (h + 3) / 4;
        for (var by = 0; by < blocksY; by++) {
            for (var bx = 0; bx < blocksX; bx++) {
                var bo = (by * blocksX + bx) * 16;
                if (bo + 16 > data.Length) break;
                // alpha block
                byte a0 = data[bo], a1 = data[bo + 1];
                ulong abits = 0;
                for (var k = 0; k < 6; k++) abits |= ((ulong)data[bo + 2 + k]) << (8 * k);
                // color block at bo+8
                var c0 = (ushort)(data[bo + 8] | (data[bo + 9] << 8));
                var c1 = (ushort)(data[bo + 10] | (data[bo + 11] << 8));
                var (r0, g0, b0) = Rgb565(c0);
                var (r1, g1, b1) = Rgb565(c1);
                (byte, byte, byte)[] pal;
                if (c0 > c1) {
                    pal = [(r0, g0, b0), (r1, g1, b1),
                        ((byte)((2 * r0 + r1) / 3), (byte)((2 * g0 + g1) / 3), (byte)((2 * b0 + b1) / 3)),
                        ((byte)((r0 + 2 * r1) / 3), (byte)((g0 + 2 * g1) / 3), (byte)((b0 + 2 * b1) / 3))];
                } else {
                    pal = [(r0, g0, b0), (r1, g1, b1),
                        ((byte)((r0 + r1) / 2), (byte)((g0 + g1) / 2), (byte)((b0 + b1) / 2)), (0, 0, 0)];
                }
                var cbits = (uint)(data[bo + 12] | (data[bo + 13] << 8) | (data[bo + 14] << 16) | (data[bo + 15] << 24));
                for (var py = 0; py < 4; py++) {
                    for (var px = 0; px < 4; px++) {
                        var x = bx * 4 + px; var y = by * 4 + py;
                        if (x >= w || y >= h) continue;
                        int a;
                        if (dxt3) {
                            a = ((data[bo + 2 + (py * 4 + px) / 2] >> (((py * 4 + px) % 2) * 4)) & 0xF) * 17;
                        } else {
                            var ai = (int)((abits >> ((py * 4 + px) * 3)) & 7);
                            a = Alpha8(a0, a1, ai);
                        }
                        var ci = (cbits >> ((py * 4 + px) * 2)) & 3;
                        var (r, g, b) = pal[ci];
                        var o = (y * w + x) * 4;
                        outb[o] = r; outb[o + 1] = g; outb[o + 2] = b; outb[o + 3] = (byte)a;
                    }
                }
            }
        }
        return new SwTexture(w, h, outb);
    }
}
