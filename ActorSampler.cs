using System.Numerics;
using System.Text;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using FFXIVClientStructs.Havok.Animation.Rig;
using FFXIVClientStructs.Havok.Common.Base.Math.QsTransform;

namespace BreastSquish;

/// <summary>
/// 対象キャラおよび近くの他キャラから top / dwn / glv の .mdl と hkaPose を読み取り、
/// 対象キャラのモデル空間に変換した ColliderPart 群を構築する。
/// </summary>
public sealed unsafe class ActorSampler
{
    private readonly IDalamudPluginInterface _pi;
    private readonly IDataManager _data;
    private readonly IPluginLog _log;
    private readonly PbdDeformer _pbd;

    // 読み込んだ .mdl パース結果のキャッシュ（パス単位）
    private readonly Dictionary<string, MdlData?> _mdlCache = new(StringComparer.OrdinalIgnoreCase);

    // スケルトンごとの ReferencePose 逆行列・親子階層キャッシュ
    private sealed class SkelCache
    {
        public Dictionary<string, int> NameToIdx = new(StringComparer.OrdinalIgnoreCase);
        public string[] BoneNames = [];
        public short[] ParentIndices = [];
        public Matrix4x4[] RestModelInv = [];
    }
    private readonly Dictionary<nint, SkelCache> _skelCache = new();

    public ActorSampler(IDalamudPluginInterface pi, IDataManager data, IPluginLog log)
    {
        _pi = pi;
        _data = data;
        _log = log;
        _pbd = new PbdDeformer(pi, data, log);
    }

    public void ClearCache()
    {
        _mdlCache.Clear();
        _skelCache.Clear();
    }

    /// <summary>
    /// CharacterBase のワールド変換行列 (モデル空間 -> ワールド空間、行ベクトル規約)。
    /// Brio のモデル移動・寝転びポーズ等で描画に使われる Skeleton->Transform を優先し、
    /// 未ロード時のみ DrawObject.Object にフォールバックする。
    /// </summary>
    public static Matrix4x4 GetWorldMatrix(CharacterBase* cb)
    {
        if (cb != null && cb->Skeleton != null)
        {
            var tr = cb->Skeleton->Transform;
            var s = new Vector3(tr.Scale.X, tr.Scale.Y, tr.Scale.Z);
            if (s.LengthSquared() < 1e-6f) s = Vector3.One;
            var r = new Quaternion(tr.Rotation.X, tr.Rotation.Y, tr.Rotation.Z, tr.Rotation.W);
            r = r.LengthSquared() > 1e-8f ? Quaternion.Normalize(r) : Quaternion.Identity;
            var t = new Vector3(tr.Position.X, tr.Position.Y, tr.Position.Z);
            return Matrix4x4.CreateScale(s) * Matrix4x4.CreateFromQuaternion(r) * Matrix4x4.CreateTranslation(t);
        }

        var o = cb->DrawObject.Object;
        var os = new Vector3(o.Scale.X, o.Scale.Y, o.Scale.Z);
        if (os.LengthSquared() < 1e-6f) os = Vector3.One;
        var or = new Quaternion(o.Rotation.X, o.Rotation.Y, o.Rotation.Z, o.Rotation.W);
        or = or.LengthSquared() > 1e-8f ? Quaternion.Normalize(or) : Quaternion.Identity;
        var ot = new Vector3(o.Position.X, o.Position.Y, o.Position.Z);
        return Matrix4x4.CreateScale(os) * Matrix4x4.CreateFromQuaternion(or) * Matrix4x4.CreateTranslation(ot);
    }

    /// <summary>Skeleton->Transform と DrawObject.Object の位置・スケール差の診断文字列。</summary>
    public static string GetTransformDiag(CharacterBase* cb)
    {
        if (cb == null) return "";
        var op = cb->DrawObject.Object.Position;
        var os = cb->DrawObject.Object.Scale;
        if (cb->Skeleton == null) return $"Obj=({op.X:F2},{op.Y:F2},{op.Z:F2})";
        var sp = cb->Skeleton->Transform.Position;
        var ss = cb->Skeleton->Transform.Scale;
        return $"Skel=({sp.X:F2},{sp.Y:F2},{sp.Z:F2}) s=({ss.X:F2},{ss.Y:F2},{ss.Z:F2}) | Obj=({op.X:F2},{op.Y:F2},{op.Z:F2}) s=({os.X:F2},{os.Y:F2},{os.Z:F2})";
    }

    /// <summary>指定スロットの現在ロード中モデルパスだけを超軽量に取得する（着替え自動検知用）。</summary>
    public static string GetSlotModelPath(CharacterBase* cb, int slot)
    {
        if (cb == null) return "";
        var models = cb->ModelsSpan;
        if (slot < 0 || slot >= models.Length || models[slot].Value == null) return "";
        var res = models[slot].Value->ModelResourceHandle;
        if (res == null) return "";
        return ReadStdString(res->FileName);
    }

