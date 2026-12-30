using System.Collections.Concurrent;
using System.Numerics;
using System.Runtime.InteropServices;
using Dalamud.Hooking;
using Dalamud.Plugin.Services;
using TerraFX.Interop.DirectX;
using TerraFX.Interop.Windows;
using ClientDevice = FFXIVClientStructs.FFXIV.Client.Graphics.Kernel.Device;

namespace BreastSquish;

/// <summary>
/// DirectX 11 フックによるリアルタイム頂点バッファ差し替え＋2人同一モデル分離。
/// FF14 Dawntrail ではキャラのボーン行列 (BoneTable.Length × 48B、例: 23ボーン = 1104B) が
/// Vertex Shader の SRV t0 として毎フレーム Map/Unmap で渡される。
/// 複数キャラそれぞれの t0 バッファを軽量監視し、対象キャラのボーン変換行列と一致する描画だけ
/// 変形バッファへ差し替えることで、2人とも同じ裸モデル(Brioクローン含む)で並んでも完全に分離する。
/// </summary>
public sealed unsafe class D3D11VertexSwapper : IDisposable
{
    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void IASetVertexBuffersDelegate(
        ID3D11DeviceContext* ctx,
        uint startSlot,
        uint numBuffers,
        ID3D11Buffer** ppVertexBuffers,
        uint* pStrides,
        uint* pOffsets);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void DrawIndexedDelegate(
        ID3D11DeviceContext* ctx,
        uint indexCount,
        uint startIndexLocation,
        int baseVertexLocation);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void DrawIndexedInstancedDelegate(
        ID3D11DeviceContext* ctx,
        uint indexCountPerInstance,
        uint instanceCount,
        uint startIndexLocation,
        int baseVertexLocation,
        uint startInstanceLocation);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate int MapDelegate(
        ID3D11DeviceContext* ctx,
        ID3D11Resource* pResource,
        uint subresource,
        D3D11_MAP mapType,
        uint mapFlags,
        D3D11_MAPPED_SUBRESOURCE* pMappedResource);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void UnmapDelegate(
        ID3D11DeviceContext* ctx,
        ID3D11Resource* pResource,
        uint subresource);

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    private delegate void UpdateSubresourceDelegate(
        ID3D11DeviceContext* ctx,
        ID3D11Resource* pDstResource,
        uint dstSubresource,
        D3D11_BOX* pDstBox,
        void* pSrcData,
        uint srcRowPitch,
        uint srcDepthPitch);

    private readonly IPluginLog _log;
    private Hook<IASetVertexBuffersDelegate>? _iaSetVbHook;
    private Hook<DrawIndexedDelegate>? _drawIndexedHook;
    private Hook<DrawIndexedInstancedDelegate>? _drawIndexedInstHook;
    private Hook<MapDelegate>? _mapHook;
    private Hook<UnmapDelegate>? _unmapHook;
    private Hook<UpdateSubresourceDelegate>? _updateSubHook;

    private ID3D11Device* _device;
    private ID3D11Buffer* _staging64;

    // ターゲットモデルの照合情報
    private readonly object _targetLock = new();
    private bool _hasTarget;
    private uint _targetFullSize;
    private uint _targetS0Size;
    private uint _targetS1Size;
    private HashSet<uint> _targetAllowedStrides = [];
    private int _targetS0Ofs;
    private int _targetS1Ofs;
    private byte[] _sigFull = [];
    private byte[] _sigS0 = [];
    private byte[] _sigS1 = [];

    // 2人同一モデル分離用：各キャラの VS SRV t0 ボーン行列バッファ (48B × ボーン数) を個別に監視
    private sealed class JointBufEntry
    {
        public uint ByteWidth;
        public nint MappedPtr;
        public float[] Data = [];
        public bool Valid;
        public int UpdateCount;
    }

    private volatile bool _isolateTargetActor = true;
    private readonly ConcurrentDictionary<nint, JointBufEntry> _jointBufs = new();

    /// <summary>
    /// 服の複数サブメッシュそれぞれが異なる BoneTable（ボーン数・並び順）を持つため、
    /// サブメッシュごとの 3x4 行列スナップショット配列として保持する。
    /// </summary>
    public sealed class SubMeshJointSpec
    {
        public uint ExpectedByteWidth;      // BoneTable.Length * 48
        public int BoneIdxA;                // 通常 0
        public int BoneIdxB;                // j_mune_l 等
        public float[][] TargetA = [];      // [8][12]
        public float[][] TargetB = [];      // [8][12]
        public float[][][] OthersA = [];    // [otherIdx][8][12]
        public float[][][] OthersB = [];    // [otherIdx][8][12]
    }

