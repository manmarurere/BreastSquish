using System.Numerics;
using System.Text;

namespace BreastSquish;

/// <summary>
/// FF14 .mdl (v5 / Dawntrail v6) の LOD 0 頂点バッファ・ボーン割り当て・三角形を読み取る軽量パーサー。
/// </summary>
public sealed class MdlData
{
    public uint Version { get; init; }
    public ushort SourceRaceCode { get; set; }
    public byte[] Lod0Vb { get; init; } = [];
    public byte[] Lod0Ib { get; init; } = [];
    public List<MeshInfo> Lod0Meshes { get; init; } = [];
    public string[] AllBones { get; init; } = [];

    /// <summary>バニラ (j_mune_l) および IVCS / Rue / YAB 系 (iv_c_mune_l, iv_mune_l) の左胸ボーン判定。</summary>
    public static bool IsLeftBreastBone(string name) =>
        name.Equals("j_mune_l", StringComparison.OrdinalIgnoreCase)
        || name.Equals("iv_c_mune_l", StringComparison.OrdinalIgnoreCase)
        || name.Equals("iv_mune_l", StringComparison.OrdinalIgnoreCase);

    /// <summary>バニラ (j_mune_r) および IVCS / Rue / YAB 系 (iv_c_mune_r, iv_mune_r) の右胸ボーン判定。</summary>
    public static bool IsRightBreastBone(string name) =>
        name.Equals("j_mune_r", StringComparison.OrdinalIgnoreCase)
        || name.Equals("iv_c_mune_r", StringComparison.OrdinalIgnoreCase)
        || name.Equals("iv_mune_r", StringComparison.OrdinalIgnoreCase);

    public sealed class MeshInfo
    {
        public int MeshIndex { get; init; }
        public int VCount { get; init; }
        public int ICount { get; init; }
        public int StartIndex { get; init; }
        public int[] VbOfs { get; init; } = new int[3];
        public int[] VbStride { get; init; } = new int[3];
        public int StreamCount { get; init; }

        public int PosStream { get; init; } = -1;
        public int PosOffset { get; init; }
        public byte PosType { get; init; }

        public int NrmStream { get; init; } = -1;
        public int NrmOffset { get; init; }
        public byte NrmType { get; init; }

        public int BiStream { get; init; } = -1;
        public int BiOffset { get; init; }
        public byte BiType { get; init; }

        public int BwStream { get; init; } = -1;
        public int BwOffset { get; init; }
        public byte BwType { get; init; }

        public string[] BoneTable { get; init; } = [];
        public Vector3[] RestPos { get; init; } = [];
        public Vector3[] RestNrm { get; init; } = [];
        public int[] Tris { get; init; } = [];

        // 各頂点最大 8 ボーン影響
        public byte[] BoneIdx { get; init; } = [];      // Length = VCount * 8
        public float[] BoneWeight { get; init; } = [];  // Length = VCount * 8
        public float[] MuneLWeight { get; init; } = [];
        public float[] MuneRWeight { get; init; } = [];
        public int MuneVertCount { get; init; }

        // UV シーム溶接マップ（綺麗な法線再計算用）
        public int[] OrigToWeld { get; init; } = [];
        public int WeldedCount { get; init; }
        public int[] WeldedTris { get; init; } = [];
    }

