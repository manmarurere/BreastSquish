using System.Collections.Concurrent;
using System.Numerics;
using System.Threading.Tasks;

namespace BreastSquish;

/// <summary>
/// コライダー 1 部位（太もも・すね・上腕・前腕・手5本指）の表現。
/// すべて「対象キャラのモデル空間」に変換された状態で渡される。
/// </summary>
public sealed class ColliderPart
{
    public string Name = "";
    public bool IsFine;             // true = 手・5本指（2Dシルエット掃引押し込み）
    public bool IsLeg;              // true = 太もも・すね（脚用太さ倍率を適用、false = 腕用）
    public Vector3 AabbMin;
    public Vector3 AabbMax;

    // 共通サンプル点（頂点＋三角形重心）
    public Vector3[] PtsFull = [];
    public Vector3[] Nrms = [];
    public Vector3[] Core = [];
    public Vector3[] Radial = [];

    // チューブ部位（腕・脚）用の骨芯セグメント＆実測半径プロファイル（細い腕の貫通・埋没を100%解消）
    public Vector3 AxisA;
    public Vector3 AxisB;
    public float[] SegRadius = [];
    public float MaxRayDepth = 0.090f; // 表皮から何m奥の芯までを「埋没」とみなすか（背中側誤爆防止）

    // 手・指専用（2Dシルエット掃引）
    public Vector3 SweepDir;        // 胸から離れる側（押し込みの逆方向）
    public float SweepDist = 0.055f;
    public Vector3 UAx;
    public Vector3 VAx;
    public Vector2[] Uv2D = [];
    public float[] ZProj = [];
    public SpatialHash2D? Hash2D;
}

/// <summary>手動押し当て玉 1 個の設定。</summary>
public struct ManualSphereSpec
{
    public bool Enabled;
    public int AnchorTarget;   // 0=左胸先端, 1=右胸先端, 2=両胸中央
    public float OffsetX;
    public float OffsetY;
    public float OffsetZ;
    public float Radius;
}

/// <summary>ステップ 3 本実装の軟体衝突パラメータ（部位別の細かい調整に対応）。</summary>
public struct SquishParams
{
    public float Strength;         // へこみの強さ全体倍率 (0.0〜1.0、既定 0.85)
    public float LegRadiusScale;   // 太もも・脚の当たり判定太さ倍率 (0.5〜1.3、既定 1.00)
    public float LegMarginMm;      // 太もも・脚のしきい値 (-10〜+5mm、既定 0.5mm)
    public float ArmRadiusScale;   // 腕の当たり判定太さ倍率 (0.4〜1.2、既定 0.75)
    public float ArmMarginMm;      // 腕のしきい値 (-10〜+5mm、既定 0.0mm)
    public float HandRadiusScale;  // 手・5本指の反応範囲倍率 (0.6〜1.4、既定 1.00)
    public float HandMarginMm;     // 手・5本指のしきい値 (-10〜+5mm、既定 0.8mm)
    public float MaxDepthMm;       // 1頂点あたりの最大へこみ深さ上限 (6〜80mm、既定 48mm)
    public float SmoothSigmaMm;    // 空間平滑化半径 (既定 17mm: 大きいほどなだらか)
    public float BulgeRatio;       // 押し潰された肉の周囲への盛り上がり率 (既定 0.80)
    public float CleavagePush;     // 左右胸同士の押し合い強さ (既定 0.85)
    public bool RecalcNormals;     // 法線再計算
    public bool CollideSelfLegs;
    public bool CollideSelfArms;
    public bool CollideSelfHands;
    public bool CollideOtherActors;
    public ManualSphereSpec Sphere1;
    public ManualSphereSpec Sphere2;
}

/// <summary>
/// ステップ 1 (v4.1) の「本物の肌表面衝突＋段階膨張＋手2D掃引＋体積保存バルジ＋空間グリッド変位場」
/// を C# で高速実装したリアルタイム軟体ソルバー。
/// </summary>
public sealed class SquishSolver
{
    private readonly SpatialGridSmoother _smootherL = new();
    private readonly SpatialGridSmoother _smootherR = new();
    private readonly SpatialGridSmoother _smootherAll = new();
    private readonly SpatialHash3D _hash3D = new(0.050f);

    // 使い回しバッファ（溶接頂点数 nw 基準）
    private Vector3[] _pos0 = [];
    private Vector3[] _pos = [];
    private Vector3[] _prevPos = [];
    private Vector3[] _disp = [];
    private Vector3[] _dispSmooth = [];
    private Vector3[] _dispSmoothL = [];
    private Vector3[] _dispSmoothR = [];
    private Vector3[] _radialOut = [];
    private Vector3[] _bulgeDisp = [];
    private Vector3[] _hitNrm = [];
    private Vector3[] _wNrm = [];
    private float[] _stepDepth = [];
    private float[] _inward = [];
    private bool[] _isContact = [];
    private float[] _vAreas = [];
    private float[] _wl = [];
    private float[] _wr = [];
    private float[] _wAny = [];
    private float[] _mobW = [];
    private bool[] _isLeft = [];
    private bool[] _isRight = [];
    private Vector3[] _scaledPts = [];
    private Vector3[] _handDirPts = [];
    private float[] _handRadVals = [];
    private Vector3 _curLRoot;
    private Vector3 _curRRoot;
    private Vector3 _curChestBack;
    private Vector3 _curMidOrigin;
    private Vector3 _curMuneLeft = Vector3.UnitX;
    private Vector3 _curMuneUp = Vector3.UnitY;
    private Vector3 _curMuneFwd = Vector3.UnitZ;

    // 公開用の直近計算結果（手動球体の 3D オーバーレイ可視化・診断用）
    public Vector3 LastSphere1ModelCenter { get; private set; }
    public Vector3 LastSphere2ModelCenter { get; private set; }
    public Vector3 LastLeftTipModel { get; private set; }
    public Vector3 LastRightTipModel { get; private set; }
    public int LastContactVerts { get; private set; }
    public float LastMaxDispMm { get; private set; }
    public string LastHitSummary { get; private set; } = "なし";
    public string LastArmDiag { get; private set; } = "";

    private static readonly float[] InflationSteps = [0.30f, 0.60f, 0.85f, 1.00f];