    public sealed class JointMatchSnapshot
    {
        public SubMeshJointSpec[] SubMeshes = [];
    }
    private volatile JointMatchSnapshot? _jointSnap;
    private volatile int _lockedVariant = -1; // 0..7 のどの空間/格納順で FF14 が t0 を書いているか自動ロックオン
    private volatile int _isolationHitsEver;

    // 現在の DrawCall にバインドされている対象モデル VB
    private volatile bool _boundHasTargetVb;
    private uint _boundStartSlot;
    private uint _boundNumBuffers;
    private readonly nint[] _boundOrigBufs = new nint[16];
    private readonly uint[] _boundStrides = new uint[16];
    private readonly uint[] _boundOffsets = new uint[16];

    // 捕捉した元の GPU バッファと差し替え用動的バッファ（RenderThread 専用）
    private nint _matchedFull;
    private nint _matchedS0;
    private nint _matchedS1;
    private readonly HashSet<nint> _checkedBuffers = [];

    private ID3D11Buffer* _dynFull;
    private uint _dynFullSize;
    private ID3D11Buffer* _dynS0;
    private uint _dynS0Size;
    private ID3D11Buffer* _dynS1;
    private uint _dynS1Size;

    // MainThread -> RenderThread 変形データ
    private byte[]? _pendingFull;
    private byte[]? _pendingS0;
    private byte[]? _pendingS1;
    private volatile int _dirtyFlag;
    private volatile int _resetFlag;
    private volatile bool _swapEnabled;
    private volatile bool _disposing;

    // 診断用
    private int _swapHitsAccum;
    private int _lastSwapHitsPerSec;
    private int _isolatedSkipsAccum;
    private int _lastIsolatedSkipsPerSec;
    private long _lastStatTick = Environment.TickCount64;
    private string _cbDiag = "";
    private long _lastDiagTick;

    public bool IsHooked => _iaSetVbHook is { IsEnabled: true };
    public bool IsCaptured => _matchedFull != 0 || _matchedS0 != 0;
    public int SwapHitsPerSec => _lastSwapHitsPerSec;
    public int IsolatedSkipsPerSec => _lastIsolatedSkipsPerSec;
    public bool IsIsolationActive => _isolateTargetActor && _isolationHitsEver != 0;
    public string IsolationModeLabel => _lockedVariant switch
    {
        0 => "Model3x4",
        1 => "Model4x3",
        2 => "World3x4",
        3 => "World4x3",
        4 => "CamRel3x4",
        5 => "CamRel4x3",
        6 => "View3x4",
        7 => "View4x3",
        _ => "検出中",
    };
    public string CbDiag => _cbDiag;

    public bool IsolateTargetActor
    {
        get => _isolateTargetActor;
        set => _isolateTargetActor = value;
    }

    public bool SwapEnabled
    {
        get => _swapEnabled;
        set => _swapEnabled = value;
    }

    public string InitError { get; private set; } = "";

    public D3D11VertexSwapper(IGameInteropProvider interop, IPluginLog log)
    {
        _log = log;
        try
        {
            var dev = ClientDevice.Instance();
            if (dev == null)
            {
                InitError = "Client.Graphics.Kernel.Device.Instance() が null";
                return;
            }

            ID3D11Device* d3dDev = null;
            ID3D11DeviceContext* d3dCtx = null;

            if (dev->SwapChain != null && dev->SwapChain->DXGISwapChain != null)
            {
                var sc = (IDXGISwapChain*)dev->SwapChain->DXGISwapChain;
                Guid iidDevice = new("db6f6ddb-ac77-4e88-8253-819df9bbf140");
                void* pDev = null;
                if (sc->GetDevice(&iidDevice, &pDev).SUCCEEDED && pDev != null)
                {
                    d3dDev = (ID3D11Device*)pDev;
                    d3dDev->GetImmediateContext(&d3dCtx);
                }
            }

            if (d3dDev == null && dev->D3D11Forwarder != null)
            {
                d3dDev = (ID3D11Device*)dev->D3D11Forwarder;
                d3dDev->AddRef();
                d3dDev->GetImmediateContext(&d3dCtx);
            }

            _device = d3dDev;
            if (_device == null || d3dCtx == null)
            {
                InitError = $"D3D11 取得失敗 (dev=0x{(nint)_device:X}, ctx=0x{(nint)d3dCtx:X})";
                if (d3dCtx != null) d3dCtx->Release();
                return;
            }

            try
            {
                var sd = new D3D11_BUFFER_DESC
                {
                    ByteWidth = 64,
                    Usage = D3D11_USAGE.D3D11_USAGE_STAGING,
                    BindFlags = 0,
                    CPUAccessFlags = (uint)D3D11_CPU_ACCESS_FLAG.D3D11_CPU_ACCESS_READ,
                };
                ID3D11Buffer* stg = null;
                if (_device->CreateBuffer(&sd, null, &stg).SUCCEEDED)
                    _staging64 = stg;

                _iaSetVbHook = interop.HookFromAddress<IASetVertexBuffersDelegate>((nint)d3dCtx->lpVtbl[18], OnIASetVertexBuffers);
                _iaSetVbHook.Enable();

                _drawIndexedHook = interop.HookFromAddress<DrawIndexedDelegate>((nint)d3dCtx->lpVtbl[12], OnDrawIndexed);
                _drawIndexedHook.Enable();

                _drawIndexedInstHook = interop.HookFromAddress<DrawIndexedInstancedDelegate>((nint)d3dCtx->lpVtbl[20], OnDrawIndexedInstanced);
                _drawIndexedInstHook.Enable();

                _mapHook = interop.HookFromAddress<MapDelegate>((nint)d3dCtx->lpVtbl[14], OnMap);
                _mapHook.Enable();

                _unmapHook = interop.HookFromAddress<UnmapDelegate>((nint)d3dCtx->lpVtbl[15], OnUnmap);
                _unmapHook.Enable();

                _updateSubHook = interop.HookFromAddress<UpdateSubresourceDelegate>((nint)d3dCtx->lpVtbl[48], OnUpdateSubresource);
                _updateSubHook.Enable();
            }
            finally
            {
                d3dCtx->Release();
            }
        }
        catch (Exception ex)
        {
            InitError = $"フック初期化例外: {ex.Message}";
            _log.Error(ex, "D3D11VertexSwapper init failed");
        }
    }