    /// <summary>指定スロット (1=top, 2=glv, 3=dwn) の .mdl を読み込み（キャッシュ付き）。</summary>
    public MdlData? GetSlotMdl(CharacterBase* cb, int objIndex, int slot, out string rawPath, out string sourceDesc)
    {
        rawPath = "";
        sourceDesc = "";
        if (cb == null) return null;
        var models = cb->ModelsSpan;
        if (slot < 0 || slot >= models.Length || models[slot].Value == null) return null;
        var res = models[slot].Value->ModelResourceHandle;
        if (res == null) return null;

        rawPath = ReadStdString(res->FileName);
        if (string.IsNullOrEmpty(rawPath)) return null;

        string cacheKey = $"{objIndex}|{rawPath}";
        if (_mdlCache.TryGetValue(cacheKey, out var cached))
        {
            sourceDesc = "キャッシュ";
            return cached;
        }

        byte[]? bytes = TryReadModelBytes(rawPath, objIndex, out sourceDesc);
        if (bytes == null || bytes.Length < 64)
        {
            _mdlCache[cacheKey] = null;
            return null;
        }

        try
        {
            var parsed = MdlData.Parse(bytes);
            parsed.SourceRaceCode = PbdDeformer.ExtractRaceCodeFromPath(rawPath);
            _mdlCache[cacheKey] = parsed;
            return parsed;
        }
        catch (Exception ex)
        {
            _log.Error(ex, "MdlData.Parse failed for {Path}", rawPath);
            _mdlCache[cacheKey] = null;
            return null;
        }
    }

    /// <summary>
    /// キャラの hkaPose から全ボーンのモデル空間位置とスキン行列を取得する。
    /// </summary>
    public bool SamplePose(
        CharacterBase* cb,
        out Dictionary<string, int> nameToIdx,
        out Matrix4x4[] skinAll,
        out Vector3[] bonePosModel,
        out string diag)
    {
        nameToIdx = [];
        skinAll = [];
        bonePosModel = [];
        diag = "Skeleton未ロード";

        if (cb == null || cb->Skeleton == null || cb->Skeleton->PartialSkeletonCount == 0)
            return false;
        var pose = cb->Skeleton->PartialSkeletons[0].GetHavokPose(0);
        if (pose == null || pose->Skeleton == null)
        {
            diag = "hkaPose が null";
            return false;
        }

        var hsk = pose->Skeleton;
        int nBones = hsk->Bones.Length;
        if (nBones <= 0 || pose->ModelPose.Length < nBones || hsk->ReferencePose.Length < nBones)
        {
            diag = $"ボーン数不足 ({nBones})";
            return false;
        }

        nint skelPtr = (nint)hsk;
        if (!_skelCache.TryGetValue(skelPtr, out var sc) || sc.RestModelInv.Length != nBones)
        {
            sc = new SkelCache
            {
                BoneNames = new string[nBones],
                ParentIndices = new short[nBones],
                RestModelInv = new Matrix4x4[nBones],
            };
            var restModel = new Matrix4x4[nBones];
            for (int i = 0; i < nBones; i++)
            {
                string bname = hsk->Bones[i].Name.String ?? "";
                sc.BoneNames[i] = bname;
                if (!string.IsNullOrEmpty(bname) && !sc.NameToIdx.ContainsKey(bname))
                    sc.NameToIdx[bname] = i;
                Matrix4x4 loc = QsToMatrix(hsk->ReferencePose[i]);
                short parent = hsk->ParentIndices[i];
                sc.ParentIndices[i] = parent;
                restModel[i] = (parent >= 0 && parent < i) ? (loc * restModel[parent]) : loc;
                Matrix4x4.Invert(restModel[i], out sc.RestModelInv[i]);
            }
            _skelCache[skelPtr] = sc;
        }

        nameToIdx = sc.NameToIdx;
        skinAll = new Matrix4x4[nBones];
        bonePosModel = new Vector3[nBones];
        for (int i = 0; i < nBones; i++)
        {
            var mp = pose->ModelPose[i];
            Matrix4x4 cur = QsToMatrix(mp);
            skinAll[i] = sc.RestModelInv[i] * cur;
            bonePosModel[i] = new Vector3(mp.Translation.X, mp.Translation.Y, mp.Translation.Z);
        }

        ushort actorRace = GetActorRaceCode(cb);
        diag = $"OK | bones={nBones} race=c{actorRace:D4}";
        return true;
    }

    /// <summary>キャラが実際に使っている骨格の種族コード（例: c0801=ミコッテ女, c1401=アウラ女, c0201=ミドラン女）を取得。</summary>
    public static ushort GetActorRaceCode(CharacterBase* cb)
    {
        if (cb == null) return 0;
        if (cb->Skeleton != null && cb->Skeleton->PartialSkeletonCount > 0)
        {
            var srh = cb->Skeleton->PartialSkeletons[0].SkeletonResourceHandle;
            if (srh != null)
            {
                ushort r = PbdDeformer.ExtractRaceCodeFromPath(ReadStdString(srh->FileName));
                if (r != 0) return r;
            }
        }
        if (cb->GetModelType() == CharacterBase.ModelType.Human)
        {
            var h = (Human*)cb;
            if (h->RaceSexId != 0) return h->RaceSexId;
        }
        return 0;
    }