    public void Solve(
        MdlData.MeshInfo mesh,
        Vector3[] curSkinnedPos,
        Vector3 muneLPos,
        Vector3 muneRPos,
        Vector3 muneForward,
        Vector3 muneLeft,
        Vector3 muneUp,
        List<ColliderPart> colliders,
        SquishParams p,
        Vector3[] outDefPos,
        Vector3[] outDefNrm)
    {
        int vc = mesh.VCount;
        int nw = mesh.WeldedCount;
        EnsureArrays(nw);

        // 0) 溶接頂点座標と左右胸ウェイトを集計
        Array.Clear(_pos0, 0, nw);
        Array.Clear(_wl, 0, nw);
        Array.Clear(_wr, 0, nw);
        var counts = new int[nw];
        for (int i = 0; i < vc; i++)
        {
            int wi = mesh.OrigToWeld[i];
            _pos0[wi] += curSkinnedPos[i];
            _wl[wi] += mesh.MuneLWeight[i];
            _wr[wi] += mesh.MuneRWeight[i];
            counts[wi]++;
        }

        float wPeak = 1e-5f;
        for (int i = 0; i < nw; i++)
        {
            if (counts[i] > 1)
            {
                float inv = 1f / counts[i];
                _pos0[i] *= inv;
                _wl[i] *= inv;
                _wr[i] *= inv;
            }
            if (_wl[i] > wPeak) wPeak = _wl[i];
            if (_wr[i] > wPeak) wPeak = _wr[i];
        }

        // 左右の胸領域・付け根固定ウェイト・AABB を構築
        var activeList = new List<int>(nw / 2);
        Vector3 lMin = new(float.MaxValue), lMax = new(float.MinValue);
        Vector3 rMin = new(float.MaxValue), rMax = new(float.MinValue);
        Vector3 lSum = Vector3.Zero, rSum = Vector3.Zero;
        int lCnt = 0, rCnt = 0;
        Vector3 anchorL = muneLPos, anchorR = muneRPos;
        float bestFwdL = float.NegativeInfinity, bestFwdR = float.NegativeInfinity;
        Vector3 midOrigin = 0.5f * (muneLPos + muneRPos);

        for (int i = 0; i < nw; i++)
        {
            float sl = Smoothstep(0.05f, 0.68f, _wl[i] / wPeak);
            float sr = Smoothstep(0.05f, 0.68f, _wr[i] / wPeak);
            float wa = MathF.Min(sl + sr, 1f);
            _wl[i] = sl;
            _wr[i] = sr;
            _wAny[i] = wa;
            _mobW[i] = Smoothstep(0.02f, 0.28f, wa);
            bool isL = sl > 0.01f && sl >= sr;
            bool isR = sr > 0.01f && sr > sl;
            _isLeft[i] = isL;
            _isRight[i] = isR;

            if (wa > 0.005f) activeList.Add(i);

            if (isL)
            {
                lMin = Vector3.Min(lMin, _pos0[i]);
                lMax = Vector3.Max(lMax, _pos0[i]);
                if (sl > 0.4f)
                {
                    lSum += _pos0[i]; lCnt++;
                    float f = Vector3.Dot(_pos0[i] - midOrigin, muneForward);
                    if (f > bestFwdL) { bestFwdL = f; anchorL = _pos0[i]; }
                }
            }
            else if (isR)
            {
                rMin = Vector3.Min(rMin, _pos0[i]);
                rMax = Vector3.Max(rMax, _pos0[i]);
                if (sr > 0.4f)
                {
                    rSum += _pos0[i]; rCnt++;
                    float f = Vector3.Dot(_pos0[i] - midOrigin, muneForward);
                    if (f > bestFwdR) { bestFwdR = f; anchorR = _pos0[i]; }
                }
            }
        }

        int[] active = activeList.ToArray();
        Vector3 breastMin = Vector3.Min(lMin, rMin) - new Vector3(0.08f);
        Vector3 breastMax = Vector3.Max(lMax, rMax) + new Vector3(0.08f);

        // 手動押し当て玉の最終モデル空間中心を計算（オーバーレイ可視化でもこの値をそのまま使う！）
        Vector3 ComputeSphereCenter(in ManualSphereSpec sp)
        {
            Vector3 anc = sp.AnchorTarget switch
            {
                0 => anchorL,
                1 => anchorR,
                _ => 0.5f * (anchorL + anchorR),
            };
            float rad = MathF.Max(sp.Radius, 0.015f);
            return anc
                + muneForward * (rad - 0.025f)
                + muneLeft * sp.OffsetX
                + muneUp * sp.OffsetY
                + muneForward * sp.OffsetZ;
        }
        LastLeftTipModel = anchorL;
        LastRightTipModel = anchorR;
        LastSphere1ModelCenter = ComputeSphereCenter(p.Sphere1);
        LastSphere2ModelCenter = ComputeSphereCenter(p.Sphere2);

        // 胸 AABB に近接するコライダーだけを選別（遠くの部位は 0ms でスキップ！）
        var nearColliders = new List<ColliderPart>(colliders.Count);
        foreach (var c in colliders)
        {
            if (c.PtsFull.Length == 0) continue;
            float pad = c.IsFine ? (c.SweepDist + 0.04f) : 0.06f;
            if (c.AabbMax.X + pad < breastMin.X || c.AabbMin.X - pad > breastMax.X ||
                c.AabbMax.Y + pad < breastMin.Y || c.AabbMin.Y - pad > breastMax.Y ||
                c.AabbMax.Z + pad < breastMin.Z || c.AabbMin.Z - pad > breastMax.Z)
                continue;
            nearColliders.Add(c);
        }

        bool anyManual = p.Sphere1.Enabled || p.Sphere2.Enabled;
        if (nearColliders.Count == 0 && !anyManual && p.CleavagePush <= 0.001f)
        {
            // 衝突対象ゼロなら即パススルー
            Array.Copy(curSkinnedPos, outDefPos, vc);
            ComputeWeldedNormals(mesh, _pos0, outDefNrm);
            LastContactVerts = 0;
            LastMaxDispMm = 0f;
            LastHitSummary = "接触なし";
            return;
        }

        // 左右グリッド平滑化ドメイン（各胸＋付け根4cm圏内の固定頂点）＋両胸共有ドメイン（谷間ブリッジの段差防止用）
        var lDomList = new List<int>(nw / 2);
        var rDomList = new List<int>(nw / 2);
        var bothDomList = new List<int>(nw);
        Vector3 lMinP = lMin - new Vector3(0.04f), lMaxP = lMax + new Vector3(0.04f);
        Vector3 rMinP = rMin - new Vector3(0.04f), rMaxP = rMax + new Vector3(0.04f);
        Vector3 bMinP = Vector3.Min(lMinP, rMinP), bMaxP = Vector3.Max(lMaxP, rMaxP);
        for (int i = 0; i < nw; i++)
        {
            Vector3 q = _pos0[i];
            bool inL = _isLeft[i] || (_wAny[i] < 0.02f && InBox(q, lMinP, lMaxP));
            bool inR = _isRight[i] || (_wAny[i] < 0.02f && InBox(q, rMinP, rMaxP));
            if (inL) lDomList.Add(i);
            if (inR) rDomList.Add(i);
            if (_isLeft[i] || _isRight[i] || (_wAny[i] < 0.02f && InBox(q, bMinP, bMaxP))) bothDomList.Add(i);
        }
        int[] lDomain = lDomList.ToArray();
        int[] rDomain = rDomList.ToArray();
        int[] bothDomain = bothDomList.ToArray();

        // 頂点面積と胸中心からの外向き単位ベクトル（乳首の細かい起伏に影響されないバルジ方向）
        ComputeVertexAreas(mesh.WeldedTris, _pos0, _vAreas, nw);
        Vector3 lMean = lCnt > 0 ? (lSum / lCnt) : muneLPos;
        Vector3 rMean = rCnt > 0 ? (rSum / rCnt) : muneRPos;
        // 谷間の中央は、Brio で胸ボーンが交差していてもズレない「実際の左右胸重心の中点」を使う
        midOrigin = 0.5f * (lMean + rMean);
        // 実際の左右胸の先端（乳首位置）：各胸の重心から見て最も前 (+muneForward) かつ付け根から遠い頂点
        Vector3 lCoreCenter = 0.45f * muneLPos + 0.55f * lMean;
        Vector3 rCoreCenter = 0.45f * muneRPos + 0.55f * rMean;
        // カプセル押し戻し＆360°球面手押し込みの基準アンカー（実際の各胸重心の真裏＝肋骨側。
        // Brio で j_mune_l/r の根元座標を谷間に寄せて交差させているポーズでも絶対に左右がズレない！）
        Vector3 lRootAnchor = 0.25f * muneLPos + 0.75f * (lMean - muneForward * 0.065f);
        Vector3 rRootAnchor = 0.25f * muneRPos + 0.75f * (rMean - muneForward * 0.065f);
        _curLRoot = lRootAnchor;
        _curRRoot = rRootAnchor;
        // 背中側判定は胸の付け根よりさらに奥（肋骨・背骨ライン）基準にして、
        // 体側で胸の横を挟む上腕・肘の判定が「背中側扱い」で消えるのを防ぐ
        _curChestBack = 0.5f * (muneLPos + muneRPos) - muneForward * 0.065f;
        _curMidOrigin = midOrigin;
        _curMuneLeft = muneLeft;
        _curMuneUp = muneUp;
        _curMuneFwd = muneForward;
        Array.Clear(_radialOut, 0, nw);
        for (int i = 0; i < nw; i++)
        {
            if (_isLeft[i])
            {
                Vector3 v = _pos0[i] - lCoreCenter;
                _radialOut[i] = v.LengthSquared() > 1e-8f ? Vector3.Normalize(v) : muneForward;
            }
            else if (_isRight[i])
            {
                Vector3 v = _pos0[i] - rCoreCenter;
                _radialOut[i] = v.LengthSquared() > 1e-8f ? Vector3.Normalize(v) : muneForward;
            }
        }

        // 作業座標を初期化
        Array.Copy(_pos0, _pos, nw);
        float legMargin = Math.Clamp(p.LegMarginMm * 0.001f, -0.015f, 0.010f);
        float armMargin = Math.Clamp(p.ArmMarginMm * 0.001f, -0.015f, 0.010f);
        float handMargin = Math.Clamp(p.HandMarginMm * 0.001f, -0.015f, 0.010f);
        float smoothSigma = Math.Clamp(p.SmoothSigmaMm * 0.001f, 0.007f, 0.032f);
        float strength = Math.Clamp(p.Strength <= 0f ? 0f : p.Strength, 0f, 1.2f);
        float legScale = Math.Clamp(p.LegRadiusScale <= 0f ? 1.00f : p.LegRadiusScale, 0.45f, 1.35f);
        float armScale = Math.Clamp(p.ArmRadiusScale <= 0f ? 0.95f : p.ArmRadiusScale, 0.35f, 1.45f);
        float handScale = Math.Clamp(p.HandRadiusScale <= 0f ? 1.00f : p.HandRadiusScale, 0.55f, 1.50f);
        float maxDepthM = Math.Clamp((p.MaxDepthMm <= 0f ? 48f : p.MaxDepthMm) * 0.001f, 0.006f, 0.095f);

        if (strength <= 0.001f)
        {
            Array.Copy(curSkinnedPos, outDefPos, vc);
            ComputeWeldedNormals(mesh, _pos0, outDefNrm);
            LastContactVerts = 0;
            LastMaxDispMm = 0f;
            LastHitSummary = "強さ 0%";
            return;
        }

        void SmoothBreastDisp(float sigma)
        {
            for (int i = 0; i < nw; i++) _disp[i] = _pos[i] - _pos0[i];
            _smootherL.SmoothDisp(_pos0, _disp, _dispSmoothL, lDomain, sigma);
            _smootherR.SmoothDisp(_pos0, _disp, _dispSmoothR, rDomain, sigma);
            for (int k = 0; k < active.Length; k++)
            {
                int i = active[k];
                if (_isLeft[i]) _pos[i] = _pos0[i] + _dispSmoothL[i] * _wAny[i];
                else if (_isRight[i]) _pos[i] = _pos0[i] + _dispSmoothR[i] * _wAny[i];
            }
        }

        // 2スケール弾性連動：
        // ① 胸全体への広域伝達（上半分だけ深く押されて下半分が棚のように突き出る現象を防止）
        // ② 谷間ブリッジの両胸共有奥行き連動（両前腕の隙間の谷間だけ 0mm で尖って飛び出る現象を根絶）
        void ApplyBroadElasticCoupling(float broadSigma, float freeBlend, float cleavageBlend)
        {
            for (int i = 0; i < nw; i++) _disp[i] = _pos[i] - _pos0[i];
            _smootherL.SmoothDisp(_pos0, _disp, _dispSmoothL, lDomain, broadSigma);
            _smootherR.SmoothDisp(_pos0, _disp, _dispSmoothR, rDomain, broadSigma);
            _smootherAll.SmoothDisp(_pos0, _disp, _dispSmooth, bothDomain, broadSigma * 0.90f);

            for (int k = 0; k < active.Length; k++)
            {
                int i = active[k];
                Vector3 curD = _disp[i];
                Vector3 broadD = (_isLeft[i] ? _dispSmoothL[i] : _dispSmoothR[i]) * _wAny[i];

                // 直接押されていない周囲の肉ほど広域弾性に追従し、胸全体がひとつの柔らかい塊として動く
                float contactF = Math.Clamp(_stepDepth[i] / 0.008f, 0f, 1f);
                float blend = freeBlend * (1f - 0.80f * contactF);
                Vector3 outD = Vector3.Lerp(curD, broadD, blend);

                // 谷間中央 (|X| < 6.8cm) は左右の奥行き (muneForward) と上下 (muneUp) を両胸で共有して
                // 両腕のすき間の谷間だけが取り残されて角（^）のように飛び出るのを防ぐ
                // （左右方向 muneLeft は独立維持するので、太ももの寄せや谷間の押し合いは崩れない）
                float clvDist = MathF.Abs(Vector3.Dot(_pos0[i] - midOrigin, muneLeft));
                float clvW = (1f - Smoothstep(0.012f, 0.068f, clvDist)) * cleavageBlend;
                if (clvW > 0.005f)
                {
                    Vector3 allD = _dispSmooth[i] * _wAny[i];
                    float curF = Vector3.Dot(outD, muneForward);
                    float allF = Vector3.Dot(allD, muneForward);
                    // 奥方向 (-muneForward) に引っ張られる方向のみ強く共有（前に飛び出させない）
                    if (allF < curF)
                        outD += muneForward * ((allF - curF) * clvW);

                    float curU = Vector3.Dot(outD, muneUp);
                    float allU = Vector3.Dot(allD, muneUp);
                    outD += muneUp * ((allU - curU) * (clvW * 0.65f));
                }

                _pos[i] = _pos0[i] + outD;
            }
        }

        void ApplyManualSpheres(float scale, bool recordNormal)
        {
            void PushSphere(in ManualSphereSpec sp, Vector3 center)
            {
                if (!sp.Enabled) return;
                float r = MathF.Max(sp.Radius, 0.015f) * scale;
                float r2 = r * r;
                for (int k = 0; k < active.Length; k++)
                {
                    int i = active[k];
                    Vector3 diff = _pos[i] - center;
                    float d2 = diff.LengthSquared();
                    if (d2 < r2 && d2 > 1e-9f)
                    {
                        float d = MathF.Sqrt(d2);
                        Vector3 n = diff / d;
                        float pen = MathF.Min((r - d), 0.035f) * _mobW[i];
                        _pos[i] += n * pen;
                        _stepDepth[i] += pen;
                        if (recordNormal) _hitNrm[i] += n * pen;
                    }
                }
            }
            PushSphere(p.Sphere1, LastSphere1ModelCenter);
            PushSphere(p.Sphere2, LastSphere2ModelCenter);
        }

        void ApplyCleavage(float gap)
        {
            if (p.CleavagePush <= 0.001f) return;
            for (int k = 0; k < active.Length; k++)
            {
                int i = active[k];
                float signed = Vector3.Dot(_pos[i] - midOrigin, muneLeft);
                float signed0 = Vector3.Dot(_pos0[i] - midOrigin, muneLeft);
                if (_isLeft[i])
                {
                    // 元のポーズから既にくっついている谷間を勝手に引き剥がして隙間を作らない！
                    // 外力（太もも・腕等）で初期位置よりさらに内側へ押された分だけ押し返す
                    float limit = MathF.Min(gap, signed0);
                    float over = (limit - signed) * p.CleavagePush;
                    if (over > 0f)
                    {
                        float pm = over * _mobW[i];
                        _pos[i] += muneLeft * pm;
                        _stepDepth[i] += pm * 0.7f;
                    }
                }
                else if (_isRight[i])
                {
                    float limit = MathF.Max(-gap, signed0);
                    float over = (signed - limit) * p.CleavagePush;
                    if (over > 0f)
                    {
                        float pm = over * _mobW[i];
                        _pos[i] -= muneLeft * pm;
                        _stepDepth[i] += pm * 0.7f;
                    }
                }
            }
        }

        // ---- フェーズ 1: 段階的インフレーション（太もも・腕）＋ 360° 球面押し込み（手・5本指） ----
        var hitParts = new List<string>();
        for (int si = 0; si < InflationSteps.Length; si++)
        {
            float infl = InflationSteps[si];
            Array.Clear(_stepDepth, 0, nw);
            ProjectColliders(nearColliders, active, infl, legScale, armScale, handScale, legMargin, armMargin, handMargin, 0.034f, recordNormal: false, si == InflationSteps.Length - 1 ? hitParts : null);
            ApplyManualSpheres(infl, recordNormal: false);
            ApplyCleavage(0.0008f);

            SmoothBreastDisp(smoothSigma * 1.15f);
            if (si == InflationSteps.Length - 1)
                ApplyBroadElasticCoupling(0.048f, freeBlend: 0.22f, cleavageBlend: 0.40f);

            ProjectColliders(nearColliders, active, infl, legScale, armScale, handScale, legMargin, armMargin, handMargin, 0.022f, recordNormal: false);
            ApplyManualSpheres(infl, recordNormal: false);
            ApplyCleavage(0.0008f);
        }

        // ---- フェーズ 2: 体積保存バルジ（多重計上なし・実際の総押し込み体積から1回で正確に還元） ----
        int contactCount = 0;
        Array.Clear(_isContact, 0, nw);
        Array.Clear(_inward, 0, nw);
        for (int k = 0; k < active.Length; k++)
        {
            int i = active[k];
            float inw = -Vector3.Dot(_pos[i] - _pos0[i], _radialOut[i]);
            if (inw > 0f) _inward[i] = inw;
            if (inw > 0.0020f || _stepDepth[i] > 0.0005f)
            {
                _isContact[i] = true;
                contactCount++;
            }
        }

        if (p.BulgeRatio > 0.001f && contactCount > 0)
        {
            Array.Clear(_bulgeDisp, 0, nw);
            ApplySideBulge(active, isLeftSide: true, p.BulgeRatio);
            ApplySideBulge(active, isLeftSide: false, p.BulgeRatio);

            float bSig = MathF.Max(smoothSigma * 1.25f, 0.015f);
            _smootherL.SmoothDisp(_pos0, _bulgeDisp, _dispSmoothL, lDomain, bSig);
            _smootherR.SmoothDisp(_pos0, _bulgeDisp, _dispSmoothR, rDomain, bSig);
            for (int k = 0; k < active.Length; k++)
            {
                int i = active[k];
                if (_isLeft[i]) _pos[i] += _dispSmoothL[i] * _wl[i];
                else if (_isRight[i]) _pos[i] += _dispSmoothR[i] * _wr[i];
            }
        }

        // ---- フェーズ 3: 接線スライド空間平滑化＋最終めり込みゼロ収束 ----
        float minSig = MathF.Min(0.009f, smoothSigma * 0.65f);
        for (int it = 0; it < 2; it++)
        {
            Array.Clear(_stepDepth, 0, nw);
            Array.Clear(_hitNrm, 0, nw);
            ProjectColliders(nearColliders, active, 1.0f, legScale, armScale, handScale, legMargin, armMargin, handMargin, 0.020f, recordNormal: true);
            ApplyManualSpheres(1.0f, recordNormal: true);
            ApplyCleavage(0.0007f);

            Array.Copy(_pos, _prevPos, nw);
            float sig = MathF.Max(smoothSigma * (0.90f - 0.15f * it), minSig);
            SmoothBreastDisp(sig);

            // 接触頂点は表面に沿って横に滑るだけ（内側へ戻る成分をカット）
            for (int k = 0; k < active.Length; k++)
            {
                int i = active[k];
                if (_stepDepth[i] > 1e-5f && _hitNrm[i].LengthSquared() > 1e-8f)
                {
                    Vector3 n = Vector3.Normalize(_hitNrm[i]);
                    Vector3 delta = _pos[i] - _prevPos[i];
                    float vn = Vector3.Dot(delta, n);
                    if (vn < 0f)
                        _pos[i] = _prevPos[i] + (delta - n * vn);
                }
            }
        }

        // 仕上げの軽い表面クランプ＋境界の微小段差・乳輪の波打ちを完全に滑らかにする最終ポリッシュ
        var finalHits = new List<string>();
        Array.Clear(_stepDepth, 0, nw);
        ProjectColliders(nearColliders, active, 1.0f, legScale, armScale, handScale, legMargin * 0.85f, armMargin * 0.85f, handMargin * 0.85f, 0.012f, recordNormal: false, finalHits);
        ApplyManualSpheres(1.0f, recordNormal: false);
        ApplyCleavage(0.0005f);
        ApplyBroadElasticCoupling(0.046f, freeBlend: 0.16f, cleavageBlend: 0.30f);
        SmoothBreastDisp(MathF.Max(smoothSigma * 0.45f, 0.009f));
        var showHits = hitParts.Count > 0 ? hitParts : finalHits;
        LastHitSummary = showHits.Count > 0 ? string.Join(", ", showHits) : (anyManual ? "手動玉のみ" : "谷間/なし");

        // 最大へこみ深さのソフトクランプ ＋ 全体の強さブレンド（えぐれすぎ防止＆スライダーで自由に弱められる！）
        for (int k = 0; k < active.Length; k++)
        {
            int wi = active[k];
            Vector3 d = _pos[wi] - _pos0[wi];
            float dl = d.Length();
            if (dl > 1e-6f)
            {
                // maxDepthM に近づくにつれ滑らかに頭打ちする tanh ソフトリミッタ（角が立たず自然な丸みを維持）
                float clamped = maxDepthM * MathF.Tanh(dl / maxDepthM);
                _pos[wi] = _pos0[wi] + d * ((clamped / dl) * strength);
            }
        }

        // 元の頂点配列へ展開＋統計（各頂点の元座標 curSkinnedPos[i] に純粋な変位量だけを加算し、
        // 変位ゼロの頂点が溶接平均で勝手に引き寄せられる現象を完全に防ぐ）
        float maxDisp = 0f;
        Vector3 maxDispVec = Vector3.Zero;
        for (int i = 0; i < vc; i++)
        {
            int wi = mesh.OrigToWeld[i];
            Vector3 dv = _pos[wi] - _pos0[wi];
            outDefPos[i] = curSkinnedPos[i] + dv;
            if (_wAny[wi] > 0.01f)
            {
                float dm = dv.Length();
                if (dm > maxDisp)
                {
                    maxDisp = dm;
                    maxDispVec = dv;
                }
            }
        }

        if (p.RecalcNormals)
            ComputeWeldedNormals(mesh, _pos, outDefNrm);

        LastContactVerts = contactCount;
        LastMaxDispMm = maxDisp * 1000f;
        var diagParts = new List<string>(4);
        foreach (var c in nearColliders)
        {
            if (c.IsFine || c.IsLeg || c.SegRadius.Length == 0) continue;
            float srMin = float.MaxValue, srMax = 0f;
            for (int r = 0; r < c.SegRadius.Length; r++)
            {
                if (c.SegRadius[r] < srMin) srMin = c.SegRadius[r];
                if (c.SegRadius[r] > srMax) srMax = c.SegRadius[r];
            }
            diagParts.Add($"{c.Name}:R={srMin * armScale * 100f:F1}-{srMax * armScale * 100f:F1}cm");
        }
        float dL = Vector3.Dot(maxDispVec, muneLeft) * 1000f;
        float dU = Vector3.Dot(maxDispVec, muneUp) * 1000f;
        float dF = Vector3.Dot(maxDispVec, muneForward) * 1000f;
        LastArmDiag = $"maxD=(L:{dL:+0.0;-0.0}, U:{dU:+0.0;-0.0}, F:{dF:+0.0;-0.0})mm | {string.Join(" ", diagParts)}";
    }