    /// <summary>対象キャラ＆他キャラのボーン行列スナップショットを更新する（t0 ボーン行列バッファ照合用）。</summary>
    public void UpdateJointMatchSnapshot(JointMatchSnapshot snap)
    {
        _jointSnap = snap;
    }

    public static float[][] BuildMatrixVariants(in Matrix4x4 skin, in Matrix4x4 world, Vector3 camPos, in Matrix4x4 viewMat)
    {
        Matrix4x4 worldCamRel = world;
        worldCamRel.Translation -= camPos;

        Matrix4x4 m0 = skin;
        Matrix4x4 m1 = skin * world;
        Matrix4x4 m2 = skin * worldCamRel;
        Matrix4x4 m3 = m1 * viewMat;

        return
        [
            PackRowMajor3x4(m0), PackColMajor4x3(m0),
            PackRowMajor3x4(m1), PackColMajor4x3(m1),
            PackRowMajor3x4(m2), PackColMajor4x3(m2),
            PackRowMajor3x4(m3), PackColMajor4x3(m3),
        ];
    }

    // HLSL float3x4 (3行4列: 各行に X/Y/Z 出力係数が並ぶ。FF14 標準)
    private static float[] PackRowMajor3x4(in Matrix4x4 m) =>
    [
        m.M11, m.M21, m.M31, m.M41,
        m.M12, m.M22, m.M32, m.M42,
        m.M13, m.M23, m.M33, m.M43,
    ];

    // 転置なし 4x3（行優先そのまま）
    private static float[] PackColMajor4x3(in Matrix4x4 m) =>
    [
        m.M11, m.M12, m.M13, m.M21,
        m.M22, m.M23, m.M31, m.M32,
        m.M33, m.M41, m.M42, m.M43,
    ];

    public void SetTargetModel(MdlData mdl, MdlData.MeshInfo mesh)
    {
        lock (_targetLock)
        {
            _targetFullSize = (uint)mdl.Lod0Vb.Length;
            _targetAllowedStrides = [];
            foreach (var lm in mdl.Lod0Meshes)
            {
                if (lm.VbStride[0] > 0) _targetAllowedStrides.Add((uint)lm.VbStride[0]);
                if (lm.StreamCount > 1 && lm.VbStride[1] > 0) _targetAllowedStrides.Add((uint)lm.VbStride[1]);
            }
            _targetS0Ofs = mesh.VbOfs[0];
            _targetS1Ofs = mesh.StreamCount > 1 ? mesh.VbOfs[1] : 0;
            _targetS0Size = (uint)(mesh.VCount * mesh.VbStride[0]);
            _targetS1Size = mesh.StreamCount > 1 ? (uint)(mesh.VCount * mesh.VbStride[1]) : 0;

            _sigFull = ExtractSig(mdl.Lod0Vb, 0);
            _sigS0 = ExtractSig(mdl.Lod0Vb, _targetS0Ofs);
            _sigS1 = _targetS1Size > 0 ? ExtractSig(mdl.Lod0Vb, _targetS1Ofs) : [];

            _pendingFull = null;
            _pendingS0 = null;
            _pendingS1 = null;
            _hasTarget = true;
            _jointBufs.Clear();
            _lockedVariant = -1;
            _isolationHitsEver = 0;
            _cbDiag = "";
            Interlocked.Exchange(ref _resetFlag, 1);
            Interlocked.Exchange(ref _dirtyFlag, 0);
        }
    }