    /// <summary>
    /// 指定 .mdl の作成元種族 (例: c0201) からキャラ実種族 (例: c0801/c1401) への
    /// human.pbd 種族ボーン補正を乗じた最終スキニング行列配列を返す。
    /// 同一種族 (例: c0201 → c0201) の場合は追加計算ゼロで baseSkin をそのまま返す。
    /// </summary>
    public Matrix4x4[] ApplyPbdForModel(CharacterBase* cb, MdlData? mdl, Matrix4x4[] baseSkin, out string pbdInfo)
    {
        pbdInfo = "";
        if (cb == null || mdl == null || !_pbd.IsLoaded || cb->Skeleton == null || cb->Skeleton->PartialSkeletonCount == 0)
            return baseSkin;

        ushort toRace = GetActorRaceCode(cb);
        if (toRace == 0) return baseSkin;

        ushort fromRace = mdl.SourceRaceCode;
        // Mod ファイル名に cXXXX が含まれない場合（例: ivcs_dwn_gen_c.mdl）は標準ベース (女=0201 / 男=0101) として扱う
        if (fromRace == 0)
            fromRace = PbdDeformer.IsFemaleRace(toRace) ? (ushort)201 : (ushort)101;

        if (fromRace == toRace)
        {
            pbdInfo = $"c{toRace:D4}(一致)";
            return baseSkin;
        }

        var deformMap = _pbd.GetDeformMap(fromRace, toRace);
        if (deformMap == null || deformMap.Count == 0)
            return baseSkin;

        var pose = cb->Skeleton->PartialSkeletons[0].GetHavokPose(0);
        if (pose == null || pose->Skeleton == null) return baseSkin;
        if (!_skelCache.TryGetValue((nint)pose->Skeleton, out var sc) || sc.BoneNames.Length != baseSkin.Length)
            return baseSkin;

        var outSkin = new Matrix4x4[baseSkin.Length];
        for (int i = 0; i < baseSkin.Length; i++)
        {
            // カスタム IVCS ボーン（iv_c_mune_l 等）は親ボーン (j_mune_l 等) の PBD 行列を継承
            Matrix4x4 pbdM = Matrix4x4.Identity;
            int cur = i;
            int guard = 0;
            while (cur >= 0 && cur < sc.BoneNames.Length && guard++ < 16)
            {
                if (deformMap.TryGetValue(sc.BoneNames[cur], out var found))
                {
                    pbdM = found;
                    break;
                }
                int parent = sc.ParentIndices[cur];
                if (parent == cur) break;
                cur = parent;
            }
            outSkin[i] = pbdM * baseSkin[i];
        }

        pbdInfo = $"PBD:c{fromRace:D4}->c{toRace:D4}";
        return outSkin;
    }

    /// <summary>メッシュを指定キャラのスキン行列＋追加変換行列 (toTargetLocal) でスキニングする。</summary>
    public static Vector3[] SkinMeshToSpace(
        MdlData.MeshInfo mesh,
        Dictionary<string, int> nameToIdx,
        Matrix4x4[] skinAll,
        Matrix4x4 toTargetLocal,
        Matrix4x4[]? outVertSkinInOwnModel = null)
    {
        int btLen = mesh.BoneTable.Length;
        var btMats = new Matrix4x4[btLen];
        for (int k = 0; k < btLen; k++)
        {
            btMats[k] = (nameToIdx.TryGetValue(mesh.BoneTable[k], out int bi) && bi < skinAll.Length)
                ? skinAll[bi]
                : Matrix4x4.Identity;
        }

        bool needTransform = toTargetLocal != Matrix4x4.Identity;
        int vc = mesh.VCount;
        var outPos = new Vector3[vc];
        for (int i = 0; i < vc; i++)
        {
            Matrix4x4 s = default;
            int bBase = i * 8;
            for (int k = 0; k < 8; k++)
            {
                float w = mesh.BoneWeight[bBase + k];
                if (w <= 0f) continue;
                int bi = mesh.BoneIdx[bBase + k];
                if (bi < btLen) s += btMats[bi] * w;
            }
            if (s.M44 == 0f) s = Matrix4x4.Identity;
            if (outVertSkinInOwnModel != null) outVertSkinInOwnModel[i] = s;
            Vector3 p = Vector3.Transform(mesh.RestPos[i], s);
            outPos[i] = needTransform ? Vector3.Transform(p, toTargetLocal) : p;
        }
        return outPos;
    }

