using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Plugin.Services;

namespace BreastSquish;

/// <summary>
/// 手動の押し当て玉（およびデバッグ用コライダー位置）を、IGameGui.WorldToScreen を使って
/// ゲーム画面上に 3D ワイヤーフレーム球体としてリアルタイム可視化する。
/// </summary>
public sealed class SphereOverlay
{
    private readonly IGameGui _gameGui;

    public SphereOverlay(IGameGui gameGui)
    {
        _gameGui = gameGui;
    }

    /// <summary>
    /// 対象キャラのモデル空間で指定された球体 (centerModel, radius) をワールドへ変換し、
    /// 3 本の直交大円（XY / YZ / ZX）＋中心十字＋ラベルで描画する。
    /// </summary>
    public void DrawWireSphere(
        Matrix4x4 targetWorld,
        Vector3 centerModel,
        float radiusModel,
        uint colRing,
        uint colCenter,
        string label)
    {
        // モデル空間の軸ベクトル（スケール込み）をワールドへ変換
        Vector3 cW = Vector3.Transform(centerModel, targetWorld);
        Vector3 axX = Vector3.TransformNormal(Vector3.UnitX * radiusModel, targetWorld);
        Vector3 axY = Vector3.TransformNormal(Vector3.UnitY * radiusModel, targetWorld);
        Vector3 axZ = Vector3.TransformNormal(Vector3.UnitZ * radiusModel, targetWorld);

        var dl = ImGui.GetBackgroundDrawList();

        // 3 つの直交する大円（赤道・縦輪2本）と、斜め45度リング1本を描画して球体の立体感を分かりやすく
        DrawCircle3D(dl, cW, axX, axY, colRing, 1.8f);
        DrawCircle3D(dl, cW, axY, axZ, colRing, 1.8f);
        DrawCircle3D(dl, cW, axZ, axX, colRing, 1.8f);

        // 少し薄い補助緯線（±45度）でどこが表面か一目で分かるようにする
        uint colSub = (colRing & 0x00FFFFFFu) | 0x66000000u;
        float k = 0.70710678f;
        DrawCircle3D(dl, cW + axY * k, axX * k, axZ * k, colSub, 1.1f);
        DrawCircle3D(dl, cW - axY * k, axX * k, axZ * k, colSub, 1.1f);

        // 中心十字とラベル
        if (_gameGui.WorldToScreen(cW, out var sc))
        {
            const float s = 6f;
            dl.AddLine(new Vector2(sc.X - s, sc.Y), new Vector2(sc.X + s, sc.Y), colCenter, 2.0f);
            dl.AddLine(new Vector2(sc.X, sc.Y - s), new Vector2(sc.X, sc.Y + s), colCenter, 2.0f);
            dl.AddCircleFilled(sc, 3.0f, colCenter);
            if (!string.IsNullOrEmpty(label))
                dl.AddText(new Vector2(sc.X + 8f, sc.Y - 8f), colCenter, label);
        }
    }

    private void DrawCircle3D(ImDrawListPtr dl, Vector3 center, Vector3 u, Vector3 v, uint color, float thickness)
    {
        const int segs = 36;
        bool hasPrev = false;
        Vector2 prev = default;

        for (int i = 0; i <= segs; i++)
        {
            float ang = (i / (float)segs) * MathF.PI * 2f;
            Vector3 p = center + u * MathF.Cos(ang) + v * MathF.Sin(ang);
            bool vis = _gameGui.WorldToScreen(p, out var cur);
            if (vis && hasPrev)
            {
                // カメラ境界をまたいだ極端な飛び線を防止
                if (Vector2.DistanceSquared(prev, cur) < 400000f)
                    dl.AddLine(prev, cur, color, thickness);
            }
            hasPrev = vis;
            prev = cur;
        }
    }

