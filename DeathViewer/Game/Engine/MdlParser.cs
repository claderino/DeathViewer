using System.Numerics;
using System.Text;

namespace DeathViewer.Game.Engine;

/// <summary>
/// Minimal MDL (version 6) parser producing bind-pose meshes. Layout reverse-engineered from
/// the game's own loader (Lumina MdlFile/MdlStructs): file header 0x44, then vertex
/// declarations (136 B each), string table, model header (54 B), element ids, lods, meshes,
/// material/bone name offsets, bone tables, shapes, bounding boxes. Vertex/index data lives
/// at the per-LOD offsets given in the file header.
/// </summary>
public static class MdlParser {

    /// <summary>Optional log hook (set by the host) for parse diagnostics.</summary>
    public static Action<string>? Log;

    /// <summary>Raw vertex declaration elements per mesh, for diagnostics.</summary>
    public static (byte Stream, byte Offset, byte Type, byte Usage, byte UsageIndex)[][]? LastDecls;

    public sealed class MdlModel {
        public Mesh[] Meshes = [];
        /// <summary>Material name string (from the string table) per mesh, e.g. "mt_m0646b0001_a.mtrl".</summary>
        public string?[] MaterialNames = [];
        public float Radius;
    }

    private struct VElement {
        public byte Stream, Offset, Type, Usage, UsageIndex;
    }

    private struct MeshHdr {
        public ushort VertexCount;
        public uint IndexCount;
        public ushort MaterialIndex;
        public uint StartIndex;
        public uint[] VertexBufferOffset;
        public byte[] Stride;
        public MeshHdr() { VertexBufferOffset = new uint[3]; Stride = new byte[3]; }
    }