    /// <summary>
    /// 腕（上腕・前腕）コライダーを top と glv（手首側前腕の継ぎ目を含む）の全 LOD0 メッシュから抽出して追加する。
    /// </summary>
    public static void AppendArmColliders(
        List<ColliderPart> dest,
        MdlData topMdl,
        MdlData? glvMdl,
        MdlData.MeshInfo? preSkinnedMesh,
        Vector3[]? preSkinnedPos,
        Dictionary<string, int> nameToIdx,
        Matrix4x4[] skinTop,
        Matrix4x4[] skinGlv,
        Vector3[] bonePosModel,
        Matrix4x4 toTargetLocal,
        string prefix)
    {
        Vector3 BonePos(string bn) =>
            nameToIdx.TryGetValue(bn, out int i) ? Vector3.Transform(bonePosModel[i], toTargetLocal) : Vector3.Zero;

        var skinnedTop = SkinAllLod0Meshes(topMdl, preSkinnedMesh, preSkinnedPos, nameToIdx, skinTop, toTargetLocal);
        var skinnedArm = new List<(MdlData.MeshInfo mesh, Vector3[] pos)>(skinnedTop);
        if (glvMdl != null)
            skinnedArm.AddRange(SkinAllLod0Meshes(glvMdl, null, null, nameToIdx, skinGlv, toTargetLocal));

        foreach (string side in (string[])["l", "r"])
        {
            if (!nameToIdx.ContainsKey($"j_ude_a_{side}") || !nameToIdx.ContainsKey($"j_ude_b_{side}")) continue;
            var ua = BuildTubePartMulti(
                skinnedTop,
                [$"j_ude_a_{side}", $"n_hkata_{side}", $"n_hhiji_{side}"], 0.35f,
                BonePos($"j_ude_a_{side}"), BonePos($"j_ude_b_{side}"),
                $"{prefix}_{side}_upper_arm",
                maxRayDepth: 0.034f);
            if (ua != null) dest.Add(ua);

            if (nameToIdx.ContainsKey($"j_te_{side}"))
            {
                // 前腕＋肘（j_te は手のひら幅混入を防ぐため引き続き除外、n_hhiji を含めて曲げた肘の隙間を解消）
                var fa = BuildTubePartMulti(
                    skinnedArm,
                    [$"j_ude_b_{side}", $"n_hte_{side}", $"n_hhiji_{side}"], 0.35f,
                    BonePos($"j_ude_b_{side}"), BonePos($"j_te_{side}"),
                    $"{prefix}_{side}_forearm",
                    maxRayDepth: 0.034f);
                if (fa != null) dest.Add(fa);
            }
        }
    }

    /// <summary>太もも・すねコライダーを dwn の全 LOD0 メッシュから抽出して追加する。</summary>
    public static void AppendLegColliders(
        List<ColliderPart> dest,
        MdlData dwnMdl,
        Dictionary<string, int> nameToIdx,
        Matrix4x4[] skinAll,
        Vector3[] bonePosModel,
        Matrix4x4 toTargetLocal,
        string prefix)
    {
        Vector3 BonePos(string bn) =>
            nameToIdx.TryGetValue(bn, out int i) ? Vector3.Transform(bonePosModel[i], toTargetLocal) : Vector3.Zero;

        var skinned = SkinAllLod0Meshes(dwnMdl, null, null, nameToIdx, skinAll, toTargetLocal);

        foreach (string side in (string[])["l", "r"])
        {
            if (!nameToIdx.ContainsKey($"j_asi_a_{side}") || !nameToIdx.ContainsKey($"j_asi_b_{side}")) continue;
            var thigh = BuildTubePartMulti(
                skinned,
                [$"j_asi_a_{side}", $"j_asi_b_{side}", $"iv_shiri_{side}"], 0.35f,
                BonePos($"j_asi_a_{side}"), BonePos($"j_asi_b_{side}"),
                $"{prefix}_{side}_thigh",
                maxRayDepth: 0.085f,
                isLeg: true);
            if (thigh != null) dest.Add(thigh);

            if (nameToIdx.ContainsKey($"j_asi_c_{side}"))
            {
                var shin = BuildTubePartMulti(
                    skinned,
                    [$"j_asi_b_{side}", $"j_asi_c_{side}"], 0.45f,
                    BonePos($"j_asi_b_{side}"), BonePos($"j_asi_c_{side}"),
                    $"{prefix}_{side}_shin",
                    maxRayDepth: 0.055f,
                    isLeg: true);
                if (shin != null) dest.Add(shin);
            }
        }
    }

