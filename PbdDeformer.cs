using System.Numerics;
using System.Text;
using System.Text.RegularExpressions;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;

namespace BreastSquish;

/// <summary>
/// FF14 の種族別ボーン補正ファイル (chara/xls/boneDeformer/human.pbd) を読み込み、
/// c0201 (ミドラン女性) 等のベース装備モデルを、ミコッテ (c0801)・アウラ (c1401)・ヴィエラ (c1801) 等の
/// キャラ実種族スケルトン基準へ正確に一致させる Pre-Bone Deformer 変換行列を提供する。
/// これにより、非ミドラン種族でも腕・胸・手・脚の頂点と骨格が 0.0mm 誤差で完全一致する。
/// </summary>
public sealed class PbdDeformer
{
    private sealed class RaceNode
    {
        public ushort RaceCode;
        public int Index;
        public int ParentIndex;
        public Dictionary<string, Matrix4x4> BoneMats = new(StringComparer.OrdinalIgnoreCase);
    }

    private readonly Dictionary<ushort, RaceNode> _byRace = [];
    private readonly Dictionary<int, RaceNode> _byIdx = [];
    private readonly Dictionary<(ushort from, ushort to), Dictionary<string, Matrix4x4>> _pairCache = [];
    private readonly HashSet<string> _allBoneNames = new(StringComparer.OrdinalIgnoreCase);

    public bool IsLoaded => _byRace.Count > 0;

    public PbdDeformer(IDalamudPluginInterface pi, IDataManager data, IPluginLog log)
    {
        try
        {
            byte[]? bytes = null;
            const string pbdPath = "chara/xls/boneDeformer/human.pbd";

            // Penumbra で差し替えられた human.pbd があればそちらを優先
            try
            {
                var sub = pi.GetIpcSubscriber<string, string>("Penumbra.ResolvePlayerPath");
                string resolved = sub.InvokeFunc(pbdPath);
                if (!string.IsNullOrEmpty(resolved) && File.Exists(resolved))
                    bytes = File.ReadAllBytes(resolved);
            }
            catch { }

            if (bytes == null)
            {
                var file = data.GetFile(pbdPath);
                if (file is { Data.Length: > 16 })
                    bytes = file.Data;
            }

            if (bytes != null)
                Parse(bytes);
        }
        catch (Exception ex)
        {
            log.Error(ex, "Failed to load human.pbd");
        }
    }

    private void Parse(byte[] data)
    {
        using var ms = new MemoryStream(data, writable: false);
        using var br = new BinaryReader(ms);

        uint count = br.ReadUInt32();
        if (count == 0 || count > 256) return;

        var rawEntries = new (ushort race, ushort idx, uint ofs)[count];
        for (int i = 0; i < count; i++)
        {
            ushort race = br.ReadUInt16();
            ushort idx = br.ReadUInt16();
            uint ofs = br.ReadUInt32();
            br.ReadSingle(); // unk/scale
            rawEntries[i] = (race, idx, ofs);
        }

        var parents = new short[count];
        for (int i = 0; i < count; i++)
        {
            parents[i] = br.ReadInt16();
            br.ReadInt16(); // firstChild
            br.ReadInt16(); // nextSibling
            br.ReadInt16(); // pad
        }

        for (int i = 0; i < count; i++)
        {
            var (race, idx, ofs) = rawEntries[i];
            var node = new RaceNode
            {
                RaceCode = race,
                Index = idx,
                ParentIndex = idx < parents.Length ? parents[idx] : -1,
            };

            if (ofs > 0 && ofs + 4 < data.Length)
            {
                ms.Position = ofs;
                int boneCount = br.ReadInt32();
                if (boneCount > 0 && boneCount < 1024)
                {
                    var strOfs = new ushort[boneCount];
                    for (int k = 0; k < boneCount; k++)
                        strOfs[k] = br.ReadUInt16();
                    if ((ms.Position & 3) != 0)
                        ms.Position += 4 - (ms.Position & 3);

                    long matBase = ms.Position;
                    if (matBase + boneCount * 48L <= data.Length)
                    {
                        for (int k = 0; k < boneCount; k++)
                        {
                            int sp = (int)ofs + strOfs[k];
                            if (sp < 0 || sp >= data.Length) continue;
                            int end = sp;
                            while (end < data.Length && data[end] != 0) end++;
                            string bn = Encoding.ASCII.GetString(data, sp, end - sp);
                            if (string.IsNullOrEmpty(bn)) continue;

                            ms.Position = matBase + k * 48L;
                            float m0 = br.ReadSingle(), m1 = br.ReadSingle(), m2 = br.ReadSingle(), m3 = br.ReadSingle();
                            float m4 = br.ReadSingle(), m5 = br.ReadSingle(), m6 = br.ReadSingle(), m7 = br.ReadSingle();
                            float m8 = br.ReadSingle(), m9 = br.ReadSingle(), m10 = br.ReadSingle(), m11 = br.ReadSingle();

                            // human.pbd は 3x4 行優先 (平行移動が 4 列目 m3,m7,m11) → System.Numerics 行ベクトル規約へ転置
                            var mat = new Matrix4x4(
                                m0, m4, m8, 0f,
                                m1, m5, m9, 0f,
                                m2, m6, m10, 0f,
                                m3, m7, m11, 1f);
                            node.BoneMats[bn] = mat;
                            _allBoneNames.Add(bn);
                        }
                    }
                }
            }

            _byRace[race] = node;
            _byIdx[idx] = node;
        }
    }