    public static MdlData Parse(byte[] data)
    {
        using var ms = new MemoryStream(data, writable: false);
        using var br = new BinaryReader(ms);

        uint version = br.ReadUInt32();
        uint stackSize = br.ReadUInt32();
        uint runtimeSize = br.ReadUInt32();
        ushort vdeclCount = br.ReadUInt16();
        ushort matCountHdr = br.ReadUInt16();
        ms.Position += 48; // 4 * 3 uints (vofs, iofs, vsz, isz)
        byte lodCountHdr = br.ReadByte();
        ms.Position += 3;

        // 頂点宣言 (各 136 bytes)
        var decls = new List<List<(byte stream, byte offset, byte type, byte usage, byte uidx)>>(vdeclCount);
        for (int d = 0; d < vdeclCount; d++)
        {
            var els = new List<(byte, byte, byte, byte, byte)>();
            bool ended = false;
            for (int i = 0; i < 17; i++)
            {
                byte s = br.ReadByte();
                byte o = br.ReadByte();
                byte t = br.ReadByte();
                byte us = br.ReadByte();
                byte ui = br.ReadByte();
                ms.Position += 3;
                if (s == 255) ended = true;
                if (!ended) els.Add((s, o, t, us, ui));
            }
            decls.Add(els);
        }

        // 文字列テーブル
        ushort stringCount = br.ReadUInt16();
        ms.Position += 2;
        uint stringSize = br.ReadUInt32();
        byte[] strings = br.ReadBytes((int)stringSize);

        // ModelHeader (56 bytes)
        float radius = br.ReadSingle();
        ushort meshCount = br.ReadUInt16();
        ushort attrCount = br.ReadUInt16();
        ushort submeshCount = br.ReadUInt16();
        ushort matCount = br.ReadUInt16();
        ushort boneCount = br.ReadUInt16();
        ushort bonetableCount = br.ReadUInt16();
        ushort shapeCount = br.ReadUInt16();
        ushort shapemeshCount = br.ReadUInt16();
        ushort shapevalueCount = br.ReadUInt16();
        byte lodCount = br.ReadByte();
        byte flags1 = br.ReadByte();
        ushort elemidCount = br.ReadUInt16();
        byte tsmeshCount = br.ReadByte();
        byte flags2 = br.ReadByte();
        ms.Position += 8; // 2 floats (clip, shadowclip)
        ushort cullgrid = br.ReadUInt16();
        ushort tssubmeshCount = br.ReadUInt16();
        ms.Position += 4; // flags3, bgchange, bgcrest, unk6
        ushort bonetableTotal = br.ReadUInt16();
        ms.Position += 10; // unk8, unk9, 6x pad

        // ElementIds (32 bytes each)
        ms.Position += elemidCount * 32L;

        // 3 LOD headers (60 bytes each)
        int lod0MeshIdx = 0, lod0MeshCnt = 0;
        uint lod0VbSize = 0, lod0IbSize = 0, lod0VdOfs = 0, lod0IdOfs = 0;
        for (int li = 0; li < 3; li++)
        {
            ushort mi = br.ReadUInt16();
            ushort mc = br.ReadUInt16();
            ms.Position += 40; // ranges, water/shadow/tsm/fog, edge, poly, unk1
            uint vbsz = br.ReadUInt32();
            uint ibsz = br.ReadUInt32();
            uint vdof = br.ReadUInt32();
            uint idof = br.ReadUInt32();
            if (li == 0)
            {
                lod0MeshIdx = mi;
                lod0MeshCnt = mc;
                lod0VbSize = vbsz;
                lod0IbSize = ibsz;
                lod0VdOfs = vdof;
                lod0IdOfs = idof;
            }
        }

        if ((flags2 & 0x10) != 0)
            ms.Position += 3L * 40L; // extra_lods

        // Meshes (36 bytes each)
        var rawMeshes = new (ushort vcount, uint icount, ushort btIdx, uint startIndex, int[] vbOfs, int[] vbStride, byte streamCount)[meshCount];
        for (int i = 0; i < meshCount; i++)
        {
            ushort vc = br.ReadUInt16();
            br.ReadUInt16(); // pad
            uint ic = br.ReadUInt32();
            br.ReadUInt16(); // mat
            br.ReadUInt16(); // sub_idx
            br.ReadUInt16(); // sub_cnt
            ushort btIdx = br.ReadUInt16();
            uint startIdx = br.ReadUInt32();
            int[] vbo = [br.ReadInt32(), br.ReadInt32(), br.ReadInt32()];
            int[] vbs = [br.ReadByte(), br.ReadByte(), br.ReadByte()];
            byte sc = br.ReadByte();
            rawMeshes[i] = (vc, ic, btIdx, startIdx, vbo, vbs, sc);
        }

        // attr_ofs, tsmeshes, submeshes, tssubmeshes, mat_ofs
        ms.Position += attrCount * 4L;
        ms.Position += tsmeshCount * 20L;
        ms.Position += submeshCount * 16L;
        ms.Position += tssubmeshCount * 12L;
        ms.Position += matCount * 4L;

        // bone names
        var boneOfs = new uint[boneCount];
        for (int i = 0; i < boneCount; i++) boneOfs[i] = br.ReadUInt32();
        var allBones = new string[boneCount];
        for (int i = 0; i < boneCount; i++) allBones[i] = ReadCString(strings, (int)boneOfs[i]);

        // bonetables
        var bonetables = new List<ushort[]>(bonetableCount);
        if (version <= 0x01000005)
        {
            for (int i = 0; i < bonetableCount; i++)
            {
                var arr = new ushort[64];
                for (int k = 0; k < 64; k++) arr[k] = br.ReadUInt16();
                byte cnt = br.ReadByte();
                ms.Position += 3;
                bonetables.Add(arr[..cnt]);
            }
        }
        else
        {
            long hdrPos = ms.Position;
            var hdrs = new (ushort off, ushort cnt)[bonetableCount];
            for (int i = 0; i < bonetableCount; i++)
                hdrs[i] = (br.ReadUInt16(), br.ReadUInt16());
            for (int i = 0; i < bonetableCount; i++)
            {
                var (off, cnt) = hdrs[i];
                if (cnt == 0)
                {
                    bonetables.Add([]);
                    continue;
                }
                long pos = hdrPos + i * 4L + off * 4L;
                ms.Position = pos;
                var arr = new ushort[cnt];
                for (int k = 0; k < cnt; k++) arr[k] = br.ReadUInt16();
                bonetables.Add(arr);
            }
        }

        // LOD 0 raw VB & IB
        byte[] vb = new byte[lod0VbSize];
        if (lod0VbSize > 0 && lod0VdOfs + lod0VbSize <= data.Length)
            Buffer.BlockCopy(data, (int)lod0VdOfs, vb, 0, (int)lod0VbSize);

        byte[] ib = new byte[lod0IbSize];
        if (lod0IbSize > 0 && lod0IdOfs + lod0IbSize <= data.Length)
            Buffer.BlockCopy(data, (int)lod0IdOfs, ib, 0, (int)lod0IbSize);

        var meshes = new List<MeshInfo>();
        for (int mi = lod0MeshIdx; mi < lod0MeshIdx + lod0MeshCnt && mi < meshCount; mi++)
        {
            var rm = rawMeshes[mi];
            if (rm.vcount == 0 || rm.icount == 0) continue;
            var decl = decls[mi];

            int posS = -1, posO = 0, nrmS = -1, nrmO = 0, biS = -1, biO = 0, bwS = -1, bwO = 0;
            byte posT = 0, nrmT = 0, biT = 0, bwT = 0;
            foreach (var e in decl)
            {
                if (e.usage == 0 && e.uidx == 0) { posS = e.stream; posO = e.offset; posT = e.type; }
                else if (e.usage == 3 && e.uidx == 0) { nrmS = e.stream; nrmO = e.offset; nrmT = e.type; }
                else if (e.usage == 2 && e.uidx == 0) { biS = e.stream; biO = e.offset; biT = e.type; }
                else if (e.usage == 1 && e.uidx == 0) { bwS = e.stream; bwO = e.offset; bwT = e.type; }
            }

            string[] btNames = rm.btIdx < bonetables.Count
                ? bonetables[rm.btIdx].Select(idx => idx < allBones.Length ? allBones[idx] : "").ToArray()
                : [];

            int vc = rm.vcount;
            var restPos = new Vector3[vc];
            var restNrm = new Vector3[vc];
            var bIdx = new byte[vc * 8];
            var bWgt = new float[vc * 8];
            var muneL = new float[vc];
            var muneR = new float[vc];

            // バニラ (j_mune_l/r) と IVCS/Rue/YAB 系服 (iv_c_mune_l/r, iv_mune_l/r) の両方に対応
            var isMuneL = new bool[btNames.Length];
            var isMuneR = new bool[btNames.Length];
            for (int bi = 0; bi < btNames.Length; bi++)
            {
                if (IsLeftBreastBone(btNames[bi])) isMuneL[bi] = true;
                else if (IsRightBreastBone(btNames[bi])) isMuneR[bi] = true;
            }
            int muneVertCount = 0;

            int nInf = (biT == 17) ? 8 : 4;

            for (int vi = 0; vi < vc; vi++)
            {
                if (posS >= 0)
                {
                    int o = rm.vbOfs[posS] + vi * rm.vbStride[posS] + posO;
                    restPos[vi] = ReadVec3(vb, o, posT);
                }
                if (nrmS >= 0)
                {
                    int o = rm.vbOfs[nrmS] + vi * rm.vbStride[nrmS] + nrmO;
                    var n = ReadVec3(vb, o, nrmT);
                    restNrm[vi] = n.LengthSquared() > 1e-8f ? Vector3.Normalize(n) : Vector3.UnitZ;
                }
                if (biS >= 0 && bwS >= 0)
                {
                    int oBi = rm.vbOfs[biS] + vi * rm.vbStride[biS] + biO;
                    int oBw = rm.vbOfs[bwS] + vi * rm.vbStride[bwS] + bwO;
                    float wsum = 0f;
                    for (int k = 0; k < nInf; k++)
                    {
                        byte idx = vb[oBi + k];
                        float w = vb[oBw + k] / 255.0f;
                        bIdx[vi * 8 + k] = idx;
                        bWgt[vi * 8 + k] = w;
                        wsum += w;
                    }
                    if (wsum > 1e-6f)
                    {
                        for (int k = 0; k < nInf; k++) bWgt[vi * 8 + k] /= wsum;
                    }
                    float wl = 0f, wr = 0f;
                    for (int k = 0; k < nInf; k++)
                    {
                        int b = bIdx[vi * 8 + k];
                        if (b < btNames.Length)
                        {
                            if (isMuneL[b]) wl += bWgt[vi * 8 + k];
                            if (isMuneR[b]) wr += bWgt[vi * 8 + k];
                        }
                    }
                    muneL[vi] = wl;
                    muneR[vi] = wr;
                    if (wl > 0.05f || wr > 0.05f) muneVertCount++;
                }
            }

            // 三角形インデックス
            var tris = new int[rm.icount];
            int ibByteOfs = (int)(rm.startIndex * 2);
            for (int ii = 0; ii < rm.icount && ibByteOfs + ii * 2 + 1 < ib.Length; ii++)
                tris[ii] = BitConverter.ToUInt16(ib, ibByteOfs + ii * 2);

            // UV シーム溶接（位置量子化 0.05mm 単位＋左右胸ウェイト一致条件付き：
            // 谷間中央 x=0 で左右胸の別頂点が同座標にある場合に誤溶接されて谷間が飛び出るバグを根絶！）
            var (origToWeld, wCount, wTris) = BuildWeldMap(restPos, muneL, muneR, tris);

            meshes.Add(new MeshInfo
            {
                MeshIndex = mi,
                VCount = vc,
                ICount = (int)rm.icount,
                StartIndex = (int)rm.startIndex,
                VbOfs = rm.vbOfs,
                VbStride = rm.vbStride,
                StreamCount = rm.streamCount,
                PosStream = posS,
                PosOffset = posO,
                PosType = posT,
                NrmStream = nrmS,
                NrmOffset = nrmO,
                NrmType = nrmT,
                BiStream = biS,
                BiOffset = biO,
                BiType = biT,
                BwStream = bwS,
                BwOffset = bwO,
                BwType = bwT,
                BoneTable = btNames,
                RestPos = restPos,
                RestNrm = restNrm,
                Tris = tris,
                BoneIdx = bIdx,
                BoneWeight = bWgt,
                MuneLWeight = muneL,
                MuneRWeight = muneR,
                MuneVertCount = muneVertCount,
                OrigToWeld = origToWeld,
                WeldedCount = wCount,
                WeldedTris = wTris,
            });
        }

        return new MdlData
        {
            Version = version,
            Lod0Vb = vb,
            Lod0Ib = ib,
            Lod0Meshes = meshes,
            AllBones = allBones,
        };
    }