    public static MdlModel? Parse(byte[] d) {
        try {
            var p = 0;
            ushort U16() { var v = BitConverter.ToUInt16(d, p); p += 2; return v; }
            uint U32() { var v = BitConverter.ToUInt32(d, p); p += 4; return v; }
            float F32() { var v = BitConverter.ToSingle(d, p); p += 4; return v; }

            // ---- ModelFileHeader (0x44) ----
            var version = U32();
            if ((version & 0xFFFF) != 6) { Log?.Invoke($"mdl version {version:X8}"); return null; }
            U32(); // stackSize
            U32(); // runtimeSize
            var vdeclCount = U16();
            U16(); // header material count
            var vertexOffset = new uint[3]; var indexOffset = new uint[3];
            for (var i = 0; i < 3; i++) vertexOffset[i] = U32();
            for (var i = 0; i < 3; i++) indexOffset[i] = U32();
            for (var i = 0; i < 3; i++) U32(); // vertexBufferSize
            for (var i = 0; i < 3; i++) U32(); // indexBufferSize
            // bytes 0x40..0x43: lodCount, enableIndexBufferStreaming, enableEdgeGeometry, padding
            p = 0x44;

            // ---- VertexDeclarationStruct[vdeclCount], each exactly 136 bytes ----
            var decls = new List<VElement>[vdeclCount];
            for (var i = 0; i < vdeclCount; i++) {
                var blockStart = p;
                var list = new List<VElement>();
                while (p + 8 <= d.Length) {
                    var e = new VElement { Stream = d[p], Offset = d[p + 1], Type = d[p + 2], Usage = d[p + 3], UsageIndex = d[p + 4] };
                    p += 8;
                    list.Add(e);
                    if (e.Stream == 0xFF) break;
                }
                p = blockStart + 136;
                decls[i] = list;
            }

            // ---- string table ----
            U16(); // stringCount
            U16();
            var stringsLen = U32();
            var stringsStart = p;
            p += (int)stringsLen;
            string StrAt(uint off) {
                var sp = stringsStart + (int)off;
                if (sp < 0 || sp >= d.Length) return "";
                var end = sp;
                while (end < d.Length && d[end] != 0) end++;
                return Encoding.ASCII.GetString(d, sp, end - sp);
            }

            // ---- ModelHeader (54 bytes, pack 1) ----
            var mhStart = p;
            var radius = F32();
            var meshCount = U16();
            var attributeCount = U16();
            var submeshCount = U16();
            var materialCount = U16();
            var boneCount = U16();
            var boneTableCount = U16();
            var shapeCount = U16();
            var shapeMeshCount = U16();
            var shapeValueCount = U16();
            U16(); // lodCount + flags1
            var elementIdCount = U16();
            var terrainShadowMeshCount = d[p]; p++;
            var flags2 = d[p]; p++;
            p = mhStart + 56;

            // ---- ElementIds[elementIdCount] (32 B each) ----
            p += elementIdCount * 32;

            // ---- Lods[3] (60 B each): MeshIndex@0 u16, MeshCount@2 u16, VertexDataOffset@52 u32, IndexDataOffset@56 u32 ----
            var lodMeshIndex = new ushort[3]; var lodMeshCount = new ushort[3];
            var lodVData = new uint[3]; var lodIData = new uint[3];
            for (var i = 0; i < 3; i++) {
                lodMeshIndex[i] = BitConverter.ToUInt16(d, p + i * 60);
                lodMeshCount[i] = BitConverter.ToUInt16(d, p + i * 60 + 2);
                lodVData[i] = BitConverter.ToUInt32(d, p + i * 60 + 52);
                lodIData[i] = BitConverter.ToUInt32(d, p + i * 60 + 56);
            }
            p += 3 * 60;

            // ---- ExtraLods[3] if flags2 & 0x10 ----
            if ((flags2 & 0x10) != 0) p += 3 * 24;

            // ---- Meshes[meshCount] (36 B each) ----
            var meshes = new MeshHdr[meshCount];
            for (var i = 0; i < meshCount; i++) {
                var m = new MeshHdr {
                    VertexCount = U16(),
                };
                U16(); // padding
                m.IndexCount = U32();
                m.MaterialIndex = U16();
                U16(); U16(); // submesh index/count
                U16(); // boneTableIndex
                m.StartIndex = U32();
                for (var k = 0; k < 3; k++) m.VertexBufferOffset[k] = U32();
                for (var k = 0; k < 3; k++) m.Stride[k] = d[p++];
                p++; // vertexStreamCount
                meshes[i] = m;
            }

            // ---- attribute name offsets ----
            p += attributeCount * 4;
            // ---- terrain shadow meshes (16 B) + submeshes ----
            var tsSubCountPos = mhStart + 38; // u16 terrainShadowSubmeshCount
            var tsSubCount = BitConverter.ToUInt16(d, tsSubCountPos);
            p += terrainShadowMeshCount * 16;
            p += submeshCount * 16;
            p += tsSubCount * 8;
            // ---- material name offsets ----
            var matNameOffs = new uint[materialCount];
            for (var i = 0; i < materialCount; i++) matNameOffs[i] = U32();
            // ---- bone name offsets ----
            p += boneCount * 4;
            // ---- bone tables (132 B each), shapes, shape meshes/values, submesh bone map, bounding boxes ----
            p += boneTableCount * 132;
            p += shapeCount * 10;
            p += shapeMeshCount * 12;
            p += shapeValueCount * 4;

            // ---- build meshes from LOD 0 only (highest detail); each LOD owns a mesh range ----
            // vertex base = lod.VertexDataOffset + mesh.VertexBufferOffset[stream]; index base = lod.IndexDataOffset + StartIndex*2
            var lod = 0;
            var lodFirst = lodMeshIndex[0]; var lodLast = lodMeshIndex[0] + lodMeshCount[0];
            var result = new MdlModel { Radius = radius };
            var materialNames = new string?[meshCount];
            var outMeshes = new List<Mesh>(meshCount);
            for (var mi = 0; mi < meshCount; mi++) {
                var mh = meshes[mi];
                if (mi >= decls.Length) break;
                if (mi < lodFirst || mi >= lodLast) continue; // skip other LODs
                var elements = decls[mi].Where(e => e.Stream != 0xFF).OrderBy(e => e.Offset).ToArray();
                var verts = new Vector3[mh.VertexCount];
                var norms = new Vector3[mh.VertexCount];
                var uvs = new Vector2[mh.VertexCount];
                var haveNorm = false;
                for (var v = 0; v < mh.VertexCount; v++) {
                    foreach (var e in elements) {
                        var pos = (int)(lodVData[lod] + mh.VertexBufferOffset[e.Stream] + (uint)v * mh.Stride[e.Stream] + e.Offset);
                        if (pos < 0 || pos + 16 > d.Length) continue;
                        switch (e.Usage) {
                            case 0: { // Position
                                var t = e.Type;
                                if (t == 2) verts[v] = new Vector3(BitConverter.ToSingle(d, pos), BitConverter.ToSingle(d, pos + 4), BitConverter.ToSingle(d, pos + 8));
                                else if (t == 3) verts[v] = new Vector3(BitConverter.ToSingle(d, pos), BitConverter.ToSingle(d, pos + 4), BitConverter.ToSingle(d, pos + 8));
                                else if (t == 14) { // half4
                                    verts[v] = new Vector3(Half(d, pos), Half(d, pos + 2), Half(d, pos + 4));
                                }
                                break;
                            }
                            case 3: { // Normal
                                var t = e.Type;
                                if (t == 8) { // bytefloat4
                                    norms[v] = new Vector3(d[pos] / 255f * 2f - 1f, d[pos + 1] / 255f * 2f - 1f, d[pos + 2] / 255f * 2f - 1f);
                                } else if (t == 2 || t == 3) {
                                    norms[v] = new Vector3(BitConverter.ToSingle(d, pos), BitConverter.ToSingle(d, pos + 4), BitConverter.ToSingle(d, pos + 8));
                                } else if (t == 14) {
                                    norms[v] = new Vector3(Half(d, pos), Half(d, pos + 2), Half(d, pos + 4));
                                }
                                haveNorm = true;
                                break;
                            }
                            case 4: { // UV
                                var t = e.Type;
                                if (t == 13) uvs[v] = new Vector2(Half(d, pos), Half(d, pos + 2));       // half2
                                else if (t == 14) uvs[v] = new Vector2(Half(d, pos), Half(d, pos + 2));  // half4
                                else if (t == 2) uvs[v] = new Vector2(BitConverter.ToSingle(d, pos), BitConverter.ToSingle(d, pos + 4));
                                else if (t == 3) uvs[v] = new Vector2(BitConverter.ToSingle(d, pos), BitConverter.ToSingle(d, pos + 4));
                                break;
                            }
                        }
                    }
                }
                if (!haveNorm) for (var v = 0; v < norms.Length; v++) norms[v] = Vector3.UnitY;

                var idxPos = (int)(lodIData[lod] + mh.StartIndex * 2);
                var indices = new int[mh.IndexCount];
                for (var i = 0; i < mh.IndexCount; i++)
                    indices[i] = idxPos + i * 2 + 2 <= d.Length ? BitConverter.ToUInt16(d, idxPos + i * 2) : 0;

                var mesh = new Mesh { Verts = verts, Normals = norms, Uv = uvs, Indices = indices };
                if (mh.MaterialIndex < matNameOffs.Length)
                    materialNames[mi] = StrAt(matNameOffs[mh.MaterialIndex]);
                outMeshes.Add(mesh);
            }
            result.Meshes = outMeshes.ToArray();
            result.MaterialNames = materialNames;
            LastDecls = decls.Select(l => l.Where(e => e.Stream != 0xFF).Select(e => (e.Stream, e.Offset, e.Type, e.Usage, e.UsageIndex)).ToArray()).ToArray();
            return result;
        } catch (Exception e) {
            Log?.Invoke("mdl parse ex: " + e.Message);
            return null;
        }
    }

    private static float Half(byte[] d, int p) => (float)BitConverter.ToHalf(d, p);
}
