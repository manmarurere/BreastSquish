using System;
using Dalamud.Configuration;

namespace BreastSquish;

/// <summary>
/// プラグインの設定（スライダー・部位チェック・手動玉・分離オプション）を
/// Dalamud の JSON として自動保存・復元する。
/// </summary>
[Serializable]
public sealed class Configuration : IPluginConfiguration
{
    public int Version { get; set; } = 1;

    // UI 言語設定 ("auto"=Dalamud言語に自動追従, "ja"=日本語, "en"=English)
    public string UiLanguage { get; set; } = "auto";

    // 基本スライダー
    public float Strength { get; set; } = 0.85f;
    public float SmoothSigmaMm { get; set; } = 17.0f;
    public float BulgeRatio { get; set; } = 0.80f;

    // 部位別の細かい調整
    public float LegRadiusScale { get; set; } = 1.00f;
    public float LegMarginMm { get; set; } = 0.5f;
    public float ArmRadiusScale { get; set; } = 0.85f;
    public float ArmMarginMm { get; set; } = 0.0f;
    public float HandRadiusScale { get; set; } = 1.00f;
    public float HandMarginMm { get; set; } = 0.8f;

    // 胸全体・質感詳細
    public float MaxDepthMm { get; set; } = 48.0f;
    public float CleavagePush { get; set; } = 0.85f;
    public bool RecalcNormals { get; set; } = true;

    // 当たり判定の対象
    public bool CollideSelfLegs { get; set; } = true;
    public bool CollideSelfArms { get; set; } = true;
    public bool CollideSelfHands { get; set; } = true;
    public bool CollideOtherActors { get; set; } = true;
    public bool OtherHands { get; set; } = true;
    public bool OtherArms { get; set; } = true;
    public bool OtherLegs { get; set; } = true;

    // キャラ分離・表示オプション
    public bool IsolateTargetActor { get; set; } = true;
    public bool AutoUpdate { get; set; } = true;
    public bool ShowManualSpheres { get; set; } = true;
    public bool HideSpheresWhenWindowClosed { get; set; } = true;

    // 手動玉 1・2 の保存
    public bool Sphere1Enabled { get; set; }
    public int Sphere1Anchor { get; set; } = 0;
    public float Sphere1X { get; set; }
    public float Sphere1Y { get; set; }
    public float Sphere1Z { get; set; }
    public float Sphere1Radius { get; set; } = 0.075f;

    public bool Sphere2Enabled { get; set; }
    public int Sphere2Anchor { get; set; } = 1;
    public float Sphere2X { get; set; }
    public float Sphere2Y { get; set; }
    public float Sphere2Z { get; set; }
    public float Sphere2Radius { get; set; } = 0.075f;

    public SquishParams ToSquishParams() => new()
    {
        Strength = Strength,
        SmoothSigmaMm = SmoothSigmaMm,
        BulgeRatio = BulgeRatio,
        LegRadiusScale = LegRadiusScale,
        LegMarginMm = LegMarginMm,
        ArmRadiusScale = ArmRadiusScale,
        ArmMarginMm = ArmMarginMm,
        HandRadiusScale = HandRadiusScale,
        HandMarginMm = HandMarginMm,
        MaxDepthMm = MaxDepthMm,
        CleavagePush = CleavagePush,
        RecalcNormals = RecalcNormals,
        CollideSelfLegs = CollideSelfLegs,
        CollideSelfArms = CollideSelfArms,
        CollideSelfHands = CollideSelfHands,
        CollideOtherActors = CollideOtherActors,
        Sphere1 = new ManualSphereSpec
        {
            Enabled = Sphere1Enabled,
            AnchorTarget = Sphere1Anchor,
            OffsetX = Sphere1X,
            OffsetY = Sphere1Y,
            OffsetZ = Sphere1Z,
            Radius = Sphere1Radius,
        },
        Sphere2 = new ManualSphereSpec
        {
            Enabled = Sphere2Enabled,
            AnchorTarget = Sphere2Anchor,
            OffsetX = Sphere2X,
            OffsetY = Sphere2Y,
            OffsetZ = Sphere2Z,
            Radius = Sphere2Radius,
        },
    };