    private void ApplySideBulge(int[] active, bool isLeftSide, float bulgeRatio)
    {
        float pushedV = 0f;
        Vector3 meanPush = Vector3.Zero;
        int hitCnt = 0;
        var hitPts = new List<Vector3>(256);

        for (int k = 0; k < active.Length; k++)
        {
            int i = active[k];
            if (isLeftSide ? !_isLeft[i] : !_isRight[i]) continue;
            if (_inward[i] > 0f) pushedV += _inward[i] * _vAreas[i];
            if (_isContact[i])
            {
                meanPush += _pos[i] - _pos0[i];
                hitPts.Add(_pos[i]);
                hitCnt++;
            }
        }
        if (pushedV < 1e-7f || hitCnt == 0) return;

        meanPush /= hitCnt;
        Vector3 meanPushDir = meanPush.LengthSquared() > 1e-8f ? Vector3.Normalize(meanPush) : Vector3.Zero;

        // 接触点を 10mm 格子で代表点に間引いて境界距離探索を 10 倍高速化
        var seenHit = new HashSet<long>(256);
        var hitCompact = new List<Vector3>(256);
        for (int i = 0; i < hitPts.Count; i++)
        {
            Vector3 q = hitPts[i];
            long key = ((long)((int)MathF.Floor(q.X * 100f) + 0x100000) << 42)
                     | ((long)((int)MathF.Floor(q.Y * 100f) + 0x100000) << 21)
                     | (uint)((int)MathF.Floor(q.Z * 100f) + 0x100000);
            if (seenHit.Add(key)) hitCompact.Add(q);
        }
        var hitArr = hitCompact.ToArray();
        _hash3D.Build(hitArr, hitArr.Length, cellSize: 0.055f);

        float denom = 0f;
        int sideTotal = 0;
        var freeIdx = new List<int>(active.Length / 2);
        var freeW = new List<float>(active.Length / 2);
        Span<int> nnIdx = stackalloc int[1];
        Span<float> nnD2 = stackalloc float[1];

        for (int k = 0; k < active.Length; k++)
        {
            int i = active[k];
            if (isLeftSide ? !_isLeft[i] : !_isRight[i]) continue;
            sideTotal++;
            if (_isContact[i]) continue;
            float sw = isLeftSide ? _wl[i] : _wr[i];
            if (sw <= 0.12f) continue;

            // 胸骨・谷間の中央ラインは骨格に固定されており大きく前方へ飛び出せないため、中央付近のバルジを抑える
            float clvDist = MathF.Abs(Vector3.Dot(_pos0[i] - _curMidOrigin, _curMuneLeft));
            float clvDamp = Smoothstep(0.018f, 0.058f, clvDist);
            if (clvDamp <= 0.01f) continue;

            int f = _hash3D.QueryKNearest(_pos[i], 0.12f, 1, nnIdx, nnD2);
            float dHit = f > 0 ? MathF.Sqrt(nnD2[0]) : 0.12f;
            float edgeRise = Smoothstep(0f, 0.022f, dHit);
            float falloff = edgeRise * (0.45f + 0.55f * MathF.Exp(-((dHit / 0.090f) * (dHit / 0.090f))));
            float bw = falloff * sw * clvDamp;
            denom += bw * _vAreas[i];
            freeIdx.Add(i);
            freeW.Add(bw);
        }

        if (denom < 1e-8f) return;
        // 胸の広い面積が押されたとき（両前腕が胸全体を押す等）に非接触部分だけ風船のように飛び出るのを抑える
        float contactFrac = sideTotal > 0 ? (float)hitCnt / sideTotal : 0f;
        float areaAtten = 1f - 0.55f * Smoothstep(0.10f, 0.42f, contactFrac);
        float amp = MathF.Min((pushedV * bulgeRatio * areaAtten) / denom, 0.013f);

        for (int k = 0; k < freeIdx.Count; k++)
        {
            int i = freeIdx[k];
            Vector3 bDir = _radialOut[i] * 0.78f + meanPushDir * 0.22f;
            if (bDir.LengthSquared() > 1e-8f) bDir = Vector3.Normalize(bDir);
            _bulgeDisp[i] = bDir * (amp * freeW[k]);
        }
    }

