using System.Diagnostics;
using System.Numerics;
using Dalamud.Bindings.ImGui;
using Dalamud.Game.Command;
using Dalamud.Plugin;
using Dalamud.Plugin.Services;
using FFXIVClientStructs.FFXIV.Client.Game.Object;
using FFXIVClientStructs.FFXIV.Client.Graphics.Scene;
using SceneObjectType = FFXIVClientStructs.FFXIV.Client.Graphics.Scene.ObjectType;

namespace BreastSquish;

/// <summary>
/// GPose 用リアルタイム胸軟体衝突プラグイン：
/// ・裸ボディ（1メッシュ）および服（肌＋服＋装飾の複数サブメッシュ同時変形）に対応
/// ・自分の太もも・腕・手（5本指）＋近くの他キャラの手・腕・脚（2人ポーズ）に対応
/// ・ModelRenderer::OnRenderMaterial フックにより、同じ裸モデルの2人目キャラとの連動を分離
/// ・手動押し当て玉（最大2個・3Dワイヤーフレーム可視化）
/// ・設定の自動保存＋質感プリセット＋直感的な3タブUI
/// </summary>
public sealed unsafe class Plugin : IDalamudPlugin
{
    public string Name => "BreastSquish";
    private const string CommandName = "/bsquish";

    private readonly IDalamudPluginInterface _pi;
    private readonly ICommandManager _cmd;
    private readonly IFramework _framework;
    private readonly IObjectTable _objects;
    private readonly IPluginLog _log;

    private readonly Configuration _cfg;
    private readonly D3D11VertexSwapper _swapper;
    private readonly ActorSampler _sampler;
    private readonly SquishSolver _solver = new();
    private readonly SphereOverlay _overlay;

    private bool _windowOpen = true;
    private int _selectedObjIndex = -1;
    private int _targetSlot = 1; // 1 = 胴 (top)

    // 対象キャラのモデル群（top は複数サブメッシュ服対応、glv / dwn も全サブメッシュ対応）
    private MdlData? _topMdl;
    private MdlData.BreastTargetGroup? _breastGroup;
    private MdlData? _selfGlvMdl;
    private MdlData? _selfDwnMdl;
    private string _loadedTopPath = "";
    private string _loadedGlvPath = "";
    private string _loadedDwnPath = "";
    private long _lastEquipCheckTick;
    private long _lastGposeCheckTick;

    // UI 言語状態（"auto" は Dalamud 言語に自動追従、ヘッダ右のボタンで 1 クリック切替）
    private bool _isEn;

    private enum LoadState { Idle, NoCharBase, TopFailed, NoLod0, Loaded }
    private LoadState _loadState = LoadState.Idle;
    private string _loadedSrcRaw = "";
    private string _loadedFailPath = "";
    private int _loadedTopLayers;
    private int _loadedMuneVerts;
    private int _loadedGlvLayers;
    private int _loadedDwnLayers;

    // 他キャラの個別除外セット（デフォルトは近くの他キャラ全員 ON）
    private readonly HashSet<int> _excludedOtherIndices = [];
    private bool _otherHands = true;
    private bool _otherArms = true;
    private bool _otherLegs = true;
    private float _otherMaxRangeM = 2.0f;

    // 変形制御・表示状態（Configuration から初期化・自動保存）
    private bool _enableDeform;
    private bool _autoUpdate = true;
    private bool _forceRecompute = true;
    private bool _showManualSpheres = true;
    private bool _hideSpheresWhenWindowClosed = true;
    private bool _showAutoCollidersDebug;
    private List<ColliderPart> _lastColliders = [];

    private SquishParams _params;

    // 設定自動保存のデバウンス管理
    private bool _configDirty;
    private long _configDirtySinceMs;
    private DateTime? _lastSavedAt;

    // 省負荷用の前回シグネチャ＆作業配列
    private int _lastPoseHash;
    private Matrix4x4 _lastTargetWorld = Matrix4x4.Identity;
    private bool _hasLastTargetWorld;
    private Vector3[] _curCombinedPos = [];
    private Matrix4x4[] _vertSkin = [];
    private Vector3[] _defPos = [];
    private Vector3[] _defNrm = [];
    private byte[] _outVb = [];

    // 診断表示用
    private float _lastSolveMs;
    private int _lastColliderCount;
    private string _poseDiag = "";
    private string _pbdDiag = "";
    private readonly List<(int idx, string name, float minHandDist, float distM, int addedParts)> _otherActorsInfo = [];

    public Plugin(
        IDalamudPluginInterface pluginInterface,
        ICommandManager commandManager,
        IFramework framework,
        IObjectTable objectTable,
        IDataManager dataManager,
        IGameGui gameGui,
        IGameInteropProvider gameInterop,
        IPluginLog pluginLog)
    {
        _pi = pluginInterface;
        _cmd = commandManager;
        _framework = framework;
        _objects = objectTable;
        _log = pluginLog;

        // 保存済み設定を自動復元
        _cfg = _pi.GetPluginConfig() as Configuration ?? new Configuration();
        ApplyConfigToRuntime();

        _swapper = new D3D11VertexSwapper(gameInterop, _log)
        {
            IsolateTargetActor = _cfg.IsolateTargetActor,
        };
        _sampler = new ActorSampler(_pi, dataManager, _log);
        _overlay = new SphereOverlay(gameGui);

        _cmd.AddHandler(CommandName, new CommandInfo(OnCommand)
        {
            HelpMessage = T("胸の衝突へこみ設定ウィンドウを開閉します。", "Toggle the BreastSquish settings window."),
        });

        _pi.UiBuilder.DisableGposeUiHide = true;
        _pi.UiBuilder.DisableCutsceneUiHide = true;
        _pi.UiBuilder.Draw += DrawUi;
        _pi.UiBuilder.OpenMainUi += () => _windowOpen = true;
        _framework.Update += OnFrameworkUpdate;
    }

    private string T(string ja, string en) => _isEn ? en : ja;

    private static bool ResolveIsEnglish(string? pref, string? dalamudUiLang)
    {
        if (string.Equals(pref, "en", StringComparison.OrdinalIgnoreCase)) return true;
        if (string.Equals(pref, "ja", StringComparison.OrdinalIgnoreCase)) return false;
        return !string.IsNullOrEmpty(dalamudUiLang) &&
               !dalamudUiLang.StartsWith("ja", StringComparison.OrdinalIgnoreCase);
    }

    private string TranslateSourceTag(string src) => src switch
    {
        "実ファイル直読" => T("実ファイル直読", "Direct File"),
        "キャッシュ" => T("キャッシュ", "Cache"),
        "バニラ" => T("バニラ", "Vanilla"),
        "読込失敗" => T("読込失敗", "Load Failed"),
        _ => src,
    };

    private string FormatLoadStatus() => _loadState switch
    {
        LoadState.Idle => T("対象キャラを選んで「モデル読込」を押してください", "Select an actor and click 'Load Model'."),
        LoadState.NoCharBase => T("選択中のキャラに CharacterBase がありません。", "Selected actor has no active CharacterBase."),
        LoadState.TopFailed => T(
            $"上半身(top) の読み込み失敗: {_loadedFailPath} ({TranslateSourceTag(_loadedSrcRaw)})",
            $"Failed to load top model: {_loadedFailPath} ({TranslateSourceTag(_loadedSrcRaw)})"),
        LoadState.NoLod0 => T("LOD 0 に有効なメッシュがありません。", "No valid LOD 0 mesh found."),
        LoadState.Loaded => _isEn
            ? $"Loaded ({TranslateSourceTag(_loadedSrcRaw)}) | " +
              (_loadedTopLayers > 1 ? $"Top({_loadedTopLayers} layers): {_loadedMuneVerts} breast verts" : $"Top: {_loadedMuneVerts} breast verts") +
              $" | Hands: {(_loadedGlvLayers > 0 ? $"{_loadedGlvLayers}" : "None")} | Legs: {(_loadedDwnLayers > 0 ? $"{_loadedDwnLayers}" : "None")}"
            : $"読込OK ({TranslateSourceTag(_loadedSrcRaw)}) | " +
              (_loadedTopLayers > 1 ? $"服/胴({_loadedTopLayers}層統合):胸{_loadedMuneVerts}頂点" : $"胴:胸{_loadedMuneVerts}頂点") +
              $" | 手:{(_loadedGlvLayers > 0 ? $"{_loadedGlvLayers}層" : "なし")} | 脚:{(_loadedDwnLayers > 0 ? $"{_loadedDwnLayers}層" : "なし")}",
        _ => "",
    };

    private string FormatHitSummary(string raw) => raw switch
    {
        "なし" => T("なし", "None"),
        "接触なし" => T("接触なし", "No contact"),
        "強さ 0%" => T("強さ 0%", "Strength 0%"),
        "手動玉のみ" => T("手動玉のみ", "Manual sphere only"),
        "谷間/なし" => T("谷間/なし", "Cleavage / None"),
        _ => raw,
    };