    public void CopyFromSquishParams(in SquishParams p)
    {
        Strength = p.Strength;
        SmoothSigmaMm = p.SmoothSigmaMm;
        BulgeRatio = p.BulgeRatio;
        LegRadiusScale = p.LegRadiusScale;
        LegMarginMm = p.LegMarginMm;
        ArmRadiusScale = p.ArmRadiusScale;
        ArmMarginMm = p.ArmMarginMm;
        HandRadiusScale = p.HandRadiusScale;
        HandMarginMm = p.HandMarginMm;
        MaxDepthMm = p.MaxDepthMm;
        CleavagePush = p.CleavagePush;
        RecalcNormals = p.RecalcNormals;
        CollideSelfLegs = p.CollideSelfLegs;
        CollideSelfArms = p.CollideSelfArms;
        CollideSelfHands = p.CollideSelfHands;
        CollideOtherActors = p.CollideOtherActors;

        Sphere1Enabled = p.Sphere1.Enabled;
        Sphere1Anchor = p.Sphere1.AnchorTarget;
        Sphere1X = p.Sphere1.OffsetX;
        Sphere1Y = p.Sphere1.OffsetY;
        Sphere1Z = p.Sphere1.OffsetZ;
        Sphere1Radius = p.Sphere1.Radius;

        Sphere2Enabled = p.Sphere2.Enabled;
        Sphere2Anchor = p.Sphere2.AnchorTarget;
        Sphere2X = p.Sphere2.OffsetX;
        Sphere2Y = p.Sphere2.OffsetY;
        Sphere2Z = p.Sphere2.OffsetZ;
        Sphere2Radius = p.Sphere2.Radius;
    }

    /// <summary>ワンクリック質感プリセット（0=標準, 1=やわらか, 2=くっきり, 3=ひかえめ）。</summary>
    public void ApplyPreset(int presetId)
    {
        switch (presetId)
        {
            case 1: // やわらか（ふんわり自然）
                Strength = 0.78f;
                SmoothSigmaMm = 22.0f;
                BulgeRatio = 0.95f;
                LegRadiusScale = 0.98f;
                LegMarginMm = 0.0f;
                ArmRadiusScale = 0.90f;
                ArmMarginMm = 0.0f;
                HandRadiusScale = 0.95f;
                HandMarginMm = 0.5f;
                MaxDepthMm = 42.0f;
                CleavagePush = 0.80f;
                break;
            case 2: // くっきり（指跡・腕の食い込み重視）
                Strength = 0.95f;
                SmoothSigmaMm = 12.0f;
                BulgeRatio = 0.70f;
                LegRadiusScale = 1.05f;
                LegMarginMm = 1.0f;
                ArmRadiusScale = 1.05f;
                ArmMarginMm = 1.0f;
                HandRadiusScale = 1.12f;
                HandMarginMm = 1.5f;
                MaxDepthMm = 55.0f;
                CleavagePush = 0.95f;
                break;
            case 3: // ひかえめ（軽く触れるだけ・崩れ防止）
                Strength = 0.60f;
                SmoothSigmaMm = 20.0f;
                BulgeRatio = 0.55f;
                LegRadiusScale = 0.92f;
                LegMarginMm = -1.5f;
                ArmRadiusScale = 0.85f;
                ArmMarginMm = -0.5f;
                HandRadiusScale = 0.90f;
                HandMarginMm = -0.5f;
                MaxDepthMm = 35.0f;
                CleavagePush = 0.65f;
                break;
            default: // 0: 標準バランス
                Strength = 0.85f;
                SmoothSigmaMm = 17.0f;
                BulgeRatio = 0.80f;
                LegRadiusScale = 1.00f;
                LegMarginMm = 0.5f;
                ArmRadiusScale = 0.85f;
                ArmMarginMm = 0.0f;
                HandRadiusScale = 1.00f;
                HandMarginMm = 0.8f;
                MaxDepthMm = 48.0f;
                CleavagePush = 0.85f;
                break;
        }
    }
}