    public void ClearTarget()
    {
        lock (_targetLock)
        {
            _hasTarget = false;
            _swapEnabled = false;
            _boundHasTargetVb = false;
            _jointBufs.Clear();
            _lockedVariant = -1;
            _isolationHitsEver = 0;
            Interlocked.Exchange(ref _resetFlag, 1);
        }
    }

    public void PublishDeformedVb(byte[] fullVb)
    {
        if (!_hasTarget) return;
        byte[]? s0 = null;
        byte[]? s1 = null;
        if (_matchedS0 != 0 && _targetS0Size > 0 && _targetS0Ofs + _targetS0Size <= fullVb.Length)
        {
            s0 = new byte[_targetS0Size];
            Buffer.BlockCopy(fullVb, _targetS0Ofs, s0, 0, (int)_targetS0Size);
        }
        if (_matchedS1 != 0 && _targetS1Size > 0 && _targetS1Ofs + _targetS1Size <= fullVb.Length)
        {
            s1 = new byte[_targetS1Size];
            Buffer.BlockCopy(fullVb, _targetS1Ofs, s1, 0, (int)_targetS1Size);
        }

        lock (_targetLock)
        {
            _pendingFull = fullVb;
            _pendingS0 = s0;
            _pendingS1 = s1;
            Interlocked.Exchange(ref _dirtyFlag, 1);
        }
    }

    private static byte[] ExtractSig(byte[] src, int ofs)
    {
        if (ofs < 0 || ofs + 64 > src.Length) return [];
        var sig = new byte[64];
        Buffer.BlockCopy(src, ofs, sig, 0, 64);
        return sig;
    }

    // ==================== 監視中の全キャラ t0 ボーン行列バッファをゼロ負荷キャッシュ ====================

    private int OnMap(
        ID3D11DeviceContext* ctx,
        ID3D11Resource* pResource,
        uint subresource,
        D3D11_MAP mapType,
        uint mapFlags,
        D3D11_MAPPED_SUBRESOURCE* pMappedResource)
    {
        int hr = _mapHook!.Original(ctx, pResource, subresource, mapType, mapFlags, pMappedResource);
        if (!_disposing && hr >= 0 && pResource != null && pMappedResource != null &&
            _jointBufs.TryGetValue((nint)pResource, out var entry))
        {
            entry.MappedPtr = (nint)pMappedResource->pData;
        }
        return hr;
    }

    private void OnUnmap(ID3D11DeviceContext* ctx, ID3D11Resource* pResource, uint subresource)
    {
        if (!_disposing && pResource != null &&
            _jointBufs.TryGetValue((nint)pResource, out var entry) &&
            entry.MappedPtr != 0)
        {
            int nFloats = (int)(entry.ByteWidth / 4);
            if (nFloats > 0 && nFloats <= 4096)
            {
                if (entry.Data.Length != nFloats) entry.Data = new float[nFloats];
                fixed (float* dst = entry.Data)
                    Buffer.MemoryCopy((void*)entry.MappedPtr, dst, entry.ByteWidth, entry.ByteWidth);
                entry.Valid = true;
                entry.UpdateCount++;
            }
            entry.MappedPtr = 0;
        }
        _unmapHook!.Original(ctx, pResource, subresource);
    }

    private void OnUpdateSubresource(
        ID3D11DeviceContext* ctx,
        ID3D11Resource* pDstResource,
        uint dstSubresource,
        D3D11_BOX* pDstBox,
        void* pSrcData,
        uint srcRowPitch,
        uint srcDepthPitch)
    {
        if (!_disposing && pDstResource != null && pSrcData != null && pDstBox == null &&
            _jointBufs.TryGetValue((nint)pDstResource, out var entry))
        {
            int nFloats = (int)(entry.ByteWidth / 4);
            if (nFloats > 0 && nFloats <= 4096)
            {
                if (entry.Data.Length != nFloats) entry.Data = new float[nFloats];
                fixed (float* dst = entry.Data)
                    Buffer.MemoryCopy(pSrcData, dst, entry.ByteWidth, entry.ByteWidth);
                entry.Valid = true;
                entry.UpdateCount++;
            }
        }
        _updateSubHook!.Original(ctx, pDstResource, dstSubresource, pDstBox, pSrcData, srcRowPitch, srcDepthPitch);
    }

    // ==================== 頂点バッファ捕捉＆描画時ボーン行列照合 ====================