    private void ApplyConfigToRuntime()
    {
        _isEn = ResolveIsEnglish(_cfg.UiLanguage, _pi.UiLanguage);
        _params = _cfg.ToSquishParams();
        _otherHands = _cfg.OtherHands;
        _otherArms = _cfg.OtherArms;
        _otherLegs = _cfg.OtherLegs;
        _autoUpdate = _cfg.AutoUpdate;
        _showManualSpheres = _cfg.ShowManualSpheres;
        _hideSpheresWhenWindowClosed = _cfg.HideSpheresWhenWindowClosed;
    }

    private void MarkSettingsChanged(bool recompute = true)
    {
        if (recompute) _forceRecompute = true;
        _configDirty = true;
        _configDirtySinceMs = Environment.TickCount64;
    }

    private void SaveConfigNow()
    {
        _cfg.CopyFromSquishParams(_params);
        _cfg.OtherHands = _otherHands;
        _cfg.OtherArms = _otherArms;
        _cfg.OtherLegs = _otherLegs;
        _cfg.AutoUpdate = _autoUpdate;
        _cfg.ShowManualSpheres = _showManualSpheres;
        _cfg.HideSpheresWhenWindowClosed = _hideSpheresWhenWindowClosed;
        _cfg.IsolateTargetActor = _swapper.IsolateTargetActor;
        try
        {
            _pi.SavePluginConfig(_cfg);
            _configDirty = false;
            _lastSavedAt = DateTime.Now;
        }
        catch (Exception ex)
        {
            _log.Error(ex, "Failed to save configuration");
        }
    }

    private void OnCommand(string command, string args) => _windowOpen = !_windowOpen;

    private void AutoSyncGposeTarget()
    {
        int firstGposeIdx = -1;
        for (int i = 200; i < _objects.Length; i++)
        {
            if (GetCharacterBase(i) != null)
            {
                firstGposeIdx = i;
                break;
            }
        }

        int nextIdx = _selectedObjIndex;
        if (firstGposeIdx >= 200)
        {
            // GPose 中なのに通常画面のキャラ (<200) のまま、または選択中 GPose キャラが消えた場合は GPose キャラへ自動切替
            if (_selectedObjIndex < 200 || GetCharacterBase(_selectedObjIndex) == null)
            {
                string prevName = (_selectedObjIndex >= 0 && _selectedObjIndex < _objects.Length)
                    ? (_objects[_selectedObjIndex]?.Name.TextValue ?? "")
                    : "";
                int matched = firstGposeIdx;
                if (!string.IsNullOrEmpty(prevName))
                {
                    for (int i = 200; i < _objects.Length; i++)
                    {
                        if (GetCharacterBase(i) == null) continue;
                        if (string.Equals(_objects[i]?.Name.TextValue, prevName, StringComparison.OrdinalIgnoreCase))
                        {
                            matched = i;
                            break;
                        }
                    }
                }
                nextIdx = matched;
            }
        }
        else if (_selectedObjIndex >= 200)
        {
            // GPose を抜けたら通常画面の自分 [0] へ戻す
            nextIdx = GetCharacterBase(0) != null ? 0 : -1;
        }

        if (nextIdx != _selectedObjIndex)
        {
            _selectedObjIndex = nextIdx;
            if (_topMdl != null && _selectedObjIndex >= 0)
                LoadTargetModels(preserveEnable: true);
        }
    }

    private CharacterBase* GetCharacterBase(int idx)
    {
        if (idx < 0 || idx >= _objects.Length) return null;
        var obj = _objects[idx];
        if (obj == null || obj.Address == 0) return null;
        var go = (GameObject*)obj.Address;
        if (go == null || go->DrawObject == null) return null;
        if (go->DrawObject->Object.GetObjectType() != SceneObjectType.CharacterBase) return null;
        return (CharacterBase*)go->DrawObject;
    }

    private void LoadTargetModels(bool preserveEnable = false)
    {
        bool wasEnabled = preserveEnable && _enableDeform;
        _enableDeform = false;
        _swapper.ClearTarget();
        _sampler.ClearCache();
        _topMdl = null;
        _breastGroup = null;
        _selfGlvMdl = null;
        _selfDwnMdl = null;
        _loadedTopPath = "";
        _loadedGlvPath = "";
        _loadedDwnPath = "";
        _lastColliders = [];
        _forceRecompute = true;

        var cb = GetCharacterBase(_selectedObjIndex);
        if (cb == null)
        {
            _loadState = LoadState.NoCharBase;
            return;
        }

        // 1) 上半身 (top): 裸(1層)も服(肌＋服＋装飾の複数層)も胸ウェイトを持つ全サブメッシュを統合！
        var topMdl = _sampler.GetSlotMdl(cb, _selectedObjIndex, _targetSlot, out string topPath, out string topSrc);
        if (topMdl == null)
        {
            _loadState = LoadState.TopFailed;
            _loadedFailPath = topPath;
            _loadedSrcRaw = topSrc;
            return;
        }

        var group = topMdl.BuildBreastTargetGroup();
        if (group == null)
        {
            _loadState = LoadState.NoLod0;
            return;
        }

        // 2) 手 (slot 2: glv) と 下半身 (slot 3: dwn) も全サブメッシュ読み込み
        var glvMdl = _sampler.GetSlotMdl(cb, _selectedObjIndex, 2, out string glvPath, out _);
        var dwnMdl = _sampler.GetSlotMdl(cb, _selectedObjIndex, 3, out string dwnPath, out _);

        _topMdl = topMdl;
        _breastGroup = group;
        _selfGlvMdl = glvMdl;
        _selfDwnMdl = dwnMdl;
        _loadedTopPath = topPath;
        _loadedGlvPath = glvPath;
        _loadedDwnPath = dwnPath;

        _swapper.SetTargetModel(topMdl, topMdl.Lod0Meshes[0]);
        if (wasEnabled) _enableDeform = true;

        _loadedSrcRaw = topSrc;
        _loadedTopLayers = group.SourceMeshes.Count;
        _loadedMuneVerts = group.TotalMuneVerts;
        _loadedGlvLayers = glvMdl?.Lod0Meshes.Count ?? 0;
        _loadedDwnLayers = dwnMdl?.Lod0Meshes.Count ?? 0;
        _loadState = LoadState.Loaded;
    }