    /// <summary>
    /// 手・5本指コライダーを glv の全 LOD0 メッシュ（素手本体＋ネイル＋指輪すべて統合）から構築。
    /// 手の近傍にある胸の表面法線（curBreastPos/curBreastNrm）から「胸の表側＝+backN、へこませる奥側＝-backN」
    /// を直接決定するため、胸の上部・正面・横・下、手のひら/手の甲/斜め当て、他キャラの手すべてで確実にへこむ。
    /// </summary>
    public static void AppendHandColliders(
        List<ColliderPart> dest,
        MdlData glvMdl,
        Dictionary<string, int> nameToIdx,
        Matrix4x4[] skinAll,
        Vector3[] bonePosModel,
        Matrix4x4 toTargetLocal,
        Vector3[] breastSurfPos,
        Vector3[] breastSurfNrm,
        Vector3 chestRootMid,
        Vector3 chestForward,
        string prefix,
        out float minDistToChest)
    {
        minDistToChest = float.MaxValue;

        // 全 LOD0 サブメッシュを先にスキニング（ネイル/指輪だけ選んで手本体を捨てるバグを根絶）
        var skinned = SkinAllLod0Meshes(glvMdl, null, null, nameToIdx, skinAll, toTargetLocal);

        foreach (string side in (string[])["l", "r"])
        {
            string teName = $"j_te_{side}";
            if (!nameToIdx.ContainsKey(teName)) continue;

            // 全サブメッシュから対象側の手ボーン（前腕を除く）を持つ頂点・三角形を統合抽出
            var allSubPos = new List<Vector3>(2048);
            var allSubTris = new List<int>(6144);
            foreach (var (mesh, pos) in skinned)
            {
                var hBones = mesh.BoneTable
                    .Where(b => b.EndsWith($"_{side}", StringComparison.OrdinalIgnoreCase)
                                && !b.StartsWith("j_ude_b", StringComparison.OrdinalIgnoreCase)
                                && !b.StartsWith("n_hte", StringComparison.OrdinalIgnoreCase))
                    .ToArray();
                if (hBones.Length == 0) continue;

                var (sp, st) = ExtractSubMesh(mesh, pos, hBones, 0.35f);
                if (sp.Length == 0 || st.Length == 0) continue;

                int vBase = allSubPos.Count;
                allSubPos.AddRange(sp);
                for (int k = 0; k < st.Length; k++)
                    allSubTris.Add(st[k] + vBase);
            }

            if (allSubPos.Count < 10 || allSubTris.Count < 9) continue;

            // ネイル/指輪 Mod に含まれる手首から遠く離れた浮遊ダミー頂点（>16cm）を除外し、
            // 緑枠が胸の上まで垂れ下がって誤爆するのを防ぐ
            Vector3 pTeAnchor = nameToIdx.TryGetValue(teName, out int teIdx)
                ? Vector3.Transform(bonePosModel[teIdx], toTargetLocal)
                : allSubPos[0];

            var rawPos = allSubPos.ToArray();
            var rawTris = allSubTris.ToArray();
            var validV = new bool[rawPos.Length];
            for (int i = 0; i < rawPos.Length; i++)
                validV[i] = Vector3.DistanceSquared(rawPos[i], pTeAnchor) <= 0.16f * 0.16f;

            var filtPos = new List<Vector3>(rawPos.Length);
            var filtTris = new List<int>(rawTris.Length);
            var remap = new int[rawPos.Length];
            Array.Fill(remap, -1);
            for (int i = 0; i + 2 < rawTris.Length; i += 3)
            {
                int a = rawTris[i], b = rawTris[i + 1], c = rawTris[i + 2];
                if (!validV[a] || !validV[b] || !validV[c]) continue;
                if (remap[a] < 0) { remap[a] = filtPos.Count; filtPos.Add(rawPos[a]); }
                if (remap[b] < 0) { remap[b] = filtPos.Count; filtPos.Add(rawPos[b]); }
                if (remap[c] < 0) { remap[c] = filtPos.Count; filtPos.Add(rawPos[c]); }
                filtTris.Add(remap[a]); filtTris.Add(remap[b]); filtTris.Add(remap[c]);
            }
            if (filtPos.Count < 10 || filtTris.Count < 9) continue;

            var subPos = filtPos.ToArray();
            var subTris = filtTris.ToArray();

            Vector3 handCenter = Vector3.Zero;
            Vector3 hMin = new(float.MaxValue), hMax = new(float.MinValue);
            for (int i = 0; i < subPos.Length; i++)
            {
                Vector3 q = subPos[i];
                handCenter += q;
                hMin = Vector3.Min(hMin, q);
                hMax = Vector3.Max(hMax, q);
            }
            handCenter /= subPos.Length;

            // 手の近傍にある胸表面の頂点群から、距離と「胸の表面から外へ出る向き (= +backN)」を直接算出
            Vector3 padMin = hMin - new Vector3(0.08f);
            Vector3 padMax = hMax + new Vector3(0.08f);
            Vector3 nrmSum = Vector3.Zero;
            float wSum = 0f;
            float minSurfDistSq = float.MaxValue;
            Vector3 nearestSurfPt = chestRootMid;
            Vector3 nearestSurfNrm = chestForward;

            for (int i = 0; i < breastSurfPos.Length; i++)
            {
                Vector3 bp = breastSurfPos[i];
                float d2 = Vector3.DistanceSquared(bp, handCenter);
                if (d2 < minSurfDistSq)
                {
                    minSurfDistSq = d2;
                    nearestSurfPt = bp;
                    nearestSurfNrm = breastSurfNrm[i];
                }
                if (bp.X >= padMin.X && bp.X <= padMax.X &&
                    bp.Y >= padMin.Y && bp.Y <= padMax.Y &&
                    bp.Z >= padMin.Z && bp.Z <= padMax.Z)
                {
                    // 手の中心に近い胸表面ほど強く重み付け
                    float w = 1f / (d2 + 0.002f);
                    nrmSum += breastSurfNrm[i] * w;
                    wSum += w;
                }
            }

            float dist = MathF.Sqrt(minSurfDistSq);
            if (dist < minDistToChest) minDistToChest = dist;

            // 胸表面から 45cm 以上離れている手はスキップ
            if (dist > 0.45f) continue;

            // 胸の表面が外へ突き出す向き (+backN)。これを反転した -backN が押し込み方向になる！
            Vector3 backN;
            if (wSum > 0f && nrmSum.LengthSquared() > 1e-8f)
            {
                backN = Vector3.Normalize(nrmSum);
            }
            else if (nearestSurfNrm.LengthSquared() > 1e-8f)
            {
                backN = Vector3.Normalize(nearestSurfNrm);
            }
            else
            {
                Vector3 v = handCenter - (chestRootMid - chestForward * 0.05f);
                backN = v.LengthSquared() > 1e-6f ? Vector3.Normalize(v) : chestForward;
            }

            // 背中側に遠く回っている手（胸表面より 14cm 以上奥）は前側の胸への誤爆を防ぐためスキップ
            if (Vector3.Dot(handCenter - nearestSurfPt, backN) < -0.14f)
                continue;

            // 表面サンプル（頂点＋三角形重心＋大きい三角形の辺中点、3mm 重複除去）。
            // バニラ手などローポリな他キャラの手でも 5 本指に隙間を作らず滑らかに押し込める！
            var (ptsArr, nrmsArr) = BuildSurfaceSamples(subPos, subTris, includeTriCenters: true, dedupVoxelM: 0.003f, includeEdgeMids: true);
            if (ptsArr.Length < 10) continue;

            Vector3 mn = new(float.MaxValue), mx = new(float.MinValue);
            for (int i = 0; i < ptsArr.Length; i++)
            {
                mn = Vector3.Min(mn, ptsArr[i]);
                mx = Vector3.Max(mx, ptsArr[i]);
            }

            dest.Add(new ColliderPart
            {
                Name = $"{prefix}_{side}_hand",
                IsFine = true,
                AabbMin = mn,
                AabbMax = mx,
                PtsFull = ptsArr,
                Nrms = nrmsArr,
                SweepDir = backN,
                SweepDist = 0.065f,
            });
        }
    }