    /// <summary>自動判定コライダー（手・腕・脚）の3D境界ボックスと実測カプセル径リングを描画する（確認用）。</summary>
    public void DrawColliderDebug(Matrix4x4 targetWorld, ColliderPart c, float legRadScale = 1f, float armRadScale = 1f)
    {
        var dl = ImGui.GetBackgroundDrawList();
        uint col = c.IsFine ? 0xCC44FF88u : 0x8844AAFFu;
        Vector3 mn = c.AabbMin, mx = c.AabbMax;
        Vector3[] corners =
        [
            new(mn.X, mn.Y, mn.Z), new(mx.X, mn.Y, mn.Z), new(mx.X, mx.Y, mn.Z), new(mn.X, mx.Y, mn.Z),
            new(mn.X, mn.Y, mx.Z), new(mx.X, mn.Y, mx.Z), new(mx.X, mx.Y, mx.Z), new(mn.X, mx.Y, mx.Z),
        ];
        var sc = new Vector2[8];
        var ok = new bool[8];
        for (int i = 0; i < 8; i++)
            ok[i] = _gameGui.WorldToScreen(Vector3.Transform(corners[i], targetWorld), out sc[i]);

        int[] edges = [0,1, 1,2, 2,3, 3,0, 4,5, 5,6, 6,7, 7,4, 0,4, 1,5, 2,6, 3,7];
        for (int e = 0; e < edges.Length; e += 2)
        {
            int a = edges[e], b = edges[e + 1];
            if (ok[a] && ok[b] && Vector2.DistanceSquared(sc[a], sc[b]) < 400000f)
                dl.AddLine(sc[a], sc[b], col, 1.3f);
        }

        Vector3 center = 0.5f * (mn + mx);
        Vector3 cw = Vector3.Transform(center, targetWorld);
        if (_gameGui.WorldToScreen(cw, out var scC))
        {
            dl.AddText(scC, col, $"{c.Name} ({c.PtsFull.Length})");
            if (c.IsFine)
                dl.AddCircleFilled(scC, 3.5f, 0xFF44FF88u);
        }

        // 腕・脚の骨芯カプセル線分＋実測半径リングを描画して、実際の腕とのズレ・太さを一目で確認可能に
        if (!c.IsFine && c.SegRadius.Length > 0)
        {
            Vector3 aW = Vector3.Transform(c.AxisA, targetWorld);
            Vector3 bW = Vector3.Transform(c.AxisB, targetWorld);
            if (_gameGui.WorldToScreen(aW, out var sa) && _gameGui.WorldToScreen(bW, out var sb))
            {
                dl.AddLine(sa, sb, 0xFF33AAFFu, 3.0f);
                dl.AddCircleFilled(sa, 3.5f, 0xFF33AAFFu);
                dl.AddCircleFilled(sb, 3.5f, 0xFF33AAFFu);
            }

            Vector3 ab = c.AxisB - c.AxisA;
            if (ab.LengthSquared() > 1e-6f)
            {
                Vector3 dir = Vector3.Normalize(ab);
                Vector3 refV = MathF.Abs(dir.Y) < 0.9f ? Vector3.UnitY : Vector3.UnitX;
                Vector3 uAx = Vector3.Normalize(Vector3.Cross(dir, refV));
                Vector3 vAx = Vector3.Normalize(Vector3.Cross(dir, uAx));
                float scale = c.IsLeg ? legRadScale : armRadScale;
                uint ringCol = c.IsLeg ? 0xAAFFAA33u : 0xDD33FFFFu;
                foreach (float t in (float[])[0.2f, 0.5f, 0.8f])
                {
                    int bi = Math.Clamp((int)(t * c.SegRadius.Length), 0, c.SegRadius.Length - 1);
                    float r = c.SegRadius[bi] * scale;
                    Vector3 ptW = Vector3.Transform(c.AxisA + ab * t, targetWorld);
                    Vector3 uW = Vector3.TransformNormal(uAx * r, targetWorld);
                    Vector3 vW = Vector3.TransformNormal(vAx * r, targetWorld);
                    DrawCircle3D(dl, ptW, uW, vW, ringCol, 1.8f);
                }
            }
        }
    }

    /// <summary>左右胸の計算上の先端位置をピンクの十字で描画（座標ズレ診断用）。</summary>
    public void DrawMarkerCross(Matrix4x4 targetWorld, Vector3 posModel, uint color, string label)
    {
        Vector3 pw = Vector3.Transform(posModel, targetWorld);
        if (!_gameGui.WorldToScreen(pw, out var sc)) return;
        var dl = ImGui.GetBackgroundDrawList();
        const float s = 8f;
        dl.AddLine(new Vector2(sc.X - s, sc.Y), new Vector2(sc.X + s, sc.Y), color, 2.2f);
        dl.AddLine(new Vector2(sc.X, sc.Y - s), new Vector2(sc.X, sc.Y + s), color, 2.2f);
        dl.AddCircleFilled(sc, 3.5f, color);
        if (!string.IsNullOrEmpty(label))
            dl.AddText(new Vector2(sc.X + 9f, sc.Y - 8f), color, label);
    }
}