    private void OnIASetVertexBuffers(
        ID3D11DeviceContext* ctx,
        uint startSlot,
        uint numBuffers,
        ID3D11Buffer** ppVertexBuffers,
        uint* pStrides,
        uint* pOffsets)
    {
        if (_disposing || !_hasTarget || ppVertexBuffers == null || numBuffers == 0 || numBuffers > 16)
        {
            _iaSetVbHook!.Original(ctx, startSlot, numBuffers, ppVertexBuffers, pStrides, pOffsets);
            return;
        }

        bool isImmediate = ctx->GetType() == D3D11_DEVICE_CONTEXT_TYPE.D3D11_DEVICE_CONTEXT_IMMEDIATE;

        if (isImmediate && Interlocked.Exchange(ref _resetFlag, 0) == 1)
        {
            _matchedFull = 0;
            _matchedS0 = 0;
            _matchedS1 = 0;
            _boundHasTargetVb = false;
            _checkedBuffers.Clear();
        }

        long now = Environment.TickCount64;
        if (now - _lastStatTick >= 1000)
        {
            _lastSwapHitsPerSec = _swapHitsAccum;
            _lastIsolatedSkipsPerSec = _isolatedSkipsAccum;
            _swapHitsAccum = 0;
            _isolatedSkipsAccum = 0;
            _lastStatTick = now;
        }

        if (isImmediate && _matchedFull == 0 && (_matchedS0 == 0 || (_targetS1Size > 0 && _matchedS1 == 0)))
        {
            for (uint i = 0; i < numBuffers; i++)
            {
                var buf = ppVertexBuffers[i];
                if (buf == null) continue;
                nint ptr = (nint)buf;
                if (_checkedBuffers.Contains(ptr)) continue;

                uint st = pStrides != null ? pStrides[i] : 0;
                if (!_targetAllowedStrides.Contains(st))
                    continue;

                D3D11_BUFFER_DESC desc;
                buf->GetDesc(&desc);

                bool sizeMatchesFull = _targetFullSize > 0 && desc.ByteWidth >= _targetFullSize && desc.ByteWidth <= _targetFullSize + 256;
                bool sizeMatchesS0 = _targetS0Size > 0 && desc.ByteWidth >= _targetS0Size && desc.ByteWidth <= _targetS0Size + 64;
                bool sizeMatchesS1 = _targetS1Size > 0 && desc.ByteWidth >= _targetS1Size && desc.ByteWidth <= _targetS1Size + 64;
                uint ofs = pOffsets != null ? pOffsets[i] : 0;

                if (sizeMatchesFull || sizeMatchesS0 || sizeMatchesS1)
                {
                    if (sizeMatchesFull && MatchesHead64(ctx, buf, 0, _sigFull))
                        _matchedFull = ptr;
                    else if (sizeMatchesS0 && MatchesHead64(ctx, buf, ofs, _sigS0))
                        _matchedS0 = ptr;
                    else if (sizeMatchesS1 && MatchesHead64(ctx, buf, ofs, _sigS1))
                        _matchedS1 = ptr;
                }
                _checkedBuffers.Add(ptr);
            }
        }

        bool anyMatch = false;
        if (_matchedFull != 0 || _matchedS0 != 0)
        {
            for (uint i = 0; i < numBuffers; i++)
            {
                nint p = (nint)ppVertexBuffers[i];
                if (p != 0 && (p == _matchedFull || p == _matchedS0 || p == _matchedS1))
                {
                    anyMatch = true;
                    break;
                }
            }
        }

        if (isImmediate)
        {
            if (anyMatch)
            {
                _boundHasTargetVb = true;
                _boundStartSlot = startSlot;
                _boundNumBuffers = numBuffers;
                for (uint i = 0; i < numBuffers; i++)
                {
                    _boundOrigBufs[i] = (nint)ppVertexBuffers[i];
                    _boundStrides[i] = pStrides != null ? pStrides[i] : 0;
                    _boundOffsets[i] = pOffsets != null ? pOffsets[i] : 0;
                }

                if (_swapEnabled && Interlocked.Exchange(ref _dirtyFlag, 0) == 1)
                {
                    byte[]? pf, ps0, ps1;
                    lock (_targetLock)
                    {
                        pf = _pendingFull;
                        ps0 = _pendingS0;
                        ps1 = _pendingS1;
                    }
                    if (_matchedFull != 0 && pf != null)
                        UploadDynamic(ctx, ref _dynFull, ref _dynFullSize, pf);
                    if (_matchedS0 != 0 && ps0 != null)
                        UploadDynamic(ctx, ref _dynS0, ref _dynS0Size, ps0);
                    if (_matchedS1 != 0 && ps1 != null)
                        UploadDynamic(ctx, ref _dynS1, ref _dynS1Size, ps1);
                }
            }
            else if (startSlot == 0)
            {
                _boundHasTargetVb = false;
            }
        }

        _iaSetVbHook!.Original(ctx, startSlot, numBuffers, ppVertexBuffers, pStrides, pOffsets);
    }