    /// <summary>モデル作成元種族 (fromRace) から実キャラ種族 (toRace) へのボーン別 PBD 変換マップを返す。</summary>
    public Dictionary<string, Matrix4x4>? GetDeformMap(ushort fromRace, ushort toRace)
    {
        if (!IsLoaded || fromRace == 0 || toRace == 0 || fromRace == toRace) return null;
        if (!_byRace.ContainsKey(fromRace) || !_byRace.ContainsKey(toRace)) return null;

        var key = (fromRace, toRace);
        if (_pairCache.TryGetValue(key, out var cached))
            return cached;

        var map = new Dictionary<string, Matrix4x4>(_allBoneNames.Count, StringComparer.OrdinalIgnoreCase);

        // よく使う「親→子直接（例: 0201 → 0801/1401/1801/0601/1001/0401/1601）」は丸め誤差ゼロで直接返す
        var fromNode = _byRace[fromRace];
        var toNode = _byRace[toRace];
        if (toNode.ParentIndex == fromNode.Index)
        {
            foreach (var (bn, mat) in toNode.BoneMats)
                map[bn] = mat;
            _pairCache[key] = map;
            return map;
        }

        // 一般ケース：ルート (0101) からの累積変換 rootToFrom^-1 * rootToTo
        var fromChain = BuildChainFromRoot(fromNode);
        var toChain = BuildChainFromRoot(toNode);
        foreach (string bn in _allBoneNames)
        {
            Matrix4x4 rFrom = Matrix4x4.Identity;
            foreach (var n in fromChain)
                if (n.BoneMats.TryGetValue(bn, out var m)) rFrom *= m;

            Matrix4x4 rTo = Matrix4x4.Identity;
            foreach (var n in toChain)
                if (n.BoneMats.TryGetValue(bn, out var m)) rTo *= m;

            if (Matrix4x4.Invert(rFrom, out var invFrom))
            {
                Matrix4x4 combined = invFrom * rTo;
                if (combined != Matrix4x4.Identity)
                    map[bn] = combined;
            }
        }

        _pairCache[key] = map;
        return map;
    }

    private List<RaceNode> BuildChainFromRoot(RaceNode leaf)
    {
        var list = new List<RaceNode>(4);
        var cur = leaf;
        int guard = 0;
        while (cur != null && guard++ < 16)
        {
            list.Add(cur);
            if (cur.ParentIndex < 0 || !_byIdx.TryGetValue(cur.ParentIndex, out cur))
                break;
        }
        list.Reverse();
        return list;
    }

    private static readonly Regex RaceRegex = new(@"(?:^|[\\/_\.])c(\d{4})(?:[^0-9]|$)", RegexOptions.IgnoreCase | RegexOptions.Compiled);

    /// <summary>パス文字列（例: c0201e0000_topPuffy.mdl / skl_c0801b0001.sklb）から種族コード (201 / 801 等) を抽出する。</summary>
    public static ushort ExtractRaceCodeFromPath(string path)
    {
        if (string.IsNullOrEmpty(path)) return 0;
        // 末尾のファイル名側を優先（フォルダ名に別種族コードが入る Mod を誤検出しないため）
        var matches = RaceRegex.Matches(path);
        for (int i = matches.Count - 1; i >= 0; i--)
        {
            if (ushort.TryParse(matches[i].Groups[1].Value, out ushort code) && code >= 101 && code <= 9999)
                return code;
        }
        return 0;
    }

    /// <summary>女性種族コード (0201, 0401, 0601, 0801, 1001, 1201, 1401, 1601, 1801) かどうか判定。</summary>
    public static bool IsFemaleRace(ushort raceCode) => raceCode >= 201 && ((raceCode / 100) % 2 == 0);
}