    private static (int[] origToWeld, int weldedCount, int[] weldedTris) BuildWeldMap(
        Vector3[] pos,
        float[] muneL,
        float[] muneR,
        int[] tris)
    {
        var map = new Dictionary<(int, int, int, int, int, int), int>(pos.Length);
        var origToWeld = new int[pos.Length];
        int next = 0;
        const float inv = 20000f; // 0.05mm 量子化
        for (int i = 0; i < pos.Length; i++)
        {
            float wl = muneL[i], wr = muneR[i];
            int sideTag = wl > wr + 0.01f ? 1 : (wr > wl + 0.01f ? 2 : 0);
            int qWl = (int)MathF.Round(wl * 20f);
            int qWr = (int)MathF.Round(wr * 20f);
            var key = (
                (int)MathF.Round(pos[i].X * inv),
                (int)MathF.Round(pos[i].Y * inv),
                (int)MathF.Round(pos[i].Z * inv),
                sideTag, qWl, qWr);
            if (!map.TryGetValue(key, out int id))
            {
                id = next++;
                map[key] = id;
            }
            origToWeld[i] = id;
        }
        var wTris = new int[tris.Length];
        for (int i = 0; i < tris.Length; i++)
            wTris[i] = tris[i] < pos.Length ? origToWeld[tris[i]] : 0;
        return (origToWeld, next, wTris);
    }