    private void ProjectColliders(
        List<ColliderPart> colliders,
        int[] active,
        float inflFrac,
        float legRadScale,
        float armRadScale,
        float handRadScale,
        float legMargin,
        float armMargin,
        float handMargin,
        float maxStep,
        bool recordNormal,
        List<string>? hitSummary = null)
    {
        int nAct = active.Length;
        int chunk = Math.Max(256, nAct / Math.Max(1, Environment.ProcessorCount));

        foreach (var c in colliders)
        {
            int np = c.PtsFull.Length;
            if (np == 0) continue;
            int partHits = 0;
            float tubeScale = inflFrac * (c.IsLeg ? legRadScale : armRadScale);
            float margin = c.IsFine ? handMargin : (c.IsLeg ? legMargin : armMargin);

            if (c.IsFine)
            {
                // 手・5本指：胸の付け根アンカー基準の「360° 球面シルエット掃引押し込み」！
                // 1 本の固定平面ではなく、左胸/右胸それぞれの中心から放射状に手の全表面を球面投影することで、
                // 正面押し・下から支え・横から挟み・後ろからの鷲掴み（揉み）まで全方向 100% 正確にへこませる。
                float sweepOff = (1f - inflFrac) * c.SweepDist;
                Vector3 aMin = c.AabbMin - new Vector3(c.SweepDist + 0.045f);
                Vector3 aMax = c.AabbMax + new Vector3(c.SweepDist + 0.045f);

                if (_handDirPts.Length < np)
                {
                    _handDirPts = new Vector3[np];
                    _handRadVals = new float[np];
                }

                // 単位球面上の反応範囲（handRadScale で指の太さ・反応の広さを細かく調整可能）
                float angMax = Math.Clamp(0.135f * handRadScale, 0.075f, 0.21f);
                float angFadeStart = angMax * 0.26f;

                // 左胸側 (side=0) と 右胸側 (side=1) のそれぞれについて、手が近い方の胸だけ処理
                for (int side = 0; side < 2; side++)
                {
                    bool checkLeft = side == 0;
                    Vector3 root = checkLeft ? _curLRoot : _curRRoot;

                    // 手の全サンプル点を root 基準の単位球面方向 dir と距離 r に変換
                    int validPts = 0;
                    for (int i = 0; i < np; i++)
                    {
                        Vector3 rel = c.PtsFull[i] - root;
                        float rl = rel.Length();
                        if (rl < 0.020f || rl > 0.35f) continue;
                        _handDirPts[validPts] = rel / rl;
                        _handRadVals[validPts] = rl;
                        validPts++;
                    }
                    if (validPts < 8) continue;

                    _hash3D.Build(_handDirPts, validPts, cellSize: angMax);

                    Parallel.ForEach(Partitioner.Create(0, nAct, chunk), range =>
                    {
                        Span<int> nnIdx = stackalloc int[4];
                        Span<float> nnD2 = stackalloc float[4];
                        int localHits = 0;

                        for (int k = range.Item1; k < range.Item2; k++)
                        {
                            int vi = active[k];
                            if (checkLeft ? !_isLeft[vi] : !_isRight[vi]) continue;

                            Vector3 p = _pos[vi];
                            if (p.X < aMin.X || p.X > aMax.X || p.Y < aMin.Y || p.Y > aMax.Y || p.Z < aMin.Z || p.Z > aMax.Z)
                                continue;

                            Vector3 relP = p - root;
                            float rP = relP.Length();
                            if (rP < 0.025f) continue;
                            Vector3 dirP = relP / rP;

                            int found = _hash3D.QueryKNearest(dirP, angMax, 4, nnIdx, nnD2);
                            if (found == 0) continue;

                            float dAng0 = float.MaxValue;
                            float wSum = 0f;
                            float rAvg = 0f;
                            float rMin = float.MaxValue;
                            for (int m = 0; m < found; m++)
                            {
                                float d = MathF.Sqrt(nnD2[m]);
                                if (d < dAng0) dAng0 = d;
                                float w = 1f / (d + 0.005f);
                                float rc = _handRadVals[nnIdx[m]];
                                if (rc < rMin) rMin = rc;
                                rAvg += rc * w;
                                wSum += w;
                            }
                            // 胸の中心(root)に一番近い手の面 (rMin) を主体に採用し、手のひら/指/甲どれが食い込んでも確実に手を出してへこませる
                            float rHand = rMin * 0.80f + (rAvg / wSum) * 0.20f + sweepOff;
                            float penRaw = rP - (rHand - margin);
                            if (penRaw <= 0f || penRaw >= 0.13f) continue;

                            float edgeW = 1f - Smoothstep(angFadeStart, angMax, dAng0);
                            if (edgeW <= 0.01f) continue;

                            // 胸の中心 (root) へ向かう純粋な内向き方向 (-dirP) へ押し込む！
                            Vector3 nIn = -dirP;
                            float pm = MathF.Min(penRaw * edgeW, maxStep) * _mobW[vi];
                            _pos[vi] += nIn * pm;
                            _stepDepth[vi] += pm;
                            if (recordNormal) _hitNrm[vi] += nIn * pm;
                            localHits++;
                        }
                        if (localHits > 0) System.Threading.Interlocked.Add(ref partHits, localHits);
                    });
                }
            }
            else
            {
                // 太もも・すね・腕：
                // ① 実測半径カプセル・レイ押し戻し（細い前腕・上腕が巨乳の皮の下へ深く埋まった場合のトンネリングを100%解消）
                // ② 骨芯からの段階膨張 3D 表面衝突（浅い接触・曲面の細かい当たりを精密再現）
                bool hasCapsule = c.SegRadius.Length > 0;
                Vector3 axA = c.AxisA;
                Vector3 axAB = c.AxisB - c.AxisA;
                float axLenSq = axAB.LengthSquared();
                float maxRad = 0f;
                for (int r = 0; r < c.SegRadius.Length; r++)
                    if (c.SegRadius[r] > maxRad) maxRad = c.SegRadius[r];
                float maxRadScaled = maxRad * tubeScale + MathF.Max(margin, 0f);

                if (_scaledPts.Length < np) _scaledPts = new Vector3[np];
                Vector3 sMin = new(float.MaxValue), sMax = new(float.MinValue);
                for (int i = 0; i < np; i++)
                {
                    Vector3 q = c.Core[i] + c.Radial[i] * tubeScale;
                    _scaledPts[i] = q;
                    sMin = Vector3.Min(sMin, q);
                    sMax = Vector3.Max(sMax, q);
                }
                float queryRad = c.IsLeg ? 0.080f : 0.055f;
                if (hasCapsule)
                {
                    sMin = Vector3.Min(sMin, Vector3.Min(c.AxisA, c.AxisB) - new Vector3(maxRadScaled + c.MaxRayDepth + queryRad));
                    sMax = Vector3.Max(sMax, Vector3.Max(c.AxisA, c.AxisB) + new Vector3(maxRadScaled + c.MaxRayDepth + queryRad));
                }
                else
                {
                    sMin -= new Vector3(queryRad);
                    sMax += new Vector3(queryRad);
                }

                _hash3D.Build(_scaledPts, np, cellSize: queryRad);

                Parallel.ForEach(Partitioner.Create(0, nAct, chunk), range =>
                {
                    Span<int> nnIdx = stackalloc int[4];
                    Span<float> nnD2 = stackalloc float[4];
                    int localHits = 0;

                    for (int k = range.Item1; k < range.Item2; k++)
                    {
                        int vi = active[k];
                        Vector3 p = _pos[vi];
                        if (p.X < sMin.X || p.X > sMax.X || p.Y < sMin.Y || p.Y > sMax.Y || p.Z < sMin.Z || p.Z > sMax.Z)
                            continue;

                        // ① 実測半径カプセル・付け根基準押し戻し（裏返りゼロ＆深い埋没の救出）
                        if (hasCapsule && axLenSq > 1e-8f)
                        {
                            Vector3 root = _isLeft[vi] ? _curLRoot : _curRRoot;
                            float u = Math.Clamp(Vector3.Dot(p - axA, axAB) / axLenSq, 0f, 1f);
                            Vector3 cPt = axA + axAB * u;

                            // 背骨より完全に背中側へ回した腕だけスキップ（体側の上腕・肘や太ももはしっかり当てる）
                            if (c.IsLeg || Vector3.Dot(cPt - _curChestBack, _curMuneFwd) > -0.025f)
                            {
                                // 押し込み基準点 (anchor):
                                // ・太もも/脚 (IsLeg): 実績のある胸付け根 root をそのまま使用
                                // ・腕 (!IsLeg): 腕が胸の前〜上にあるときに低い root を基準にすると、
                                //   押し込みが「下＆外側」へ大きく傾いて胸が横に弾け・谷間が尖って飛び出るため、
                                //   腕と同じ高さ・内側クランプした肋骨面 (ribPt) を基準にして素直に「奥（または横から内側）」へへこませる！
                                Vector3 anchor = root;
                                if (!c.IsLeg)
                                {
                                    Vector3 outSide = _isLeft[vi] ? _curMuneLeft : -_curMuneLeft;
                                    float rootOut = Vector3.Dot(root - _curMidOrigin, outSide);
                                    float cPtOut = Vector3.Dot(cPt - _curMidOrigin, outSide);
                                    // 腕が胸より内側（谷間・顎の前など）にあるときは水平押しを外向きに傾けず奥方向へ素直に押す
                                    float ancOut = MathF.Min(rootOut, cPtOut);

                                    float rootUp = Vector3.Dot(root - _curMidOrigin, _curMuneUp);
                                    float cPtUp = Vector3.Dot(cPt - _curMidOrigin, _curMuneUp);
                                    // 腕が胸より上にあるときは高さをほぼ腕に揃えて下向きえぐれを防ぎ、
                                    // 腕が下から支えるときは胸側基準を残して自然に持ち上げる
                                    float upBlend = cPtUp > rootUp ? 0.88f : 0.35f;
                                    float ancUp = rootUp + (cPtUp - rootUp) * upBlend;

                                    float cPtFwd = Vector3.Dot(cPt - _curMidOrigin, _curMuneFwd);
                                    float ancFwd = MathF.Min(cPtFwd - 0.035f, Vector3.Dot(_curChestBack - _curMidOrigin, _curMuneFwd) + 0.025f);
                                    anchor = _curMidOrigin + outSide * ancOut + _curMuneUp * ancUp + _curMuneFwd * ancFwd;
                                }

                                Vector3 toArm = cPt - anchor;
                                float toArmLen = toArm.Length();
                                if (toArmLen > 1e-5f)
                                {
                                    Vector3 armOut = toArm / toArmLen;
                                    Vector3 rel = p - cPt;
                                    float segR = MathF.Max(SampleSegRadius(c.SegRadius, u) * tubeScale + margin, 0.002f);

                                    if (c.IsLeg)
                                    {
                                        // 太もも・すね：実績のある軸方向押し戻し（M字開脚等で検証済み）
                                        float hOut = Vector3.Dot(rel, armOut);
                                        Vector3 perp = rel - armOut * hOut;
                                        float dPerpSq = perp.LengthSquared();
                                        if (dPerpSq < segR * segR && hOut < c.MaxRayDepth)
                                        {
                                            float dPerp = MathF.Sqrt(dPerpSq);
                                            float halfThick = MathF.Sqrt(MathF.Max(0f, segR * segR - dPerpSq));
                                            float pen = hOut + halfThick;
                                            if (pen > 0f && pen < c.MaxRayDepth + segR)
                                            {
                                                Vector3 sideAway = dPerp > 1e-5f ? (perp / dPerp) : Vector3.Zero;
                                                float sideRatio = dPerp / MathF.Max(segR, 1e-4f);
                                                Vector3 nIn = (-armOut) * 0.90f + sideAway * (0.16f * sideRatio);
                                                if (nIn.LengthSquared() > 1e-8f) nIn = Vector3.Normalize(nIn);

                                                float pm = MathF.Min(pen, maxStep) * _mobW[vi];
                                                _pos[vi] += nIn * pm;
                                                p = _pos[vi];
                                                _stepDepth[vi] += pm;
                                                if (recordNormal) _hitNrm[vi] += nIn * pm;
                                                localHits++;
                                            }
                                        }
                                    }
                                    else
                                    {
                                        // 腕（上腕・前腕）：本当に腕の立体 (dist < segR) へ食い込んでいる頂点だけを
                                        // 全周囲 360° で一切ジャンプ・段差が出ない完全連続な方向と深さで滑らかに押し出す！
                                        // （境界での方向反転による乳輪のギザギザ・波打ちを根絶）
                                        float distSq = rel.LengthSquared();
                                        if (distSq < segR * segR)
                                        {
                                            float dist = MathF.Sqrt(distSq);
                                            float hOut = Vector3.Dot(rel, armOut);
                                            Vector3 perp = rel - armOut * hOut;
                                            float dPerpSq = perp.LengthSquared();
                                            float dPerp = MathF.Sqrt(dPerpSq);
                                            float halfThick = MathF.Sqrt(MathF.Max(0f, segR * segR - dPerpSq));

                                            // 表側方向 (+armOut) への押し出し成分を持たない連続法線を作り、
                                            // 腕の奥側 (hOut <= 0) から表側食い込み (hOut > 0) まで滑らかにブレンド
                                            float backT = Smoothstep(-0.35f * segR, 0.35f * segR, hOut);
                                            Vector3 radialDir = dist > 1e-5f ? (rel / dist) : -armOut;
                                            float radOut = Vector3.Dot(radialDir, armOut);
                                            if (radOut > 0f) radialDir -= armOut * radOut;
                                            radialDir = radialDir.LengthSquared() > 1e-6f ? Vector3.Normalize(radialDir) : -armOut;

                                            Vector3 sideAway = dPerp > 1e-5f ? (perp / dPerp) : Vector3.Zero;
                                            Vector3 backDir = (-armOut) * 0.90f + sideAway * (0.18f * (dPerp / MathF.Max(segR, 1e-4f)));
                                            if (backDir.LengthSquared() > 1e-8f) backDir = Vector3.Normalize(backDir);

                                            Vector3 nIn = Vector3.Lerp(radialDir, backDir, backT);
                                            if (nIn.LengthSquared() > 1e-8f) nIn = Vector3.Normalize(nIn);

                                            // 円柱外周 (dist -> segR) で必ず 0mm へ滑らかに落ちるよう rimFade を掛けて崖ゼロ化
                                            float penRadial = segR - dist;
                                            float rimFade = Smoothstep(0f, 0.30f * segR, penRadial);
                                            float penBack = MathF.Min(hOut + halfThick, segR * 1.35f) * rimFade;
                                            float pen = penRadial * (1f - backT) + penBack * backT;

                                            if (pen > 0f)
                                            {
                                                float pm = MathF.Min(pen, maxStep) * _mobW[vi];
                                                _pos[vi] += nIn * pm;
                                                p = _pos[vi];
                                                _stepDepth[vi] += pm;
                                                if (recordNormal) _hitNrm[vi] += nIn * pm;
                                                localHits++;
                                            }
                                        }
                                    }
                                }
                            }
                        }

                        // ② 3D 実メッシュ表面による精密衝突（カプセルで弾かずに必ず通すことで、楕円・むちむち内ももの実形状に完全密着！）
                        int found = _hash3D.QueryKNearest(p, queryRad, 4, nnIdx, nnD2);
                        if (found == 0) continue;

                        float wSum = 0f;
                        Vector3 q = Vector3.Zero, n = Vector3.Zero, core = Vector3.Zero;
                        for (int m = 0; m < found; m++)
                        {
                            float d = MathF.Sqrt(nnD2[m]);
                            float w = 1f / (d + 5e-4f);
                            int ci = nnIdx[m];
                            q += _scaledPts[ci] * w;
                            n += c.Nrms[ci] * w;
                            core += c.Core[ci] * w;
                            wSum += w;
                        }
                        float invW = 1f / wSum;
                        q *= invW;
                        core *= invW;
                        if (n.LengthSquared() < 1e-8f) continue;
                        n = Vector3.Normalize(n);

                        // 対向面チェック（腕・脚の外側面への誤吸着を防止）
                        if (Vector3.Dot(n, _radialOut[vi]) >= 0.15f) continue;

                        float sd = Vector3.Dot(p - q, n);
                        float pen3 = margin - sd;
                        if (pen3 <= 0f) continue;

                        // 実際に腕・脚の断面半径より内側へ入っている頂点だけ押し出す
                        // （外側の頂点が近傍の接平面の裏側にあるせいで前方・谷間側へ飛び出すバグを根絶！）
                        float rp = Vector3.Distance(p, core);
                        float rq = Vector3.Distance(q, core);
                        float radialPen = (rq + margin) - rp;
                        if (radialPen <= 0f) continue;
                        pen3 = MathF.Min(pen3, radialPen);

                        float pm3 = MathF.Min(pen3, maxStep) * _mobW[vi];
                        _pos[vi] += n * pm3;
                        _stepDepth[vi] += pm3;
                        if (recordNormal) _hitNrm[vi] += n * pm3;
                        localHits++;
                    }
                    if (localHits > 0) System.Threading.Interlocked.Add(ref partHits, localHits);
                });
            }

            if (hitSummary != null && partHits > 0)
                hitSummary.Add($"{c.Name}({partHits})");
        }
    }