    private void OnFrameworkUpdate(IFramework fw)
    {
        // 設定変更から 0.6 秒操作が止まったら自動で JSON 保存
        if (_configDirty && Environment.TickCount64 - _configDirtySinceMs >= 600)
            SaveConfigNow();

        // GPose の出入りを自動検知して [0] ⇔ [GPose][201] を自動で切り替える
        long nowTick = Environment.TickCount64;
        if (nowTick - _lastGposeCheckTick >= 250)
        {
            _lastGposeCheckTick = nowTick;
            AutoSyncGposeTarget();
        }

        if (_topMdl == null || _breastGroup == null)
        {
            _swapper.SwapEnabled = false;
            _hasLastTargetWorld = false;
            return;
        }

        var cb = GetCharacterBase(_selectedObjIndex);
        if (cb == null)
        {
            _swapper.SwapEnabled = false;
            _hasLastTargetWorld = false;
            return;
        }

        // 着替え自動検知（0.5秒ごとに胴・手・脚のモデルパス変化をチェックし、変わっていたら ON のまま自動再読込！）
        if (nowTick - _lastEquipCheckTick >= 500)
        {
            _lastEquipCheckTick = nowTick;
            string curTop = ActorSampler.GetSlotModelPath(cb, _targetSlot);
            string curGlv = ActorSampler.GetSlotModelPath(cb, 2);
            string curDwn = ActorSampler.GetSlotModelPath(cb, 3);
            if (!string.IsNullOrEmpty(curTop) &&
                (!curTop.Equals(_loadedTopPath, StringComparison.OrdinalIgnoreCase) ||
                 !curGlv.Equals(_loadedGlvPath, StringComparison.OrdinalIgnoreCase) ||
                 !curDwn.Equals(_loadedDwnPath, StringComparison.OrdinalIgnoreCase)))
            {
                LoadTargetModels(preserveEnable: true);
                return;
            }
        }

        Matrix4x4 targetWorld = ActorSampler.GetWorldMatrix(cb);
        _lastTargetWorld = targetWorld;
        _hasLastTargetWorld = true;

        if (!_enableDeform || !_swapper.IsCaptured)
        {
            _swapper.SwapEnabled = false;
            return;
        }

        _swapper.SwapEnabled = true;

        // 1) 対象キャラの姿勢を取得（2人分離のボーン行列スナップショット更新のため、静止中も軽量に取得）
        if (!_sampler.SamplePose(cb, out var nameToIdx, out var skinAll, out var bonePosModel, out string pDiag))
        {
            _poseDiag = pDiag;
            return;
        }

        // 種族ボーン補正 (human.pbd) を適用した top 用スキニング行列を作成（ミコッテ/アウラ/ヴィエラ等で c0201 モデルを 0.0mm 誤差で一致させる）
        var skinTop = _sampler.ApplyPbdForModel(cb, _topMdl, skinAll, out string pbdTopInfo);
        _pbdDiag = pbdTopInfo;

        // 2人同一モデル分離用：対象キャラと他キャラのボーン行列スナップショットを毎フレーム更新（0.02ms）
        UpdateSwapperJointSnapshot(targetWorld, nameToIdx, skinTop);

        if (!_autoUpdate && !_forceRecompute) return;

        // 胸の基準フレーム計算（絶対に交差しない鎖骨/肩＋背骨から算出）
        // 服が IVCS 胸ボーン (iv_c_mune_l/r) を使っている場合はそちらの現在位置を優先
        bool usesIvMune = _breastGroup.SourceMeshes.Any(sm =>
            sm.BoneTable.Any(b => b.Equals("iv_c_mune_l", StringComparison.OrdinalIgnoreCase)
                               || b.Equals("iv_c_mune_r", StringComparison.OrdinalIgnoreCase)));
        Vector3 pML = (usesIvMune && nameToIdx.TryGetValue("iv_c_mune_l", out int ivml)) ? bonePosModel[ivml]
            : nameToIdx.TryGetValue("j_mune_l", out int ml) ? bonePosModel[ml]
            : new Vector3(0.05f, 1.18f, 0f);
        Vector3 pMR = (usesIvMune && nameToIdx.TryGetValue("iv_c_mune_r", out int ivmr)) ? bonePosModel[ivmr]
            : nameToIdx.TryGetValue("j_mune_r", out int mr) ? bonePosModel[mr]
            : new Vector3(-0.05f, 1.18f, 0f);
        Vector3 chestCenter = 0.5f * (pML + pMR);

        Vector3 leftRaw = Vector3.UnitX;
        if (nameToIdx.TryGetValue("j_sako_l", out int skl) && nameToIdx.TryGetValue("j_sako_r", out int skr))
            leftRaw = bonePosModel[skl] - bonePosModel[skr];
        else if (nameToIdx.TryGetValue("j_ude_a_l", out int ual) && nameToIdx.TryGetValue("j_ude_a_r", out int uar))
            leftRaw = bonePosModel[ual] - bonePosModel[uar];
        else
            leftRaw = pML - pMR;

        Vector3 muneLeft = leftRaw.LengthSquared() > 1e-6f ? Vector3.Normalize(leftRaw) : Vector3.UnitX;
        Vector3 muneUp = Vector3.UnitY;
        Vector3 muneForward = Vector3.UnitZ;
        if (nameToIdx.TryGetValue("j_sebo_b", out int sb) && nameToIdx.TryGetValue("j_sebo_c", out int sc))
        {
            Vector3 upRaw = bonePosModel[sc] - bonePosModel[sb];
            if (upRaw.LengthSquared() > 1e-6f) muneUp = Vector3.Normalize(upRaw);
            Vector3 fwd = Vector3.Cross(muneLeft, muneUp);
            if (fwd.LengthSquared() > 1e-6f) muneForward = Vector3.Normalize(fwd);
            muneUp = Vector3.Normalize(Vector3.Cross(muneForward, muneLeft));
            muneLeft = Vector3.Normalize(Vector3.Cross(muneUp, muneForward));
        }

        if (!Matrix4x4.Invert(targetWorld, out Matrix4x4 targetWorldInv))
            targetWorldInv = Matrix4x4.Identity;
        Vector3 chestWorld = Vector3.Transform(chestCenter, targetWorld);

        // 2) ポーズ＋パラメータのハッシュで静止中の無駄な再計算を省く
        var nearbyOthers = CollectNearbyOtherActors(chestWorld);
        int sigHash = ComputeStateHash(bonePosModel, skinAll, nameToIdx, targetWorld, nearbyOthers);
        if (!_forceRecompute && sigHash == _lastPoseHash)
            return;

        _forceRecompute = false;
        _lastPoseHash = sigHash;

        var sw = Stopwatch.StartNew();

        var combined = _breastGroup.Combined;
        int vc = combined.VCount;
        if (_curCombinedPos.Length != vc)
        {
            _curCombinedPos = new Vector3[vc];
            _vertSkin = new Matrix4x4[vc];
            _defPos = new Vector3[vc];
            _defNrm = new Vector3[vc];
        }
        if (_outVb.Length != _topMdl.Lod0Vb.Length)
            _outVb = new byte[_topMdl.Lod0Vb.Length];

        // 3) 対象キャラの胸を持つ全サブメッシュ（裸なら1層、服なら肌＋服＋装飾すべて）を現在ポーズへスキニング（PBD 適用済み）
        MdlData.MeshInfo? singlePreMesh = null;
        Vector3[]? singlePrePos = null;
        for (int s = 0; s < _breastGroup.SourceMeshes.Count; s++)
        {
            var sm = _breastGroup.SourceMeshes[s];
            int vStart = _breastGroup.VertStarts[s];
            var tmpSkin = new Matrix4x4[sm.VCount];
            var tmpPos = ActorSampler.SkinMeshToSpace(sm, nameToIdx, skinTop, Matrix4x4.Identity, tmpSkin);
            Array.Copy(tmpPos, 0, _curCombinedPos, vStart, sm.VCount);
            Array.Copy(tmpSkin, 0, _vertSkin, vStart, sm.VCount);
            if (_breastGroup.SourceMeshes.Count == 1)
            {
                singlePreMesh = sm;
                singlePrePos = tmpPos;
            }
        }

        // 胸の正面方向 (muneForward) が確実に実際の胸の膨らみ側を向くよう最終検算
        if (nameToIdx.TryGetValue("j_sebo_c", out int scCheck))
        {
            Vector3 bm = Vector3.Zero; int bc = 0;
            for (int i = 0; i < vc; i++)
                if (combined.MuneLWeight[i] + combined.MuneRWeight[i] > 0.35f) { bm += _curCombinedPos[i]; bc++; }
            if (bc > 0)
            {
                Vector3 spineToBreast = (bm / bc) - bonePosModel[scCheck];
                if (Vector3.Dot(spineToBreast, muneForward) < 0f)
                    muneForward = -muneForward;
            }
        }

        var (breastSurfPos, breastSurfNrm) = BuildBreastSurfaceFrame(combined, _curCombinedPos);

        // 4) コライダー群を構築（自分の体の全サブメッシュ ＋ 他キャラの手・腕・脚の全サブメッシュ、全スロット PBD 補正済み）
        var colliders = new List<ColliderPart>(16);
        var skinGlv = _selfGlvMdl != null ? _sampler.ApplyPbdForModel(cb, _selfGlvMdl, skinAll, out _) : skinTop;
        var skinDwn = _selfDwnMdl != null ? _sampler.ApplyPbdForModel(cb, _selfDwnMdl, skinAll, out _) : skinTop;

        if (_params.CollideSelfArms)
            ActorSampler.AppendArmColliders(colliders, _topMdl, _selfGlvMdl, singlePreMesh, singlePrePos, nameToIdx, skinTop, skinGlv, bonePosModel, Matrix4x4.Identity, "self");
        if (_params.CollideSelfLegs && _selfDwnMdl != null)
            ActorSampler.AppendLegColliders(colliders, _selfDwnMdl, nameToIdx, skinDwn, bonePosModel, Matrix4x4.Identity, "self");
        if (_params.CollideSelfHands && _selfGlvMdl != null)
            ActorSampler.AppendHandColliders(colliders, _selfGlvMdl, nameToIdx, skinGlv, bonePosModel, Matrix4x4.Identity, breastSurfPos, breastSurfNrm, chestCenter, muneForward, "self", out _);

        // 他キャラ（2人ポーズ等の手・腕・脚）
        _otherActorsInfo.Clear();
        if (_params.CollideOtherActors)
        {
            foreach (var (oIdx, oName, oCbPtr, oWorld, distM) in nearbyOthers)
            {
                if (_excludedOtherIndices.Contains(oIdx)) continue;
                var oCb = (CharacterBase*)oCbPtr;
                if (!_sampler.SamplePose(oCb, out var oN2I, out var oSkin, out var oBonePos, out _)) continue;

                Matrix4x4 toTarget = oWorld * targetWorldInv;
                int addedParts = 0;
                float minHandDist = float.MaxValue;

                MdlData? oGlvCached = null;
                Matrix4x4[] oSkinGlv = oSkin;
                if (_otherHands || _otherArms)
                {
                    oGlvCached = _sampler.GetSlotMdl(oCb, oIdx, 2, out _, out _);
                    if (oGlvCached != null) oSkinGlv = _sampler.ApplyPbdForModel(oCb, oGlvCached, oSkin, out _);
                }

                if (_otherHands && oGlvCached != null)
                {
                    int before = colliders.Count;
                    ActorSampler.AppendHandColliders(colliders, oGlvCached, oN2I, oSkinGlv, oBonePos, toTarget, breastSurfPos, breastSurfNrm, chestCenter, muneForward, $"o{oIdx}", out minHandDist);
                    addedParts += colliders.Count - before;
                }
                if (_otherArms)
                {
                    var oTop = _sampler.GetSlotMdl(oCb, oIdx, 1, out _, out _);
                    if (oTop != null)
                    {
                        var oSkinTop = _sampler.ApplyPbdForModel(oCb, oTop, oSkin, out _);
                        int before = colliders.Count;
                        ActorSampler.AppendArmColliders(colliders, oTop, oGlvCached, null, null, oN2I, oSkinTop, oSkinGlv, oBonePos, toTarget, $"o{oIdx}");
                        addedParts += colliders.Count - before;
                    }
                }
                if (_otherLegs)
                {
                    var oDwn = _sampler.GetSlotMdl(oCb, oIdx, 3, out _, out _);
                    if (oDwn != null)
                    {
                        var oSkinDwn = _sampler.ApplyPbdForModel(oCb, oDwn, oSkin, out _);
                        int before = colliders.Count;
                        ActorSampler.AppendLegColliders(colliders, oDwn, oN2I, oSkinDwn, oBonePos, toTarget, $"o{oIdx}");
                        addedParts += colliders.Count - before;
                    }
                }

                _otherActorsInfo.Add((oIdx, oName, minHandDist, distM, addedParts));
            }
        }
        _lastColliders = colliders;

        // 5) 軟体衝突・体積保存バルジ・3D空間グリッド平滑化（肌と服を一体変位場で処理）・法線再計算を実行
        _solver.Solve(
            combined, _curCombinedPos, pML, pMR, muneForward, muneLeft, muneUp,
            colliders, _params, _defPos, _defNrm);

        // 6) 逆スキニングで各サブメッシュそれぞれの VB オフセットへ正確に書き戻し
        Buffer.BlockCopy(_topMdl.Lod0Vb, 0, _outVb, 0, _topMdl.Lod0Vb.Length);
        for (int s = 0; s < _breastGroup.SourceMeshes.Count; s++)
        {
            var sm = _breastGroup.SourceMeshes[s];
            int vStart = _breastGroup.VertStarts[s];

            int posBase = sm.PosStream >= 0 ? sm.VbOfs[sm.PosStream] + sm.PosOffset : -1;
            int posStride = sm.PosStream >= 0 ? sm.VbStride[sm.PosStream] : 0;
            byte posType = sm.PosType;

            int nrmBase = sm.NrmStream >= 0 ? sm.VbOfs[sm.NrmStream] + sm.NrmOffset : -1;
            int nrmStride = sm.NrmStream >= 0 ? sm.VbStride[sm.NrmStream] : 0;
            byte nrmType = sm.NrmType;

            for (int i = 0; i < sm.VCount; i++)
            {
                if (sm.MuneLWeight[i] + sm.MuneRWeight[i] <= 0.001f) continue;

                int ci = vStart + i;
                if (Matrix4x4.Invert(_vertSkin[ci], out Matrix4x4 invS))
                {
                    Vector3 rp = Vector3.Transform(_defPos[ci], invS);
                    if (posBase >= 0) MdlData.WriteVec3(_outVb, posBase + i * posStride, posType, rp);

                    if (_params.RecalcNormals && nrmBase >= 0)
                    {
                        float dispLen = Vector3.Distance(_defPos[ci], _curCombinedPos[ci]);
                        if (dispLen > 0.0004f)
                        {
                            var sk = _vertSkin[ci];
                            var n = _defNrm[ci];
                            var nr = new Vector3(
                                n.X * sk.M11 + n.Y * sk.M12 + n.Z * sk.M13,
                                n.X * sk.M21 + n.Y * sk.M22 + n.Z * sk.M23,
                                n.X * sk.M31 + n.Y * sk.M32 + n.Z * sk.M33);
                            Vector3 calcN = nr.LengthSquared() > 1e-8f ? Vector3.Normalize(nr) : sm.RestNrm[i];
                            float t = Math.Clamp((dispLen - 0.0004f) / 0.0036f, 0f, 1f);
                            t = t * t * (3f - 2f * t);
                            Vector3 blended = Vector3.Lerp(sm.RestNrm[i], calcN, t);
                            Vector3 finalN = blended.LengthSquared() > 1e-8f ? Vector3.Normalize(blended) : sm.RestNrm[i];
                            MdlData.WriteVec3(_outVb, nrmBase + i * nrmStride, nrmType, finalN);
                        }
                    }
                }
            }
        }

        _swapper.PublishDeformedVb(_outVb);

        sw.Stop();
        _lastSolveMs = (float)sw.Elapsed.TotalMilliseconds;
        _lastColliderCount = colliders.Count;
        _poseDiag = $"{pDiag} | {ActorSampler.GetTransformDiag(cb)}";
    }