    public static Vector3 ReadVec3(byte[] buf, int ofs, byte type)
    {
        if (type == 2 || type == 3) // Single3 / Single4
        {
            return new Vector3(
                BitConverter.ToSingle(buf, ofs),
                BitConverter.ToSingle(buf, ofs + 4),
                BitConverter.ToSingle(buf, ofs + 8));
        }
        if (type == 14) // Half4
        {
            return new Vector3(
                (float)BitConverter.ToHalf(buf, ofs),
                (float)BitConverter.ToHalf(buf, ofs + 2),
                (float)BitConverter.ToHalf(buf, ofs + 4));
        }
        return Vector3.Zero;
    }

    public static void WriteVec3(byte[] buf, int ofs, byte type, Vector3 v)
    {
        if (type == 2 || type == 3)
        {
            BitConverter.TryWriteBytes(buf.AsSpan(ofs, 4), v.X);
            BitConverter.TryWriteBytes(buf.AsSpan(ofs + 4, 4), v.Y);
            BitConverter.TryWriteBytes(buf.AsSpan(ofs + 8, 4), v.Z);
        }
        else if (type == 14)
        {
            BitConverter.TryWriteBytes(buf.AsSpan(ofs, 2), (Half)v.X);
            BitConverter.TryWriteBytes(buf.AsSpan(ofs + 2, 2), (Half)v.Y);
            BitConverter.TryWriteBytes(buf.AsSpan(ofs + 4, 2), (Half)v.Z);
        }
    }