    private void ComputeWeldedNormals(MdlData.MeshInfo mesh, Vector3[] weldedPos, Vector3[] outNrm)
    {
        int nw = mesh.WeldedCount;
        Array.Clear(_wNrm, 0, nw);
        int[] wt = mesh.WeldedTris;
        for (int i = 0; i + 2 < wt.Length; i += 3)
        {
            int a = wt[i], b = wt[i + 1], c = wt[i + 2];
            if (a == b || b == c || c == a) continue;
            Vector3 fn = Vector3.Cross(weldedPos[b] - weldedPos[a], weldedPos[c] - weldedPos[a]);
            _wNrm[a] += fn;
            _wNrm[b] += fn;
            _wNrm[c] += fn;
        }
        for (int i = 0; i < nw; i++)
        {
            float l2 = _wNrm[i].LengthSquared();
            _wNrm[i] = l2 > 1e-12f ? _wNrm[i] / MathF.Sqrt(l2) : Vector3.UnitZ;
        }
        for (int i = 0; i < mesh.VCount; i++)
            outNrm[i] = _wNrm[mesh.OrigToWeld[i]];
    }

    private static void ComputeVertexAreas(int[] tris, Vector3[] pos, float[] areas, int nw)
    {
        Array.Clear(areas, 0, nw);
        for (int i = 0; i + 2 < tris.Length; i += 3)
        {
            int a = tris[i], b = tris[i + 1], c = tris[i + 2];
            float area3 = Vector3.Cross(pos[b] - pos[a], pos[c] - pos[a]).Length() * (0.5f / 3f);
            areas[a] += area3;
            areas[b] += area3;
            areas[c] += area3;
        }
    }

