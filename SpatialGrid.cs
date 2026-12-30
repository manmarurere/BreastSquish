using System.Numerics;
using System.Runtime.CompilerServices;

namespace BreastSquish;

/// <summary>
/// 3D 近傍探索用の超高速オープンハッシュ空間グリッド（Dictionary 不使用・スタンプ方式でゼロGC）。
/// </summary>
public sealed class SpatialHash3D
{
    private const int BucketCount = 4096;
    private const int BucketMask = BucketCount - 1;

    private float _invCell;
    private readonly int[] _head = new int[BucketCount];
    private readonly int[] _stamp = new int[BucketCount];
    private int _curStamp = 1;
    private int[] _next = [];
    private long[] _cellKey = [];
    private Vector3[] _pts = [];
    private int _count;

    public SpatialHash3D(float cellSize)
    {
        _invCell = 1f / MathF.Max(cellSize, 1e-4f);
    }

    public void Build(Vector3[] pts, int count, float cellSize = -1f)
    {
        if (cellSize > 0f) _invCell = 1f / MathF.Max(cellSize, 1e-4f);
        _pts = pts;
        _count = count;
        if (_next.Length < count)
        {
            _next = new int[count];
            _cellKey = new long[count];
        }

        _curStamp++;
        if (_curStamp == int.MaxValue)
        {
            Array.Clear(_stamp);
            _curStamp = 1;
        }
        int st = _curStamp;
        float inv = _invCell;

        for (int i = 0; i < count; i++)
        {
            int cx = (int)MathF.Floor(pts[i].X * inv);
            int cy = (int)MathF.Floor(pts[i].Y * inv);
            int cz = (int)MathF.Floor(pts[i].Z * inv);
            long key = Pack(cx, cy, cz);
            int b = Hash3(cx, cy, cz) & BucketMask;

            _cellKey[i] = key;
            if (_stamp[b] == st)
            {
                _next[i] = _head[b];
            }
            else
            {
                _stamp[b] = st;
                _next[i] = -1;
            }
            _head[b] = i;
        }
    }

    /// <summary>
    /// 点 p から半径 maxDist 以内の最近接 k 点 (最大4点) を返す。
    /// cellSize >= maxDist に設定すれば rad=1 (27セル) で 100% 厳密に探索できる。
    /// </summary>
    public int QueryKNearest(
        Vector3 p,
        float maxDist,
        int k,
        Span<int> outIdx,
        Span<float> outDistSq)
    {
        if (_count == 0) return 0;
        float maxD2 = maxDist * maxDist;
        float inv = _invCell;
        int rad = Math.Clamp((int)MathF.Ceiling(maxDist * inv), 1, 2);
        int cx0 = (int)MathF.Floor(p.X * inv);
        int cy0 = (int)MathF.Floor(p.Y * inv);
        int cz0 = (int)MathF.Floor(p.Z * inv);

        int st = _curStamp;
        int found = 0;
        float worstD2 = maxD2;
        int worstSlot = 0;

        for (int dx = -rad; dx <= rad; dx++)
        {
            int cx = cx0 + dx;
            for (int dy = -rad; dy <= rad; dy++)
            {
                int cy = cy0 + dy;
                for (int dz = -rad; dz <= rad; dz++)
                {
                    int cz = cz0 + dz;
                    int b = Hash3(cx, cy, cz) & BucketMask;
                    if (_stamp[b] != st) continue;

                    long wantKey = Pack(cx, cy, cz);
                    int idx = _head[b];
                    while (idx >= 0)
                    {
                        if (_cellKey[idx] == wantKey)
                        {
                            ref readonly Vector3 q = ref _pts[idx];
                            float vx = p.X - q.X;
                            float vy = p.Y - q.Y;
                            float vz = p.Z - q.Z;
                            float d2 = vx * vx + vy * vy + vz * vz;
                            if (d2 < worstD2)
                            {
                                if (found < k)
                                {
                                    outIdx[found] = idx;
                                    outDistSq[found] = d2;
                                    found++;
                                    if (found == k)
                                    {
                                        worstD2 = outDistSq[0];
                                        worstSlot = 0;
                                        for (int m = 1; m < k; m++)
                                        {
                                            if (outDistSq[m] > worstD2)
                                            {
                                                worstD2 = outDistSq[m];
                                                worstSlot = m;
                                            }
                                        }
                                    }
                                }
                                else
                                {
                                    outIdx[worstSlot] = idx;
                                    outDistSq[worstSlot] = d2;
                                    worstD2 = outDistSq[0];
                                    worstSlot = 0;
                                    for (int m = 1; m < k; m++)
                                    {
                                        if (outDistSq[m] > worstD2)
                                        {
                                            worstD2 = outDistSq[m];
                                            worstSlot = m;
                                        }
                                    }
                                }
                            }
                        }
                        idx = _next[idx];
                    }
                }
            }
        }
        return found;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Hash3(int x, int y, int z) => (x * 73856093) ^ (y * 19349663) ^ (z * 83492791);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long Pack(int x, int y, int z) =>
        ((long)(x + 0x100000) << 42) | ((long)(y + 0x100000) << 21) | (uint)(z + 0x100000);
}

/// <summary>
/// 手・5本指の 2D シルエット掃引押し込み用の超高速 2D オープンハッシュ。
/// </summary>
public sealed class SpatialHash2D
{
    private const int BucketCount = 2048;
    private const int BucketMask = BucketCount - 1;