    private static string ReadCString(byte[] buf, int ofs)
    {
        int end = ofs;
        while (end < buf.Length && buf[end] != 0) end++;
        return Encoding.UTF8.GetString(buf, ofs, end - ofs);
    }

    /// <summary>
    /// 裸（1メッシュ）および服（肌＋服本体＋レース装飾など複数サブメッシュ）の
    /// 胸ウェイトを持つ全 LOD0 サブメッシュを 1 つの統合ターゲットとして束ねる。
    /// ・溶接 ID と法線再計算はサブメッシュ独立（肌と服の表裏法線が混ざらない）
    /// ・3D 空間グリッド変位場は全サブメッシュ共有（服と中の肌が一体でへこみ貫通を防ぐ）
    /// </summary>
    public sealed class BreastTargetGroup
    {
        public required List<MeshInfo> SourceMeshes { get; init; }
        public required int[] VertStarts { get; init; }
        public required MeshInfo Combined { get; init; }
        public int TotalMuneVerts { get; init; }
    }

    public BreastTargetGroup? BuildBreastTargetGroup()
    {
        var list = Lod0Meshes.Where(m => m.MuneVertCount > 0).ToList();
        if (list.Count == 0)
        {
            var fallback = Lod0Meshes.OrderByDescending(m => m.VCount).FirstOrDefault();
            if (fallback == null) return null;
            list.Add(fallback);
        }

        if (list.Count == 1)
        {
            return new BreastTargetGroup
            {
                SourceMeshes = list,
                VertStarts = [0],
                Combined = list[0],
                TotalMuneVerts = list[0].MuneVertCount,
            };
        }

        int totalV = 0, totalI = 0, totalW = 0, totalMune = 0;
        var vStarts = new int[list.Count];
        for (int s = 0; s < list.Count; s++)
        {
            vStarts[s] = totalV;
            totalV += list[s].VCount;
            totalI += list[s].Tris.Length;
            totalW += list[s].WeldedCount;
            totalMune += list[s].MuneVertCount;
        }

        var restPos = new Vector3[totalV];
        var restNrm = new Vector3[totalV];
        var muneL = new float[totalV];
        var muneR = new float[totalV];
        var origToWeld = new int[totalV];
        var tris = new int[totalI];
        var weldedTris = new int[totalI];

        int vOff = 0, iOff = 0, wOff = 0;
        for (int s = 0; s < list.Count; s++)
        {
            var m = list[s];
            Array.Copy(m.RestPos, 0, restPos, vOff, m.VCount);
            Array.Copy(m.RestNrm, 0, restNrm, vOff, m.VCount);
            Array.Copy(m.MuneLWeight, 0, muneL, vOff, m.VCount);
            Array.Copy(m.MuneRWeight, 0, muneR, vOff, m.VCount);
            for (int i = 0; i < m.VCount; i++)
                origToWeld[vOff + i] = wOff + m.OrigToWeld[i];
            for (int i = 0; i < m.Tris.Length; i++)
            {
                tris[iOff + i] = vOff + m.Tris[i];
                weldedTris[iOff + i] = wOff + m.WeldedTris[i];
            }
            vOff += m.VCount;
            iOff += m.Tris.Length;
            wOff += m.WeldedCount;
        }

        var combined = new MeshInfo
        {
            MeshIndex = list[0].MeshIndex,
            VCount = totalV,
            ICount = totalI,
            StartIndex = 0,
            VbOfs = list[0].VbOfs,
            VbStride = list[0].VbStride,
            StreamCount = list[0].StreamCount,
            PosStream = list[0].PosStream,
            PosOffset = list[0].PosOffset,
            PosType = list[0].PosType,
            NrmStream = list[0].NrmStream,
            NrmOffset = list[0].NrmOffset,
            NrmType = list[0].NrmType,
            BoneTable = list[0].BoneTable,
            RestPos = restPos,
            RestNrm = restNrm,
            Tris = tris,
            BoneIdx = [],
            BoneWeight = [],
            MuneLWeight = muneL,
            MuneRWeight = muneR,
            MuneVertCount = totalMune,
            OrigToWeld = origToWeld,
            WeldedCount = totalW,
            WeldedTris = weldedTris,
        };

        return new BreastTargetGroup
        {
            SourceMeshes = list,
            VertStarts = vStarts,
            Combined = combined,
            TotalMuneVerts = totalMune,
        };
    }
}