    private void OnDrawIndexed(ID3D11DeviceContext* ctx, uint indexCount, uint startIndexLocation, int baseVertexLocation)
    {
        if (_disposing || !_swapEnabled || !_boundHasTargetVb ||
            ctx->GetType() != D3D11_DEVICE_CONTEXT_TYPE.D3D11_DEVICE_CONTEXT_IMMEDIATE)
        {
            _drawIndexedHook!.Original(ctx, indexCount, startIndexLocation, baseVertexLocation);
            return;
        }

        if (!ShouldSwapCurrentDraw(ctx))
        {
            _drawIndexedHook!.Original(ctx, indexCount, startIndexLocation, baseVertexLocation);
            return;
        }

        uint nb = _boundNumBuffers;
        if (nb > 0 && nb <= 16)
        {
            ID3D11Buffer** origBufs = stackalloc ID3D11Buffer*[(int)nb];
            ID3D11Buffer** swapBufs = stackalloc ID3D11Buffer*[(int)nb];
            uint* strides = stackalloc uint[(int)nb];
            uint* offsets = stackalloc uint[(int)nb];
            for (uint i = 0; i < nb; i++)
            {
                origBufs[i] = (ID3D11Buffer*)_boundOrigBufs[i];
                strides[i] = _boundStrides[i];
                offsets[i] = _boundOffsets[i];
            }

            if (BuildSwappedBuffers(origBufs, nb, swapBufs))
            {
                _iaSetVbHook!.Original(ctx, _boundStartSlot, nb, swapBufs, strides, offsets);
                _swapHitsAccum++;
                _drawIndexedHook!.Original(ctx, indexCount, startIndexLocation, baseVertexLocation);
                _iaSetVbHook!.Original(ctx, _boundStartSlot, nb, origBufs, strides, offsets);
                return;
            }
        }

        _drawIndexedHook!.Original(ctx, indexCount, startIndexLocation, baseVertexLocation);
    }

    private void OnDrawIndexedInstanced(
        ID3D11DeviceContext* ctx,
        uint indexCountPerInstance,
        uint instanceCount,
        uint startIndexLocation,
        int baseVertexLocation,
        uint startInstanceLocation)
    {
        if (_disposing || !_swapEnabled || !_boundHasTargetVb ||
            ctx->GetType() != D3D11_DEVICE_CONTEXT_TYPE.D3D11_DEVICE_CONTEXT_IMMEDIATE)
        {
            _drawIndexedInstHook!.Original(ctx, indexCountPerInstance, instanceCount, startIndexLocation, baseVertexLocation, startInstanceLocation);
            return;
        }

        if (!ShouldSwapCurrentDraw(ctx))
        {
            _drawIndexedInstHook!.Original(ctx, indexCountPerInstance, instanceCount, startIndexLocation, baseVertexLocation, startInstanceLocation);
            return;
        }

        uint nb = _boundNumBuffers;
        if (nb > 0 && nb <= 16)
        {
            ID3D11Buffer** origBufs = stackalloc ID3D11Buffer*[(int)nb];
            ID3D11Buffer** swapBufs = stackalloc ID3D11Buffer*[(int)nb];
            uint* strides = stackalloc uint[(int)nb];
            uint* offsets = stackalloc uint[(int)nb];
            for (uint i = 0; i < nb; i++)
            {
                origBufs[i] = (ID3D11Buffer*)_boundOrigBufs[i];
                strides[i] = _boundStrides[i];
                offsets[i] = _boundOffsets[i];
            }

            if (BuildSwappedBuffers(origBufs, nb, swapBufs))
            {
                _iaSetVbHook!.Original(ctx, _boundStartSlot, nb, swapBufs, strides, offsets);
                _swapHitsAccum++;
                _drawIndexedInstHook!.Original(ctx, indexCountPerInstance, instanceCount, startIndexLocation, baseVertexLocation, startInstanceLocation);
                _iaSetVbHook!.Original(ctx, _boundStartSlot, nb, origBufs, strides, offsets);
                return;
            }
        }

        _drawIndexedInstHook!.Original(ctx, indexCountPerInstance, instanceCount, startIndexLocation, baseVertexLocation, startInstanceLocation);
    }