    private readonly float _invCell;
    private readonly int[] _head = new int[BucketCount];
    private readonly int[] _stamp = new int[BucketCount];
    private int _curStamp = 1;
    private int[] _next = [];
    private long[] _cellKey = [];
    private Vector2[] _pts = [];
    private int _count;

    public SpatialHash2D(float cellSize)
    {
        _invCell = 1f / MathF.Max(cellSize, 1e-4f);
    }

    public void Build(Vector2[] pts, int count)
    {
        _pts = pts;
        _count = count;
        if (_next.Length < count)
        {
            _next = new int[count];
            _cellKey = new long[count];
        }

        _curStamp++;
        if (_curStamp == int.MaxValue)
        {
            Array.Clear(_stamp);
            _curStamp = 1;
        }
        int st = _curStamp;
        float inv = _invCell;

        for (int i = 0; i < count; i++)
        {
            int cx = (int)MathF.Floor(pts[i].X * inv);
            int cy = (int)MathF.Floor(pts[i].Y * inv);
            long key = Pack(cx, cy);
            int b = Hash2(cx, cy) & BucketMask;

            _cellKey[i] = key;
            if (_stamp[b] == st)
                _next[i] = _head[b];
            else
            {
                _stamp[b] = st;
                _next[i] = -1;
            }
            _head[b] = i;
        }
    }

    public int QueryKNearest(Vector2 p, float maxDist, int k, Span<int> outIdx, Span<float> outDistSq)
    {
        if (_count == 0) return 0;
        float maxD2 = maxDist * maxDist;
        float inv = _invCell;
        int rad = Math.Clamp((int)MathF.Ceiling(maxDist * inv), 1, 2);
        int cx0 = (int)MathF.Floor(p.X * inv);
        int cy0 = (int)MathF.Floor(p.Y * inv);

        int st = _curStamp;
        int found = 0;
        float worstD2 = maxD2;
        int worstSlot = 0;

        for (int dx = -rad; dx <= rad; dx++)
        {
            int cx = cx0 + dx;
            for (int dy = -rad; dy <= rad; dy++)
            {
                int cy = cy0 + dy;
                int b = Hash2(cx, cy) & BucketMask;
                if (_stamp[b] != st) continue;

                long wantKey = Pack(cx, cy);
                int idx = _head[b];
                while (idx >= 0)
                {
                    if (_cellKey[idx] == wantKey)
                    {
                        Vector2 q = _pts[idx];
                        float vx = p.X - q.X;
                        float vy = p.Y - q.Y;
                        float d2 = vx * vx + vy * vy;
                        if (d2 < worstD2)
                        {
                            if (found < k)
                            {
                                outIdx[found] = idx;
                                outDistSq[found] = d2;
                                found++;
                                if (found == k)
                                {
                                    worstD2 = outDistSq[0];
                                    worstSlot = 0;
                                    for (int m = 1; m < k; m++)
                                        if (outDistSq[m] > worstD2) { worstD2 = outDistSq[m]; worstSlot = m; }
                                }
                            }
                            else
                            {
                                outIdx[worstSlot] = idx;
                                outDistSq[worstSlot] = d2;
                                worstD2 = outDistSq[0];
                                worstSlot = 0;
                                for (int m = 1; m < k; m++)
                                    if (outDistSq[m] > worstD2) { worstD2 = outDistSq[m]; worstSlot = m; }
                            }
                        }
                    }
                    idx = _next[idx];
                }
            }
        }
        return found;
    }

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static int Hash2(int x, int y) => (x * 73856093) ^ (y * 19349663);

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static long Pack(int x, int y) => ((long)(x + 0x40000000) << 32) | (uint)(y + 0x40000000);
}

/// <summary>
/// ポリゴン密度に依存しない 3D 空間グリッド正規化ガウス変位場平滑化（分離 1D 畳み込みで超高速実行）。
/// 胸本体と乳首のようにポリゴン密度が 100 倍異なっても乳首造形を壊さず割れ目ゼロを実現する。
/// </summary>
public sealed class SpatialGridSmoother
{
    private Vector4[] _gridA = []; // XYZ = 変位×重み, W = 重み
    private Vector4[] _gridB = [];
    private float[] _kernel = [];