    /// <summary>
    /// 対象キャラおよび他キャラの「全胸サブメッシュごとの BoneTable[0] と j_mune_l」のスキニング行列を
    /// D3D11VertexSwapper へ渡し、裸(1層)でも服(複数層)でも t0 ボーン行列バッファ照合で2人目を完全分離する。
    /// </summary>
    private void UpdateSwapperJointSnapshot(Matrix4x4 targetWorld, Dictionary<string, int> targetN2I, Matrix4x4[] targetSkin)
    {
        if (_breastGroup == null || _breastGroup.SourceMeshes.Count == 0) return;

        Vector3 camPos = Vector3.Zero;
        Matrix4x4 viewMat = Matrix4x4.Identity;
        var cm = CameraManager.Instance();
        if (cm != null && cm->CurrentCamera != null)
        {
            var cam = cm->CurrentCamera;
            camPos = new Vector3(cam->Position.X, cam->Position.Y, cam->Position.Z);
            viewMat = cam->ViewMatrix;
        }

        // 他キャラの姿勢を1回だけ収集して全サブメッシュ仕様で使い回す
        bool targetIsGpose = _selectedObjIndex >= 200;
        var otherPoses = new List<(Dictionary<string, int> n2i, Matrix4x4[] skin, Matrix4x4 world)>(4);
        for (int i = 0; i < _objects.Length; i++)
        {
            if (i == _selectedObjIndex) continue;
            if (targetIsGpose && i < 200) continue;
            if (!targetIsGpose && i >= 200) continue;
            var ocb = GetCharacterBase(i);
            if (ocb == null) continue;
            if (!_sampler.SamplePose(ocb, out var oN2I, out var oSkin, out _, out _)) continue;
            var oSkinPbd = _sampler.ApplyPbdForModel(ocb, _topMdl, oSkin, out _);
            otherPoses.Add((oN2I, oSkinPbd, ActorSampler.GetWorldMatrix(ocb)));
        }

        static Matrix4x4 GetSkin(Dictionary<string, int> n2i, Matrix4x4[] sk, string bn) =>
            (n2i.TryGetValue(bn, out int bi) && bi < sk.Length) ? sk[bi] : Matrix4x4.Identity;

        var specs = new List<D3D11VertexSwapper.SubMeshJointSpec>(_breastGroup.SourceMeshes.Count);
        foreach (var sm in _breastGroup.SourceMeshes)
        {
            var bt = sm.BoneTable;
            if (bt.Length == 0) continue;

            int btIdxA = 0;
            string bnA = bt[0];
            int btIdxB = Array.FindIndex(bt, MdlData.IsLeftBreastBone);
            if (btIdxB < 0) btIdxB = Array.FindIndex(bt, MdlData.IsRightBreastBone);
            if (btIdxB < 0 && bt.Length > 1) btIdxB = 1;
            string bnB = btIdxB >= 0 ? bt[btIdxB] : bnA;

            var targetA = D3D11VertexSwapper.BuildMatrixVariants(GetSkin(targetN2I, targetSkin, bnA), targetWorld, camPos, viewMat);
            var targetB = D3D11VertexSwapper.BuildMatrixVariants(GetSkin(targetN2I, targetSkin, bnB), targetWorld, camPos, viewMat);

            var othersA = new float[otherPoses.Count][][];
            var othersB = new float[otherPoses.Count][][];
            for (int k = 0; k < otherPoses.Count; k++)
            {
                var (oN2I, oSkin, ow) = otherPoses[k];
                othersA[k] = D3D11VertexSwapper.BuildMatrixVariants(GetSkin(oN2I, oSkin, bnA), ow, camPos, viewMat);
                othersB[k] = D3D11VertexSwapper.BuildMatrixVariants(GetSkin(oN2I, oSkin, bnB), ow, camPos, viewMat);
            }

            specs.Add(new D3D11VertexSwapper.SubMeshJointSpec
            {
                ExpectedByteWidth = (uint)(bt.Length * 48),
                BoneIdxA = btIdxA,
                BoneIdxB = btIdxB,
                TargetA = targetA,
                TargetB = targetB,
                OthersA = othersA,
                OthersB = othersB,
            });
        }

        _swapper.UpdateJointMatchSnapshot(new D3D11VertexSwapper.JointMatchSnapshot
        {
            SubMeshes = specs.ToArray(),
        });
    }