    private static List<(MdlData.MeshInfo mesh, Vector3[] pos)> SkinAllLod0Meshes(
        MdlData mdl,
        MdlData.MeshInfo? preSkinnedMesh,
        Vector3[]? preSkinnedPos,
        Dictionary<string, int> nameToIdx,
        Matrix4x4[] skinAll,
        Matrix4x4 toTargetLocal)
    {
        var list = new List<(MdlData.MeshInfo, Vector3[])>(mdl.Lod0Meshes.Count);
        foreach (var m in mdl.Lod0Meshes)
        {
            if (m == preSkinnedMesh && preSkinnedPos != null)
                list.Add((m, preSkinnedPos));
            else
                list.Add((m, SkinMeshToSpace(m, nameToIdx, skinAll, toTargetLocal)));
        }
        return list;
    }

    private static ColliderPart? BuildTubePartMulti(
        List<(MdlData.MeshInfo mesh, Vector3[] pos)> skinnedMeshes,
        string[] boneNames,
        float thresh,
        Vector3 axisA,
        Vector3 axisB,
        string name,
        float maxRayDepth = 0.090f,
        bool isLeg = false)
    {
        var allSubPos = new List<Vector3>(1024);
        var allSubTris = new List<int>(3072);
        foreach (var (mesh, pos) in skinnedMeshes)
        {
            var (sp, st) = ExtractSubMesh(mesh, pos, boneNames, thresh);
            if (sp.Length == 0 || st.Length == 0) continue;
            int vBase = allSubPos.Count;
            allSubPos.AddRange(sp);
            for (int k = 0; k < st.Length; k++)
                allSubTris.Add(st[k] + vBase);
        }
        if (allSubPos.Count < 10 || allSubTris.Count < 9) return null;

        // 太もも・腕は頂点密度が十分高いため頂点サンプルのみ（＋6mm重複除去）で精度維持＆高速化
        var (allPts, allNrms) = BuildSurfaceSamples(allSubPos.ToArray(), allSubTris.ToArray(), includeTriCenters: false, dedupVoxelM: 0.006f);
        var pts = new List<Vector3>(allPts.Length);
        var nrms = new List<Vector3>(allPts.Length);
        var cores = new List<Vector3>(allPts.Length);
        var radials = new List<Vector3>(allPts.Length);
        Vector3 mn = new(float.MaxValue), mx = new(float.MinValue);

        // 軸に沿った 16 区間の実測半径プロファイルも同時構築（細い腕が胸に埋まった際のカプセル押し戻し用）
        const int segBins = 16;
        var binVals = new List<float>[segBins];
        for (int b = 0; b < segBins; b++) binVals[b] = [];
        Vector3 ab = axisB - axisA;
        float abLenSq = ab.LengthSquared();

        for (int i = 0; i < allPts.Length; i++)
        {
            Vector3 q = allPts[i];
            float u = abLenSq > 1e-10f ? Math.Clamp(Vector3.Dot(q - axisA, ab) / abLenSq, 0f, 1f) : 0.5f;
            Vector3 c = axisA + ab * u;
            Vector3 r = q - c;
            float rl = r.Length();
            if (rl > 1e-6f && Vector3.Dot(allNrms[i], r / rl) > 0.15f)
            {
                pts.Add(q);
                nrms.Add(allNrms[i]);
                cores.Add(c);
                radials.Add(r);
                mn = Vector3.Min(mn, q);
                mx = Vector3.Max(mx, q);

                int bi = Math.Clamp((int)(u * segBins), 0, segBins - 1);
                binVals[bi].Add(rl);
            }
        }
        if (pts.Count < 10) return null;

        // 脚(太もも)は 75 パーセンタイル、腕・肘は自然な実寸に合う 58 パーセンタイルを採用
        float pct = isLeg ? 0.75f : 0.58f;
        var segRadius = new float[segBins];
        float globalSum = 0f;
        int globalCnt = 0;
        for (int b = 0; b < segBins; b++)
        {
            if (binVals[b].Count >= 3)
            {
                binVals[b].Sort();
                float rv = binVals[b][Math.Clamp((int)(binVals[b].Count * pct), 0, binVals[b].Count - 1)];
                segRadius[b] = rv;
                globalSum += rv;
                globalCnt++;
            }
        }
        float fallbackR = globalCnt > 0 ? (globalSum / globalCnt) : 0.035f;
        // 空ビンを近傍ビンで補間して軸全長に穴を残さない
        for (int b = 0; b < segBins; b++)
        {
            if (segRadius[b] > 0f) continue;
            float leftR = 0f, rightR = 0f;
            for (int l = b - 1; l >= 0; l--) if (segRadius[l] > 0f) { leftR = segRadius[l]; break; }
            for (int r = b + 1; r < segBins; r++) if (segRadius[r] > 0f) { rightR = segRadius[r]; break; }
            segRadius[b] = (leftR > 0f && rightR > 0f) ? 0.5f * (leftR + rightR)
                : (leftR > 0f ? leftR : (rightR > 0f ? rightR : fallbackR));
        }

        return new ColliderPart
        {
            Name = name,
            IsFine = false,
            IsLeg = isLeg,
            AabbMin = mn,
            AabbMax = mx,
            PtsFull = pts.ToArray(),
            Nrms = nrms.ToArray(),
            Core = cores.ToArray(),
            Radial = radials.ToArray(),
            AxisA = axisA,
            AxisB = axisB,
            SegRadius = segRadius,
            MaxRayDepth = maxRayDepth,
        };
    }