    public void SmoothDisp(
        Vector3[] ptsRef,
        Vector3[] dispIn,
        Vector3[] dispOut,
        int[] domainIndices,
        float sigmaM)
    {
        int nDom = domainIndices.Length;
        if (nDom == 0) return;

        // 対象領域のバウンディングボックス
        Vector3 bmin = new(float.MaxValue);
        Vector3 bmax = new(float.MinValue);
        for (int k = 0; k < nDom; k++)
        {
            Vector3 p = ptsRef[domainIndices[k]];
            bmin = Vector3.Min(bmin, p);
            bmax = Vector3.Max(bmax, p);
        }

        // σ の 55% 程度のボクセル幅で十分な平滑化精度を保ちつつ 10 倍以上高速化
        float baseVox = MathF.Max(sigmaM * 0.55f, 0.0085f);
        float pad = sigmaM * 2.1f + baseVox * 1.5f;
        bmin -= new Vector3(pad);
        bmax += new Vector3(pad);

        Vector3 extent = bmax - bmin;
        float maxExt = MathF.Max(extent.X, MathF.Max(extent.Y, extent.Z));
        float vox = MathF.Max(baseVox, maxExt / 26f);
        float invVox = 1f / vox;

        int nx = Math.Clamp((int)MathF.Ceiling(extent.X * invVox) + 2, 4, 30);
        int ny = Math.Clamp((int)MathF.Ceiling(extent.Y * invVox) + 2, 4, 30);
        int nz = Math.Clamp((int)MathF.Ceiling(extent.Z * invVox) + 2, 4, 30);
        int total = nx * ny * nz;

        if (_gridA.Length < total)
        {
            _gridA = new Vector4[total];
            _gridB = new Vector4[total];
        }
        Array.Clear(_gridA, 0, total);

        int sy = nz;
        int sx = ny * nz;

        // 1) 三線形スプラット（変位×重み と 重み を格子へ蓄積）
        for (int k = 0; k < nDom; k++)
        {
            int vi = domainIndices[k];
            Vector3 p = (ptsRef[vi] - bmin) * invVox;
            int ix = Math.Clamp((int)MathF.Floor(p.X), 0, nx - 2);
            int iy = Math.Clamp((int)MathF.Floor(p.Y), 0, ny - 2);
            int iz = Math.Clamp((int)MathF.Floor(p.Z), 0, nz - 2);
            float fx = Math.Clamp(p.X - ix, 0f, 1f);
            float fy = Math.Clamp(p.Y - iy, 0f, 1f);
            float fz = Math.Clamp(p.Z - iz, 0f, 1f);

            Vector3 d = dispIn[vi];
            Vector4 dv = new(d.X, d.Y, d.Z, 1f);

            float wx0 = 1f - fx, wx1 = fx;
            float wy0 = 1f - fy, wy1 = fy;
            float wz0 = 1f - fz, wz1 = fz;

            int base0 = ix * sx + iy * sy + iz;
            _gridA[base0] += dv * (wx0 * wy0 * wz0);
            _gridA[base0 + 1] += dv * (wx0 * wy0 * wz1);
            _gridA[base0 + sy] += dv * (wx0 * wy1 * wz0);
            _gridA[base0 + sy + 1] += dv * (wx0 * wy1 * wz1);
            _gridA[base0 + sx] += dv * (wx1 * wy0 * wz0);
            _gridA[base0 + sx + 1] += dv * (wx1 * wy0 * wz1);
            _gridA[base0 + sx + sy] += dv * (wx1 * wy1 * wz0);
            _gridA[base0 + sx + sy + 1] += dv * (wx1 * wy1 * wz1);
        }

        // 2) 分離 1D ガウス畳み込み（X -> Y -> Z）
        float sigVox = MathF.Max(sigmaM * invVox, 0.35f);
        int kRad = Math.Clamp((int)MathF.Ceiling(sigVox * 2.2f), 1, 6);
        int kLen = kRad * 2 + 1;
        if (_kernel.Length < kLen) _kernel = new float[kLen];
        float kSum = 0f;
        float inv2Sig2 = 1f / (2f * sigVox * sigVox);
        for (int r = -kRad; r <= kRad; r++)
        {
            float kv = MathF.Exp(-(r * r) * inv2Sig2);
            _kernel[r + kRad] = kv;
            kSum += kv;
        }
        for (int i = 0; i < kLen; i++) _kernel[i] /= kSum;

        // X パス (_gridA -> _gridB)
        for (int x = 0; x < nx; x++)
        {
            int xOff = x * sx;
            int rMin = Math.Max(-kRad, -x);
            int rMax = Math.Min(kRad, nx - 1 - x);
            for (int y = 0; y < ny; y++)
            {
                int xyOff = xOff + y * sy;
                int yzBase = y * sy;
                for (int z = 0; z < nz; z++)
                {
                    Vector4 acc = Vector4.Zero;
                    for (int r = rMin; r <= rMax; r++)
                        acc += _gridA[(x + r) * sx + yzBase + z] * _kernel[r + kRad];
                    _gridB[xyOff + z] = acc;
                }
            }
        }

        // Y パス (_gridB -> _gridA)
        for (int x = 0; x < nx; x++)
        {
            int xOff = x * sx;
            for (int y = 0; y < ny; y++)
            {
                int xyOff = xOff + y * sy;
                int rMin = Math.Max(-kRad, -y);
                int rMax = Math.Min(kRad, ny - 1 - y);
                for (int z = 0; z < nz; z++)
                {
                    Vector4 acc = Vector4.Zero;
                    for (int r = rMin; r <= rMax; r++)
                        acc += _gridB[xOff + (y + r) * sy + z] * _kernel[r + kRad];
                    _gridA[xyOff + z] = acc;
                }
            }
        }

        // Z パス (_gridA -> _gridB) + 正規化 (XYZ / W)
        for (int x = 0; x < nx; x++)
        {
            int xOff = x * sx;
            for (int y = 0; y < ny; y++)
            {
                int xyOff = xOff + y * sy;
                for (int z = 0; z < nz; z++)
                {
                    int rMin = Math.Max(-kRad, -z);
                    int rMax = Math.Min(kRad, nz - 1 - z);
                    Vector4 acc = Vector4.Zero;
                    for (int r = rMin; r <= rMax; r++)
                        acc += _gridA[xyOff + z + r] * _kernel[r + kRad];
                    float invW = acc.W > 1e-6f ? (1f / acc.W) : 0f;
                    _gridB[xyOff + z] = new Vector4(acc.X * invW, acc.Y * invW, acc.Z * invW, acc.W);
                }
            }
        }

        // 3) 三線形補間で各頂点へ滑らかな変位を読み戻し
        for (int k = 0; k < nDom; k++)
        {
            int vi = domainIndices[k];
            Vector3 p = (ptsRef[vi] - bmin) * invVox;
            int ix = Math.Clamp((int)MathF.Floor(p.X), 0, nx - 2);
            int iy = Math.Clamp((int)MathF.Floor(p.Y), 0, ny - 2);
            int iz = Math.Clamp((int)MathF.Floor(p.Z), 0, nz - 2);
            float fx = Math.Clamp(p.X - ix, 0f, 1f);
            float fy = Math.Clamp(p.Y - iy, 0f, 1f);
            float fz = Math.Clamp(p.Z - iz, 0f, 1f);

            float wx0 = 1f - fx, wx1 = fx;
            float wy0 = 1f - fy, wy1 = fy;
            float wz0 = 1f - fz, wz1 = fz;

            int base0 = ix * sx + iy * sy + iz;
            Vector4 v =
                _gridB[base0] * (wx0 * wy0 * wz0)
                + _gridB[base0 + 1] * (wx0 * wy0 * wz1)
                + _gridB[base0 + sy] * (wx0 * wy1 * wz0)
                + _gridB[base0 + sy + 1] * (wx0 * wy1 * wz1)
                + _gridB[base0 + sx] * (wx1 * wy0 * wz0)
                + _gridB[base0 + sx + 1] * (wx1 * wy0 * wz1)
                + _gridB[base0 + sx + sy] * (wx1 * wy1 * wz0)
                + _gridB[base0 + sx + sy + 1] * (wx1 * wy1 * wz1);

            dispOut[vi] = new Vector3(v.X, v.Y, v.Z);
        }
    }
}