    private bool ShouldSwapCurrentDraw(ID3D11DeviceContext* ctx)
    {
        if (!_isolateTargetActor) return true;

        // 1) 今まさにバインドされている VS SRV t0（ボーン行列バッファ: 48B × ボーン数）のリソースを取得
        ID3D11ShaderResourceView* srv0 = null;
        ctx->VSGetShaderResources(0, 1, &srv0);
        if (srv0 == null) return true;

        ID3D11Resource* res0 = null;
        srv0->GetResource(&res0);
        srv0->Release();
        if (res0 == null) return true;

        nint resPtr = (nint)res0;
        if (!_jointBufs.TryGetValue(resPtr, out var entry))
        {
            D3D11_RESOURCE_DIMENSION dim;
            res0->GetType(&dim);
            if (dim == D3D11_RESOURCE_DIMENSION.D3D11_RESOURCE_DIMENSION_BUFFER)
            {
                D3D11_BUFFER_DESC bd;
                ((ID3D11Buffer*)res0)->GetDesc(&bd);
                if (bd.ByteWidth >= 48 && bd.ByteWidth <= 16384 && (bd.ByteWidth % 48) == 0 && _jointBufs.Count < 32)
                {
                    entry = new JointBufEntry { ByteWidth = bd.ByteWidth };
                    _jointBufs.TryAdd(resPtr, entry);
                }
            }
        }
        res0->Release();

        if (entry == null || !entry.Valid) return true;

        var snap = _jointSnap;
        if (snap == null || snap.SubMeshes.Length == 0) return true;

        var data = entry.Data;
        uint bw = entry.ByteWidth;

        // 今の DrawCall のボーン行列バッファサイズ (bw) に一致するサブメッシュ仕様群だけを対象に照合！
        // （服は肌=23ボーン(1104B)、ブラ=8ボーン(384B)のようにサブメッシュごとに BoneTable が異なるため）
        bool anyMatchedSize = false;
        float bestErrT = float.MaxValue;
        float bestErrO = float.MaxValue;
        int bestVariant = _lockedVariant;

        if (bestVariant >= 0)
        {
            for (int si = 0; si < snap.SubMeshes.Length; si++)
            {
                var sm = snap.SubMeshes[si];
                if (sm.ExpectedByteWidth != bw) continue;
                int ofsA = sm.BoneIdxA * 12;
                int ofsB = sm.BoneIdxB * 12;
                if (ofsA + 12 > data.Length) continue;
                anyMatchedSize = true;
                bool hasB = ofsB >= 0 && ofsB + 12 <= data.Length;

                float et = ComputeBoneErr(data, ofsA, sm.TargetA[bestVariant])
                         + (hasB ? ComputeBoneErr(data, ofsB, sm.TargetB[bestVariant]) : 0f);
                if (et < bestErrT) bestErrT = et;

                for (int k = 0; k < sm.OthersA.Length; k++)
                {
                    float eo = ComputeBoneErr(data, ofsA, sm.OthersA[k][bestVariant])
                             + (hasB ? ComputeBoneErr(data, ofsB, sm.OthersB[k][bestVariant]) : 0f);
                    if (eo < bestErrO) bestErrO = eo;
                }
            }

            if (anyMatchedSize)
            {
                if (bestErrO + 0.05f < bestErrT || (bestErrT > 0.35f && bestErrO < 100f))
                {
                    _isolatedSkipsAccum++;
                    return false;
                }
                if (bestErrT < 0.35f)
                {
                    _isolationHitsEver = 1;
                    return true;
                }
                // 外れたら再ロックオンへ
                _lockedVariant = -1;
            }
            else
            {
                // 胸ボーンを持たない別サブメッシュ（袖・リボン等）が来た場合は安全通し
                return true;
            }
        }

        // 未ロック時：8通りの行列格納形式から一致する形式を全サブメッシュ横断で自動ロックオン！
        int foundV = -1;
        float foundErr = 0.25f;
        bool foundIsOther = false;
        for (int v = 0; v < 8; v++)
        {
            for (int si = 0; si < snap.SubMeshes.Length; si++)
            {
                var sm = snap.SubMeshes[si];
                if (sm.ExpectedByteWidth != bw) continue;
                int ofsA = sm.BoneIdxA * 12;
                int ofsB = sm.BoneIdxB * 12;
                if (ofsA + 12 > data.Length) continue;
                bool hasB = ofsB >= 0 && ofsB + 12 <= data.Length;

                float et = ComputeBoneErr(data, ofsA, sm.TargetA[v])
                         + (hasB ? ComputeBoneErr(data, ofsB, sm.TargetB[v]) : 0f);
                if (et < foundErr)
                {
                    foundErr = et;
                    foundV = v;
                    foundIsOther = false;
                }
                for (int k = 0; k < sm.OthersA.Length; k++)
                {
                    float eo = ComputeBoneErr(data, ofsA, sm.OthersA[k][v])
                             + (hasB ? ComputeBoneErr(data, ofsB, sm.OthersB[k][v]) : 0f);
                    if (eo < foundErr && eo + 0.05f < et)
                    {
                        foundErr = eo;
                        foundV = v;
                        foundIsOther = true;
                    }
                }
            }
        }

        if (foundV >= 0)
        {
            _lockedVariant = foundV;
            _isolationHitsEver = 1;
            if (foundIsOther)
            {
                _isolatedSkipsAccum++;
                return false;
            }
            return true;
        }

        // 診断用（未ロック時のみ 1 秒に 1 回）
        long now = Environment.TickCount64;
        if (_isolationHitsEver == 0 && now - _lastDiagTick >= 1000)
        {
            _lastDiagTick = now;
            _cbDiag = $"t0bufs={_jointBufs.Count} (cur={bw}B, subSpecs={snap.SubMeshes.Length}) | t0[0]=({data[0]:F2},{data[1]:F2},{data[2]:F2},{data[3]:F2})";
        }

        return true; // 未ロック時は安全通し
    }