    private static (Vector3[] pos, Vector3[] nrm) BuildBreastSurfaceFrame(MdlData.MeshInfo mesh, Vector3[] curPos)
    {
        int vc = mesh.VCount;
        var vn = new Vector3[vc];
        var tris = mesh.Tris;
        for (int i = 0; i + 2 < tris.Length; i += 3)
        {
            int a = tris[i], b = tris[i + 1], c = tris[i + 2];
            if (a >= vc || b >= vc || c >= vc) continue;
            Vector3 fn = Vector3.Cross(curPos[b] - curPos[a], curPos[c] - curPos[a]);
            vn[a] += fn;
            vn[b] += fn;
            vn[c] += fn;
        }

        var outP = new List<Vector3>(800);
        var outN = new List<Vector3>(800);
        int step = Math.Max(1, mesh.MuneVertCount / 600);
        int seen = 0;
        for (int i = 0; i < vc; i++)
        {
            if (mesh.MuneLWeight[i] + mesh.MuneRWeight[i] <= 0.15f) continue;
            if ((seen++ % step) != 0) continue;
            float l2 = vn[i].LengthSquared();
            if (l2 <= 1e-10f) continue;
            outP.Add(curPos[i]);
            outN.Add(vn[i] / MathF.Sqrt(l2));
        }
        return (outP.ToArray(), outN.ToArray());
    }

    private List<(int idx, string name, nint cbPtr, Matrix4x4 world, float distM)> CollectNearbyOtherActors(Vector3 chestWorld)
    {
        var list = new List<(int, string, nint, Matrix4x4, float)>();
        bool targetIsGpose = _selectedObjIndex >= 200;

        for (int i = 0; i < _objects.Length; i++)
        {
            if (i == _selectedObjIndex) continue;
            if (targetIsGpose && i < 200) continue;
            if (!targetIsGpose && i >= 200) continue;

            var cb = GetCharacterBase(i);
            if (cb == null) continue;
            Matrix4x4 w = ActorSampler.GetWorldMatrix(cb);
            Vector3 rootPos = w.Translation;
            float dist = Vector3.Distance(rootPos + new Vector3(0f, 1.0f, 0f), chestWorld);
            if (dist > _otherMaxRangeM) continue;

            string nm = _objects[i]?.Name.TextValue ?? "";
            if (string.IsNullOrWhiteSpace(nm)) nm = T("(無名)", "(Unnamed)");
            list.Add((i, nm, (nint)cb, w, dist));
        }
        return list;
    }

    private int ComputeStateHash(
        Vector3[] bonePos,
        Matrix4x4[] skinAll,
        Dictionary<string, int> n2i,
        Matrix4x4 targetWorld,
        List<(int idx, string name, nint cbPtr, Matrix4x4 world, float distM)> others)
    {
        var hc = new HashCode();
        hc.Add(_params.Strength);
        hc.Add(_params.LegRadiusScale);
        hc.Add(_params.LegMarginMm);
        hc.Add(_params.ArmRadiusScale);
        hc.Add(_params.ArmMarginMm);
        hc.Add(_params.HandRadiusScale);
        hc.Add(_params.HandMarginMm);
        hc.Add(_params.MaxDepthMm);
        hc.Add(_params.SmoothSigmaMm);
        hc.Add(_params.BulgeRatio);
        hc.Add(_params.CleavagePush);
        hc.Add(_params.RecalcNormals);
        hc.Add(_params.CollideSelfLegs);
        hc.Add(_params.CollideSelfArms);
        hc.Add(_params.CollideSelfHands);
        hc.Add(_params.CollideOtherActors);
        hc.Add(_otherHands);
        hc.Add(_otherArms);
        hc.Add(_otherLegs);
        hc.Add(_params.Sphere1);
        hc.Add(_params.Sphere2);

        static void AddV(ref HashCode h, Vector3 v)
        {
            h.Add((int)MathF.Round(v.X * 5000f));
            h.Add((int)MathF.Round(v.Y * 5000f));
            h.Add((int)MathF.Round(v.Z * 5000f));
        }

        string[] keyBones =
        [
            "j_mune_l", "j_mune_r", "iv_c_mune_l", "iv_c_mune_r", "iv_mune_l", "iv_mune_r",
            "j_sebo_b", "j_sebo_c", "j_sako_l", "j_sako_r",
            "j_ude_a_l", "j_ude_b_l", "j_te_l", "j_oya_b_l", "j_hito_b_l", "j_naka_b_l", "j_ko_b_l",
            "j_ude_a_r", "j_ude_b_r", "j_te_r", "j_oya_b_r", "j_hito_b_r", "j_naka_b_r", "j_ko_b_r",
            "j_asi_a_l", "j_asi_b_l", "j_asi_a_r", "j_asi_b_r",
        ];
        foreach (var bn in keyBones)
        {
            if (n2i.TryGetValue(bn, out int bi) && bi < bonePos.Length)
            {
                AddV(ref hc, bonePos[bi]);
                if (bi < skinAll.Length)
                {
                    ref var sm = ref skinAll[bi];
                    AddV(ref hc, new Vector3(sm.M11, sm.M22, sm.M33));
                    AddV(ref hc, new Vector3(sm.M12, sm.M23, sm.M31));
                }
            }
        }

        AddV(ref hc, targetWorld.Translation);
        AddV(ref hc, new Vector3(targetWorld.M11, targetWorld.M22, targetWorld.M33));

        hc.Add(others.Count);
        foreach (var (oIdx, _, oCbPtr, oWorld, _) in others)
        {
            if (_excludedOtherIndices.Contains(oIdx)) continue;
            var oCb = (CharacterBase*)oCbPtr;
            hc.Add(oIdx);
            AddV(ref hc, oWorld.Translation);
            AddV(ref hc, new Vector3(oWorld.M11, oWorld.M13, oWorld.M31));
            if (oCb->Skeleton != null && oCb->Skeleton->PartialSkeletonCount > 0)
            {
                var p = oCb->Skeleton->PartialSkeletons[0].GetHavokPose(0);
                if (p != null)
                {
                    int nb = p->ModelPose.Length;
                    for (int k = 0; k < nb; k++)
                    {
                        var mp = p->ModelPose[k];
                        AddV(ref hc, new Vector3(mp.Translation.X, mp.Translation.Y, mp.Translation.Z));
                    }
                }
            }
        }
        return hc.ToHashCode();
    }

    // ==================== UI 描画（直感的な 3 タブ構成・日英切替対応） ====================