    private static float SampleSegRadius(float[] segRadius, float u)
    {
        int n = segRadius.Length;
        if (n == 0) return 0f;
        if (n == 1) return segRadius[0];
        float f = Math.Clamp(u, 0f, 1f) * (n - 1);
        int i0 = Math.Clamp((int)MathF.Floor(f), 0, n - 2);
        float t = f - i0;
        return segRadius[i0] * (1f - t) + segRadius[i0 + 1] * t;
    }

    private static bool InBox(Vector3 p, Vector3 mn, Vector3 mx) =>
        p.X >= mn.X && p.X <= mx.X && p.Y >= mn.Y && p.Y <= mx.Y && p.Z >= mn.Z && p.Z <= mx.Z;

    private static float Smoothstep(float e0, float e1, float x)
    {
        float t = Math.Clamp((x - e0) / MathF.Max(e1 - e0, 1e-6f), 0f, 1f);
        return t * t * (3f - 2f * t);
    }

    private void EnsureArrays(int nw)
    {
        if (_pos0.Length >= nw) return;
        _pos0 = new Vector3[nw];
        _pos = new Vector3[nw];
        _prevPos = new Vector3[nw];
        _disp = new Vector3[nw];
        _dispSmooth = new Vector3[nw];
        _dispSmoothL = new Vector3[nw];
        _dispSmoothR = new Vector3[nw];
        _radialOut = new Vector3[nw];
        _bulgeDisp = new Vector3[nw];
        _hitNrm = new Vector3[nw];
        _wNrm = new Vector3[nw];
        _stepDepth = new float[nw];
        _inward = new float[nw];
        _isContact = new bool[nw];
        _vAreas = new float[nw];
        _wl = new float[nw];
        _wr = new float[nw];
        _wAny = new float[nw];
        _mobW = new float[nw];
        _isLeft = new bool[nw];
        _isRight = new bool[nw];
    }
}