    private static float ComputeBoneErr(float[] data, int ofs, float[] expected12)
    {
        float sum = 0f;
        for (int i = 0; i < 12; i++)
            sum += MathF.Abs(data[ofs + i] - expected12[i]);
        return sum * (1f / 12f);
    }

    private bool BuildSwappedBuffers(ID3D11Buffer** src, uint numBuffers, ID3D11Buffer** dst)
    {
        bool swapped = false;
        for (uint i = 0; i < numBuffers; i++)
        {
            var orig = src[i];
            nint p = (nint)orig;
            if (p == _matchedFull && _dynFull != null) { dst[i] = _dynFull; swapped = true; }
            else if (p == _matchedS0 && _dynS0 != null) { dst[i] = _dynS0; swapped = true; }
            else if (p == _matchedS1 && _dynS1 != null) { dst[i] = _dynS1; swapped = true; }
            else { dst[i] = orig; }
        }
        return swapped;
    }

    private bool MatchesHead64(ID3D11DeviceContext* ctx, ID3D11Buffer* src, uint srcOffset, byte[] expected)
    {
        if (_staging64 == null || expected.Length < 64) return false;
        var box = new D3D11_BOX { left = srcOffset, top = 0, front = 0, right = srcOffset + 64, bottom = 1, back = 1 };
        ctx->CopySubresourceRegion((ID3D11Resource*)_staging64, 0, 0, 0, 0, (ID3D11Resource*)src, 0, &box);

        D3D11_MAPPED_SUBRESOURCE mapped;
        if (ctx->Map((ID3D11Resource*)_staging64, 0, D3D11_MAP.D3D11_MAP_READ, 0, &mapped).FAILED)
            return false;

        try
        {
            var span = new ReadOnlySpan<byte>(mapped.pData, 64);
            return span.SequenceEqual(expected.AsSpan(0, 64));
        }
        finally
        {
            ctx->Unmap((ID3D11Resource*)_staging64, 0);
        }
    }

    private void UploadDynamic(ID3D11DeviceContext* ctx, ref ID3D11Buffer* dynBuf, ref uint dynSize, byte[] data)
    {
        if (_device == null || data.Length == 0) return;
        uint need = (uint)data.Length;
        if (dynBuf == null || dynSize != need)
        {
            if (dynBuf != null) { dynBuf->Release(); dynBuf = null; }
            var desc = new D3D11_BUFFER_DESC
            {
                ByteWidth = need,
                Usage = D3D11_USAGE.D3D11_USAGE_DYNAMIC,
                BindFlags = (uint)D3D11_BIND_FLAG.D3D11_BIND_VERTEX_BUFFER,
                CPUAccessFlags = (uint)D3D11_CPU_ACCESS_FLAG.D3D11_CPU_ACCESS_WRITE,
            };
            ID3D11Buffer* nb = null;
            if (_device->CreateBuffer(&desc, null, &nb).FAILED) return;
            dynBuf = nb;
            dynSize = need;
        }

        D3D11_MAPPED_SUBRESOURCE mapped;
        if (ctx->Map((ID3D11Resource*)dynBuf, 0, D3D11_MAP.D3D11_MAP_WRITE_DISCARD, 0, &mapped).SUCCEEDED)
        {
            fixed (byte* src = data) Buffer.MemoryCopy(src, mapped.pData, need, need);
            ctx->Unmap((ID3D11Resource*)dynBuf, 0);
        }
    }

    public void Dispose()
    {
        _disposing = true;
        _swapEnabled = false;
        _updateSubHook?.Dispose(); _updateSubHook = null;
        _unmapHook?.Dispose(); _unmapHook = null;
        _mapHook?.Dispose(); _mapHook = null;
        _drawIndexedInstHook?.Dispose(); _drawIndexedInstHook = null;
        _drawIndexedHook?.Dispose(); _drawIndexedHook = null;
        _iaSetVbHook?.Dispose(); _iaSetVbHook = null;

        if (_dynFull != null) { _dynFull->Release(); _dynFull = null; }
        if (_dynS0 != null) { _dynS0->Release(); _dynS0 = null; }
        if (_dynS1 != null) { _dynS1->Release(); _dynS1 = null; }
        if (_staging64 != null) { _staging64->Release(); _staging64 = null; }
        if (_device != null) { _device->Release(); _device = null; }
    }
}