    private void DrawUi()
    {
        // 手動玉の 3D ワイヤーフレーム可視化
        if (_enableDeform && _showManualSpheres && _hasLastTargetWorld && (_windowOpen || !_hideSpheresWhenWindowClosed))
        {
            if (_params.Sphere1.Enabled)
            {
                _overlay.DrawWireSphere(
                    _lastTargetWorld,
                    _solver.LastSphere1ModelCenter,
                    _params.Sphere1.Radius,
                    0xDDFFCC33u,
                    0xFFFFFF66u,
                    T($"玉1 (r={_params.Sphere1.Radius * 100f:F1}cm)", $"Sphere 1 (r={_params.Sphere1.Radius * 100f:F1}cm)"));
            }
            if (_params.Sphere2.Enabled)
            {
                _overlay.DrawWireSphere(
                    _lastTargetWorld,
                    _solver.LastSphere2ModelCenter,
                    _params.Sphere2.Radius,
                    0xDDAA66FFu,
                    0xFFCC99FFu,
                    T($"玉2 (r={_params.Sphere2.Radius * 100f:F1}cm)", $"Sphere 2 (r={_params.Sphere2.Radius * 100f:F1}cm)"));
            }
        }

        // 自動判定確認用 3D 枠（既定 OFF）
        if (_enableDeform && _showAutoCollidersDebug && _hasLastTargetWorld && (_windowOpen || !_hideSpheresWhenWindowClosed))
        {
            var cols = _lastColliders;
            for (int i = 0; i < cols.Count; i++)
                _overlay.DrawColliderDebug(_lastTargetWorld, cols[i], _params.LegRadiusScale, _params.ArmRadiusScale);
            _overlay.DrawMarkerCross(_lastTargetWorld, _solver.LastLeftTipModel, 0xFFFF55FFu, T("左胸先端", "L Breast Tip"));
            _overlay.DrawMarkerCross(_lastTargetWorld, _solver.LastRightTipModel, 0xFFFF55FFu, T("右胸先端", "R Breast Tip"));
        }

        if (!_windowOpen) return;

        ImGui.SetNextWindowSize(new Vector2(560, 570), ImGuiCond.FirstUseEver);
        string winTitle = T("BreastSquish - GPose 胸へこみ (/bsquish)", "BreastSquish - GPose Breast Squish (/bsquish)") + "###BreastSquishMain";
        if (!ImGui.Begin(winTitle, ref _windowOpen))
        {
            ImGui.End();
            return;
        }

        // ---- 上部常設バー：状態＆言語切替＆キャラ読込＆メインスイッチ ----
        if (!string.IsNullOrEmpty(_swapper.InitError))
            ImGui.TextColored(new Vector4(1f, 0.35f, 0.35f, 1f), T($"フックエラー: {_swapper.InitError}", $"Hook Error: {_swapper.InitError}"));
        else
            ImGui.TextColored(new Vector4(0.45f, 0.95f, 0.6f, 1f), T("フック:有効", "Hook: OK"));

        ImGui.SameLine();
        var capCol = _swapper.IsCaptured ? new Vector4(0.45f, 0.95f, 0.6f, 1f) : new Vector4(1f, 0.85f, 0.4f, 1f);
        ImGui.TextColored(capCol, T(
            $"| バッファ:{(_swapper.IsCaptured ? "捕捉済" : "未捕捉")}",
            $"| Buffer: {(_swapper.IsCaptured ? "Ready" : "Waiting")}"));

        ImGui.SameLine();
        if (_swapper.IsolateTargetActor)
        {
            string isoTxt = _swapper.IsIsolationActive
                ? T($"| キャラ分離:有効({_swapper.IsolationModeLabel} 除外:{_swapper.IsolatedSkipsPerSec}/s)",
                    $"| Isolation: ON ({_swapper.IsolationModeLabel}, skip:{_swapper.IsolatedSkipsPerSec}/s)")
                : T("| キャラ分離:検出中(安全通し)", "| Isolation: Detecting");
            ImGui.TextColored(new Vector4(0.65f, 0.9f, 1f, 1f), isoTxt);
        }
        else
        {
            ImGui.TextDisabled(T("| キャラ分離:OFF", "| Isolation: OFF"));
        }

        // 右端にワンクリックの日英言語切替ボタンを配置
        string langBtn = _isEn ? "日本語###LangToggle" : "English###LangToggle";
        string langLabelOnly = _isEn ? "日本語" : "English";
        float langW = ImGui.CalcTextSize(langLabelOnly).X + ImGui.GetStyle().FramePadding.X * 2f + 4f;
        ImGui.SameLine();
        float availAfterIso = ImGui.GetContentRegionAvail().X;
        if (availAfterIso > langW + 6f)
            ImGui.SetCursorPosX(ImGui.GetCursorPosX() + availAfterIso - langW);
        if (ImGui.SmallButton(langBtn))
        {
            _isEn = !_isEn;
            _cfg.UiLanguage = _isEn ? "en" : "ja";
            SaveConfigNow();
        }
        Tooltip(T("Switch UI to English (設定は自動保存されます)", "UIを日本語に切り替える (auto-saved)"));

        // 対象キャラ選択（GPose キャラをリスト最上部に優先表示）
        var actors = new List<(int idx, string label)>();
        bool hasGpose = false;
        string unnamed = T("(無名)", "(Unnamed)");
        for (int i = 200; i < _objects.Length; i++)
        {
            if (GetCharacterBase(i) == null) continue;
            hasGpose = true;
            string nm = _objects[i]?.Name.TextValue ?? unnamed;
            if (string.IsNullOrWhiteSpace(nm)) nm = unnamed;
            actors.Add((i, $"[GPose] [{i}] {nm}"));
        }
        for (int i = 0; i < Math.Min(200, _objects.Length); i++)
        {
            if (GetCharacterBase(i) == null) continue;
            string nm = _objects[i]?.Name.TextValue ?? unnamed;
            if (string.IsNullOrWhiteSpace(nm)) nm = unnamed;
            string tag = i == 0
                ? (hasGpose ? T("[GPose外] ", "[Outside GPose] ") : T("[自分] ", "[Self] "))
                : "";
            actors.Add((i, $"{tag}[{i}] {nm}"));
        }
        if (_selectedObjIndex < 0 && actors.Count > 0)
            _selectedObjIndex = actors[0].idx;

        string preview = actors.FirstOrDefault(a => a.idx == _selectedObjIndex).label ?? T("キャラ未選択", "No actor selected");
        ImGui.SetNextItemWidth(300f);
        if (ImGui.BeginCombo("##targetActor", preview))
        {
            foreach (var (idx, label) in actors)
            {
                bool sel = idx == _selectedObjIndex;
                if (ImGui.Selectable(label, sel) && idx != _selectedObjIndex)
                {
                    _selectedObjIndex = idx;
                    if (_topMdl != null) LoadTargetModels(preserveEnable: true);
                }
                if (sel) ImGui.SetItemDefaultFocus();
            }
            ImGui.EndCombo();
        }
        ImGui.SameLine();
        if (ImGui.Button(T("モデル読込", "Load Model") + "###BtnLoad"))
            LoadTargetModels(preserveEnable: true);
        Tooltip(T("裸でも服でもOK。着替え・キャラ切替のあとに押します。", "Works for both naked bodies and outfits. Click after changing actor or outfit."));
        ImGui.SameLine();
        if (ImGui.Button(T("リセット", "Reset") + "###BtnReset"))
        {
            _enableDeform = false;
            _swapper.ClearTarget();
        }

        ImGui.TextDisabled(FormatLoadStatus());

        ImGui.BeginDisabled(!_swapper.IsCaptured);
        if (ImGui.Checkbox(T("胸のへこみ変形を有効にする（OFFで即元に戻る）", "Enable Breast Squish (OFF restores immediately)") + "###ChkEnable", ref _enableDeform))
        {
            if (!_enableDeform) _swapper.SwapEnabled = false;
            else _forceRecompute = true;
        }
        ImGui.SameLine();
        if (ImGui.Checkbox(T("自動追従", "Auto-Update") + "###ChkAuto", ref _autoUpdate)) MarkSettingsChanged(recompute: false);

        ImGui.TextDisabled(T(
            $"計算:{_lastSolveMs:F1}ms | 接触頂点:{_solver.LastContactVerts} | 最大変位:{_solver.LastMaxDispMm:F1}mm",
            $"Calc: {_lastSolveMs:F1}ms | Contacts: {_solver.LastContactVerts} | Max disp: {_solver.LastMaxDispMm:F1}mm"));
        ImGui.PushStyleColor(ImGuiCol.Text, new Vector4(0.75f, 0.92f, 1f, 1f));
        ImGui.TextWrapped(T($"接触中: {FormatHitSummary(_solver.LastHitSummary)}", $"Hitting: {FormatHitSummary(_solver.LastHitSummary)}"));
        ImGui.PopStyleColor();

        ImGui.Separator();

        // ---- 3 タブ構成（迷わない直感操作 ＋ 細かい部位別微調整） ----
        if (ImGui.BeginTabBar("MainTabs"))
        {
            if (ImGui.BeginTabItem(T("かんたん調整", "Simple") + "###TabSimple"))
            {
                DrawSimpleTab();
                ImGui.EndTabItem();
            }
            if (ImGui.BeginTabItem(T("部位ごとの微調整", "Per-Part Tuning") + "###TabDetail"))
            {
                DrawDetailTab();
                ImGui.EndTabItem();
            }
            if (ImGui.BeginTabItem(T("手動の玉（3D可視化）", "Manual Spheres (3D)") + "###TabSpheres"))
            {
                DrawManualSpheresTab();
                ImGui.EndTabItem();
            }
            ImGui.EndTabBar();
        }

        ImGui.EndDisabled();

        ImGui.Separator();
        string footer = _lastSavedAt == null
            ? T("※設定は変更すると自動で保存されます（次回起動時もそのまま）", "Settings are auto-saved automatically across restarts.")
            : T($"※自動保存済み ({_lastSavedAt:HH:mm:ss})", $"Auto-saved ({_lastSavedAt:HH:mm:ss})");
        ImGui.TextDisabled(footer);
        ImGui.End();
    }