    private static (Vector3[] subPos, int[] subTris) ExtractSubMesh(
        MdlData.MeshInfo mesh,
        Vector3[] pos,
        string[] boneNames,
        float thresh)
    {
        var idxSet = new HashSet<int>();
        foreach (var bn in boneNames)
        {
            int bi = Array.FindIndex(mesh.BoneTable, x => x.Equals(bn, StringComparison.OrdinalIgnoreCase));
            if (bi >= 0) idxSet.Add(bi);
        }
        if (idxSet.Count == 0) return ([], []);

        int vc = mesh.VCount;
        var mask = new bool[vc];
        for (int i = 0; i < vc; i++)
        {
            float w = 0f;
            int bBase = i * 8;
            for (int k = 0; k < 8; k++)
            {
                if (mesh.BoneWeight[bBase + k] > 0f && idxSet.Contains(mesh.BoneIdx[bBase + k]))
                    w += mesh.BoneWeight[bBase + k];
            }
            if (w >= thresh) mask[i] = true;
        }

        var remap = new int[vc];
        Array.Fill(remap, -1);
        var subPos = new List<Vector3>(vc / 3);
        var subTris = new List<int>(mesh.Tris.Length / 3);
        var tris = mesh.Tris;

        for (int i = 0; i + 2 < tris.Length; i += 3)
        {
            int a = tris[i], b = tris[i + 1], c = tris[i + 2];
            if (a >= vc || b >= vc || c >= vc) continue;
            if (!mask[a] || !mask[b] || !mask[c]) continue;
            if (remap[a] < 0) { remap[a] = subPos.Count; subPos.Add(pos[a]); }
            if (remap[b] < 0) { remap[b] = subPos.Count; subPos.Add(pos[b]); }
            if (remap[c] < 0) { remap[c] = subPos.Count; subPos.Add(pos[c]); }
            subTris.Add(remap[a]);
            subTris.Add(remap[b]);
            subTris.Add(remap[c]);
        }

        return (subPos.ToArray(), subTris.ToArray());
    }