    private void DrawSimpleTab()
    {
        // 1) ワンクリック質感プリセット
        ImGui.Text(T("プリセット（ワンクリック切り替え）:", "Presets (1-Click):"));
        if (ImGui.Button(T("標準バランス", "Balanced") + "###Pre0")) { ApplyPresetAndSave(0); }
        Tooltip(T("太もも・腕・手すべて自然に動く標準設定", "Balanced default for thighs, arms, and hands."));
        ImGui.SameLine();
        if (ImGui.Button(T("やわらか", "Soft") + "###Pre1")) { ApplyPresetAndSave(1); }
        Tooltip(T("フチがなだらかで肉がふんわり盛り上がる設定", "Softer edges with more volume-preserving bulge."));
        ImGui.SameLine();
        if (ImGui.Button(T("くっきり", "Crisp") + "###Pre2")) { ApplyPresetAndSave(2); }
        Tooltip(T("指跡や腕の食い込みがはっきり出る設定", "Sharper finger marks and deeper arm indentation."));
        ImGui.SameLine();
        if (ImGui.Button(T("ひかえめ", "Subtle") + "###Pre3")) { ApplyPresetAndSave(3); }
        Tooltip(T("軽くへこむだけにして崩れを抑える設定", "Gentler indentation to minimize distortion."));

        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();

        // 2) 基本の 3 スライダーだけ！
        ImGui.Text(T("基本の調整（普段はここだけでOK）", "Basic Controls (Usually All You Need)"));

        float strPct = _params.Strength * 100f;
        if (SliderWithReset("strength", T("へこみの強さ", "Squish Strength"), ref strPct, 0f, 100f, 85f, "%.0f %%",
                T("全体のへこみ具合を 0〜100% で調整します。強すぎるときはまずここを下げます。",
                  "Overall indentation strength (0-100%). Lower this first if deformation looks too strong.")))
        {
            _params.Strength = strPct * 0.01f;
            MarkSettingsChanged();
        }

        if (SliderWithReset("sigma", T("柔らかさ（くっきり ←→ ふんわり）", "Softness (Crisp <-> Soft)"), ref _params.SmoothSigmaMm, 8.0f, 28.0f, 17.0f, "%.1f mm",
                T("小さいほど指跡・腕跡がくっきり、大きいほどフチがなだらかになります。",
                  "Smaller values give sharper finger/arm marks; larger values make smoother, softer curves.")))
        {
            MarkSettingsChanged();
        }

        float bulgePct = _params.BulgeRatio * 100f;
        if (SliderWithReset("bulge", T("肉の盛り上がり", "Flesh Bulge"), ref bulgePct, 0f, 130f, 80f, "%.0f %%",
                T("押し潰された肉が周囲へ逃げてムニュッと盛り上がる量です。",
                  "How much displaced volume bulges outward around the indentation.")))
        {
            _params.BulgeRatio = bulgePct * 0.01f;
            MarkSettingsChanged();
        }

        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();

        // 3) 当たり判定の対象 ON/OFF
        ImGui.Text(T("当たり判定の対象", "Collision Targets"));
        if (ImGui.Checkbox(T("自分の太もも・脚", "Own Thighs/Legs") + "###SelfLegs", ref _params.CollideSelfLegs)) MarkSettingsChanged();
        ImGui.SameLine();
        if (ImGui.Checkbox(T("自分の腕", "Own Arms") + "###SelfArms", ref _params.CollideSelfArms)) MarkSettingsChanged();
        ImGui.SameLine();
        if (ImGui.Checkbox(T("自分の手・5本指", "Own Hands/Fingers") + "###SelfHands", ref _params.CollideSelfHands)) MarkSettingsChanged();

        if (ImGui.Checkbox(T("他キャラの体にも反応する（2人ポーズ対応）", "Collide with Nearby Actors (2-Person Poses)") + "###OtherAll", ref _params.CollideOtherActors)) MarkSettingsChanged();
        if (_params.CollideOtherActors)
        {
            ImGui.Indent();
            if (ImGui.Checkbox(T("他キャラの手・5本指", "Other Hands/Fingers") + "###OtherHands", ref _otherHands)) MarkSettingsChanged();
            ImGui.SameLine();
            if (ImGui.Checkbox(T("他キャラの腕", "Other Arms") + "###OtherArms", ref _otherArms)) MarkSettingsChanged();
            ImGui.SameLine();
            if (ImGui.Checkbox(T("他キャラの脚", "Other Legs") + "###OtherLegs", ref _otherLegs)) MarkSettingsChanged();

            if (_otherActorsInfo.Count == 0)
                ImGui.TextDisabled(T("近くに検出中の他キャラはいません（2.0m 以内で自動検出）", "No nearby actors detected (auto-detected within 2.0m)."));
            else
                foreach (var (oIdx, oName, minHandDist, distM, addedParts) in _otherActorsInfo)
                {
                    string line = _isEn
                        ? $"[{oIdx}] {oName} ({(minHandDist < 10f ? $"Hand: {minHandDist * 100f:F1}cm" : $"Dist: {distM * 100f:F0}cm")}, Parts: {addedParts})"
                        : $"[{oIdx}] {oName} ({(minHandDist < 10f ? $"手距離:{minHandDist * 100f:F1}cm" : $"距離:{distM * 100f:F0}cm")}, 判定部位:{addedParts})";
                    ImGui.TextColored(new Vector4(0.65f, 0.9f, 1f, 1f), $"• {line}");
                }
            ImGui.Unindent();
        }

        ImGui.Spacing();
        ImGui.Separator();
        ImGui.Spacing();

        // 4) 2人裸分離＆デバッグ表示
        bool iso = _swapper.IsolateTargetActor;
        if (ImGui.Checkbox(T("同じ裸モデルの他キャラと胸を連動させない（2人並び撮影用）", "Isolate Target Actor (Prevent Identical-Body Sync)") + "###ChkIso", ref iso))
        {
            _swapper.IsolateTargetActor = iso;
            MarkSettingsChanged(recompute: false);
        }
        Tooltip(T("2人とも同じ裸モデルを着ているとき、対象キャラの胸だけへこませます。",
                  "Deforms only the selected actor even when two characters share the exact same body model."));

        ImGui.Checkbox(T("確認用の3D判定枠を表示する（撮影時はOFF）", "Show 3D Debug Collider Guides (OFF for Screenshots)") + "###ChkDbg", ref _showAutoCollidersDebug);
        if (_showAutoCollidersDebug && !string.IsNullOrEmpty(_solver.LastArmDiag))
            ImGui.TextWrapped(T($"腕診断 [{_pbdDiag}]: {_solver.LastArmDiag}", $"Arm Diag [{_pbdDiag}]: {_solver.LastArmDiag}"));
        if (_swapper.IsolateTargetActor && !_swapper.IsIsolationActive && !string.IsNullOrEmpty(_swapper.CbDiag))
        {
            ImGui.TextWrapped($"CB Diag: {_swapper.CbDiag}");
        }
    }

    private void DrawDetailTab()
    {
        ImGui.TextDisabled(T(
            "※スライダーを Ctrl+クリック すると数値を直接手入力できます。右の [戻] で既定値へ戻せます。",
            "Tip: Ctrl+Click any slider to type a number directly. Click [Rst] to reset to default."));
        ImGui.Spacing();

        string multFmt = T("%.2f 倍", "%.2fx");

        // 太もも・脚
        ImGui.TextColored(new Vector4(1f, 0.85f, 0.55f, 1f), T("太もも・脚", "Thighs & Legs"));
        if (SliderWithReset("legScale", T("脚の太さ倍率", "Leg Thickness Scale"), ref _params.LegRadiusScale, 0.50f, 1.30f, 1.00f, multFmt,
                T("太もも・すねの当たり判定の太さです（1.00倍＝見た目の肌そのまま）。",
                  "Collider thickness for thighs and shins (1.00x = actual mesh surface).")))
            MarkSettingsChanged();
        if (SliderWithReset("legMargin", T("脚の反応しきい値", "Leg Contact Threshold"), ref _params.LegMarginMm, -10.0f, 5.0f, 0.5f, "%.1f mm",
                T("プラスにすると早めに反応、マイナスにすると深く食い込んだ時だけ反応します。",
                  "Positive reacts earlier; negative reacts only on deeper contact.")))
            MarkSettingsChanged();

        ImGui.Separator();

        // 腕
        ImGui.TextColored(new Vector4(1f, 0.85f, 0.55f, 1f), T("腕（上腕・前腕）", "Arms (Upper & Forearm)"));
        if (SliderWithReset("armScale", T("腕の太さ倍率", "Arm Thickness Scale"), ref _params.ArmRadiusScale, 0.40f, 1.35f, 0.85f, multFmt,
                T("腕・肘の当たり判定の太さです（0.85倍前後が実寸目安。食い込みすぎるときは下げます）。",
                  "Collider thickness for arms/elbows (~0.85x matches slim arms; lower if indent is too strong).")))
            MarkSettingsChanged();
        if (SliderWithReset("armMargin", T("腕の反応しきい値", "Arm Contact Threshold"), ref _params.ArmMarginMm, -10.0f, 5.0f, 0.0f, "%.1f mm",
                T("プラスで早めに反応、マイナスにすると深く食い込んだ時だけ反応します。",
                  "Positive reacts earlier; negative reacts only on deeper contact.")))
            MarkSettingsChanged();

        ImGui.Separator();

        // 手・5本指（自分＆他キャラ共通）
        ImGui.TextColored(new Vector4(0.55f, 1f, 0.75f, 1f), T("手・5本指（自分・他キャラ共通）", "Hands & 5 Fingers (Self & Other Actors)"));
        if (SliderWithReset("handScale", T("手の反応の広さ", "Hand Reach Scale"), ref _params.HandRadiusScale, 0.60f, 1.40f, 1.00f, multFmt,
                T("指や手のひらが胸を押し込む範囲の広さです。小さくすると指跡が細くくっきりします。",
                  "Push radius of fingers and palms. Smaller values produce sharper, narrower finger marks.")))
            MarkSettingsChanged();
        if (SliderWithReset("handMargin", T("手の反応しきい値", "Hand Contact Threshold"), ref _params.HandMarginMm, -10.0f, 5.0f, 0.8f, "%.1f mm",
                T("マイナスで深く押し当てた時だけ反応、プラスで軽く触れただけで反応します。",
                  "Negative reacts only when pressed deeply; positive reacts on light touch.")))
            MarkSettingsChanged();

        ImGui.Separator();

        // 胸全体・質感
        ImGui.TextColored(new Vector4(0.85f, 0.85f, 1f, 1f), T("胸全体・質感", "Overall Breast & Softness"));
        if (SliderWithReset("maxDepth", T("最大へこみ深さ上限", "Max Indentation Depth"), ref _params.MaxDepthMm, 6.0f, 80.0f, 48.0f, "%.0f mm",
                T("どんなに深く食い込んでも、これ以上はえぐれないようにする上限ストッパーです。",
                  "Soft upper limit on maximum indentation depth to prevent extreme caving.")))
            MarkSettingsChanged();

        float clvPct = _params.CleavagePush * 100f;
        if (SliderWithReset("cleavage", T("谷間の押し合い", "Cleavage Push"), ref clvPct, 0f, 130f, 85f, "%.0f %%",
                T("外から押されて左右の胸が寄ったとき、貫通せずに谷間で押し合う強さです。",
                  "Prevents left and right breasts from clipping into each other when pressed together.")))
        {
            _params.CleavagePush = clvPct * 0.01f;
            MarkSettingsChanged();
        }

        if (ImGui.Checkbox(T("法線を再計算する（へこみ境目の影・ツヤ補正）", "Recalculate Normals (Shading & Highlights)") + "###ChkNrm", ref _params.RecalcNormals))
            MarkSettingsChanged();

        ImGui.Spacing();
        if (ImGui.Button(T("すべての調整を標準バランスへ戻す", "Reset All Tuning to Balanced Preset") + "###BtnRstAll"))
            ApplyPresetAndSave(0);

        ImGui.Spacing();
        string diagText = string.IsNullOrEmpty(_poseDiag) ? T("未取得", "N/A") : _poseDiag;
        ImGui.TextDisabled(T($"診断: {diagText}", $"Diag: {diagText}"));
        if (!string.IsNullOrEmpty(_swapper.CbDiag))
            ImGui.TextWrapped($"CB: {_swapper.CbDiag}");
    }

    private void DrawManualSpheresTab()
    {
        if (ImGui.Checkbox(T("衝突判定の玉を3D表示する", "Show 3D Sphere Wireframes") + "###ChkShowSp", ref _showManualSpheres))
            MarkSettingsChanged(recompute: false);
        ImGui.SameLine();
        if (ImGui.Checkbox(T("小窓を閉じたときは玉も自動で隠す", "Auto-Hide Spheres When Window Closed") + "###ChkHideSp", ref _hideSpheresWhenWindowClosed))
            MarkSettingsChanged(recompute: false);
        Tooltip(T("オンにしておくと、撮影前に /bsquish を閉じるだけで3Dの枠線が消えます。",
                  "When enabled, simply closing /bsquish hides all 3D wireframes for clean screenshots."));

        ImGui.Separator();
        DrawManualSphereControls("Sphere1", T("手動玉 1（水色）", "Manual Sphere 1 (Cyan)"), ref _params.Sphere1, 0);
        ImGui.Separator();
        DrawManualSphereControls("Sphere2", T("手動玉 2（ピンク）", "Manual Sphere 2 (Pink)"), ref _params.Sphere2, 1);
    }

    private void DrawManualSphereControls(string id, string label, ref ManualSphereSpec sp, int defaultTarget)
    {
        ImGui.PushID(id);
        if (ImGui.Checkbox(T($"{label} を有効にする", $"Enable {label}") + "###En", ref sp.Enabled)) MarkSettingsChanged();
        if (sp.Enabled)
        {
            string[] tgts = _isEn
                ? ["Left Breast Front", "Right Breast Front", "Chest Center"]
                : ["左胸の正面基準", "右胸の正面基準", "両胸の中央基準"];
            if (ImGui.Combo(T("基準位置", "Anchor") + "###Anc", ref sp.AnchorTarget, tgts, tgts.Length)) MarkSettingsChanged();
            if (ImGui.SliderFloat(T("左右 X", "Left/Right X") + "###X", ref sp.OffsetX, -0.18f, 0.18f, "%.3f m")) MarkSettingsChanged();
            if (ImGui.SliderFloat(T("上下 Y", "Up/Down Y") + "###Y", ref sp.OffsetY, -0.18f, 0.18f, "%.3f m")) MarkSettingsChanged();
            if (ImGui.SliderFloat(T("前後 Z（-で奥へ押す）", "Front/Back Z (- pushes in)") + "###Z", ref sp.OffsetZ, -0.08f, 0.12f, "%.3f m")) MarkSettingsChanged();
            if (ImGui.SliderFloat(T("玉の半径", "Sphere Radius") + "###R", ref sp.Radius, 0.025f, 0.16f, "%.3f m")) MarkSettingsChanged();
            if (ImGui.Button(T("位置リセット", "Reset Position") + "###Rst"))
            {
                sp.AnchorTarget = defaultTarget;
                sp.OffsetX = 0f; sp.OffsetY = 0f; sp.OffsetZ = 0f; sp.Radius = 0.075f;
                MarkSettingsChanged();
            }
        }
        ImGui.PopID();
    }

    private void ApplyPresetAndSave(int presetId)
    {
        _cfg.ApplyPreset(presetId);
        _params.Strength = _cfg.Strength;
        _params.SmoothSigmaMm = _cfg.SmoothSigmaMm;
        _params.BulgeRatio = _cfg.BulgeRatio;
        _params.LegRadiusScale = _cfg.LegRadiusScale;
        _params.LegMarginMm = _cfg.LegMarginMm;
        _params.ArmRadiusScale = _cfg.ArmRadiusScale;
        _params.ArmMarginMm = _cfg.ArmMarginMm;
        _params.HandRadiusScale = _cfg.HandRadiusScale;
        _params.HandMarginMm = _cfg.HandMarginMm;
        _params.MaxDepthMm = _cfg.MaxDepthMm;
        _params.CleavagePush = _cfg.CleavagePush;
        MarkSettingsChanged();
        SaveConfigNow();
    }

    private bool SliderWithReset(
        string id,
        string label,
        ref float val,
        float min,
        float max,
        float defaultVal,
        string fmt,
        string tooltip)
    {
        bool changed = false;
        ImGui.PushID(id);
        ImGui.SetNextItemWidth(240f);
        if (ImGui.SliderFloat($"{label}###sl", ref val, min, max, fmt))
            changed = true;
        Tooltip(tooltip);

        ImGui.SameLine();
        if (ImGui.SmallButton(T("戻", "Rst") + "###rst"))
        {
            val = defaultVal;
            changed = true;
        }
        string defStr = string.Format(fmt.Replace("%.0f", "{0:F0}").Replace("%.1f", "{0:F1}").Replace("%.2f", "{0:F2}").Replace("%%", "%"), defaultVal);
        Tooltip(T($"既定値 ({defStr}) に戻す", $"Reset to default ({defStr})"));
        ImGui.PopID();
        return changed;
    }

    private static void Tooltip(string text)
    {
        if (ImGui.IsItemHovered(ImGuiHoveredFlags.AllowWhenDisabled))
            ImGui.SetTooltip(text);
    }

    public void Dispose()
    {
        if (_configDirty) SaveConfigNow();
        _enableDeform = false;
        _framework.Update -= OnFrameworkUpdate;
        _pi.UiBuilder.Draw -= DrawUi;
        _cmd.RemoveHandler(CommandName);
        _swapper.Dispose();
    }
}