    private static (Vector3[] pts, Vector3[] nrms) BuildSurfaceSamples(
        Vector3[] pos,
        int[] tris,
        bool includeTriCenters = true,
        float dedupVoxelM = 0f,
        bool includeEdgeMids = false)
    {
        int n = pos.Length;
        var vn = new Vector3[n];
        int triCnt = tris.Length / 3;
        var tc = includeTriCenters ? new List<Vector3>(triCnt * (includeEdgeMids ? 4 : 1)) : null;
        var fnList = includeTriCenters ? new List<Vector3>(triCnt * (includeEdgeMids ? 4 : 1)) : null;

        for (int i = 0; i + 2 < tris.Length; i += 3)
        {
            int a = tris[i], b = tris[i + 1], c = tris[i + 2];
            Vector3 pa = pos[a], pb = pos[b], pc = pos[c];
            Vector3 fn = Vector3.Cross(pb - pa, pc - pa);
            float fl = fn.Length();
            if (fl > 1e-10f)
            {
                vn[a] += fn;
                vn[b] += fn;
                vn[c] += fn;
                if (includeTriCenters)
                {
                    Vector3 fnu = fn / fl;
                    tc!.Add((pa + pb + pc) * (1f / 3f));
                    fnList!.Add(fnu);
                    if (includeEdgeMids)
                    {
                        // ローポリ手袋・バニラ手の指や手のひらの穴を完全に塞ぐため辺の中点も補間
                        if (Vector3.DistanceSquared(pa, pb) > 0.005f * 0.005f) { tc.Add(0.5f * (pa + pb)); fnList.Add(fnu); }
                        if (Vector3.DistanceSquared(pb, pc) > 0.005f * 0.005f) { tc.Add(0.5f * (pb + pc)); fnList.Add(fnu); }
                        if (Vector3.DistanceSquared(pc, pa) > 0.005f * 0.005f) { tc.Add(0.5f * (pc + pa)); fnList.Add(fnu); }
                    }
                }
            }
        }

        int extra = includeTriCenters ? tc!.Count : 0;
        if (dedupVoxelM <= 0f)
        {
            var outPts = new Vector3[n + extra];
            var outNrms = new Vector3[n + extra];
            for (int i = 0; i < n; i++)
            {
                outPts[i] = pos[i];
                float l = vn[i].Length();
                outNrms[i] = l > 1e-10f ? (vn[i] / l) : Vector3.UnitZ;
            }
            for (int i = 0; i < extra; i++)
            {
                outPts[n + i] = tc![i];
                outNrms[n + i] = fnList![i];
            }
            return (outPts, outNrms);
        }

        // 空間格子で極近接の重複サンプルを間引き（UVシーム重複や密集ポリゴンを高速化）
        float invV = 1f / dedupVoxelM;
        var seen = new HashSet<long>(n);
        var dPts = new List<Vector3>(n);
        var dNrms = new List<Vector3>(n);

        static long VKey(Vector3 p, float inv) =>
            ((long)((int)MathF.Floor(p.X * inv) + 0x100000) << 42)
            | ((long)((int)MathF.Floor(p.Y * inv) + 0x100000) << 21)
            | (uint)((int)MathF.Floor(p.Z * inv) + 0x100000);

        for (int i = 0; i < n; i++)
        {
            if (!seen.Add(VKey(pos[i], invV))) continue;
            dPts.Add(pos[i]);
            float l = vn[i].Length();
            dNrms.Add(l > 1e-10f ? (vn[i] / l) : Vector3.UnitZ);
        }
        for (int i = 0; i < extra; i++)
        {
            Vector3 p = tc![i];
            if (!seen.Add(VKey(p, invV))) continue;
            dPts.Add(p);
            dNrms.Add(fnList![i]);
        }
        return (dPts.ToArray(), dNrms.ToArray());
    }

    private static Vector3 PointToSegment(Vector3 p, Vector3 a, Vector3 b)
    {
        Vector3 ab = b - a;
        float denom = ab.LengthSquared();
        if (denom < 1e-10f) return a;
        float t = Math.Clamp(Vector3.Dot(p - a, ab) / denom, 0f, 1f);
        return a + ab * t;
    }

    private static Matrix4x4 QsToMatrix(in hkQsTransformf q)
    {
        var s = new Vector3(q.Scale.X, q.Scale.Y, q.Scale.Z);
        var r = new Quaternion(q.Rotation.X, q.Rotation.Y, q.Rotation.Z, q.Rotation.W);
        r = r.LengthSquared() > 1e-8f ? Quaternion.Normalize(r) : Quaternion.Identity;
        var t = new Vector3(q.Translation.X, q.Translation.Y, q.Translation.Z);
        return Matrix4x4.CreateScale(s) * Matrix4x4.CreateFromQuaternion(r) * Matrix4x4.CreateTranslation(t);
    }

    private byte[]? TryReadModelBytes(string rawName, int objIdx, out string sourceDesc)
    {
        string cleaned = rawName.Trim();
        int bar = cleaned.LastIndexOf('|');
        string candidate = bar >= 0 ? cleaned[(bar + 1)..] : cleaned;
        if (File.Exists(candidate))
        {
            sourceDesc = "実ファイル直読";
            return File.ReadAllBytes(candidate);
        }

        try
        {
            var sub = _pi.GetIpcSubscriber<string, int, string>("Penumbra.ResolveGameObjectPath");
            string resolved = sub.InvokeFunc(candidate, objIdx);
            if (!string.IsNullOrEmpty(resolved) && File.Exists(resolved))
            {
                sourceDesc = "Penumbra IPC";
                return File.ReadAllBytes(resolved);
            }
        }
        catch { }

        try
        {
            var sub2 = _pi.GetIpcSubscriber<string, string>("Penumbra.ResolvePlayerPath");
            string resolved = sub2.InvokeFunc(candidate);
            if (!string.IsNullOrEmpty(resolved) && File.Exists(resolved))
            {
                sourceDesc = "Penumbra Player IPC";
                return File.ReadAllBytes(resolved);
            }
        }
        catch { }

        try
        {
            var file = _data.GetFile(candidate);
            if (file is { Data.Length: > 0 })
            {
                sourceDesc = "バニラ";
                return file.Data;
            }
        }
        catch { }

        sourceDesc = "読込失敗";
        return null;
    }

    private static string ReadStdString(FFXIVClientStructs.STD.StdString s)
    {
        try
        {
            ReadOnlySpan<byte> span = s;
            int len = span.IndexOf((byte)0);
            if (len >= 0) span = span[..len];
            return Encoding.UTF8.GetString(span);
        }
        catch
        {
            return "";
        }
    }
}
