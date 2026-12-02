using System;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Threading;
using TuneLab.Configs;
using TuneLab.Foundation;

namespace TuneLab.Audio;

// DAW Bridge 服务端：通过命名共享内存 + 双 Event 响应 TuneLabBridge.vst3 的音频与走带同步请求。
// 仅 Windows 生效（其他平台静默跳过），协议布局与 daw-bridge/protocol/daw_bridge_protocol.h 完全一致。
internal static unsafe class DawBridgeServer
{
    const string ShmName = @"Local\TuneLabDawBridge_Shm_v1";
    const string MutexName = @"Local\TuneLabDawBridge_Mutex_v1";
    const string ReqEventName = @"Local\TuneLabDawBridge_ReqEvent_v1";
    const string AckEventName = @"Local\TuneLabDawBridge_AckEvent_v1";

    const uint ProtocolMagic = 0x544C4244u; // 'TLBD'
    const uint ProtocolVersion = 1u;
    const int MaxFrames = 8192;

    const uint ReqPlaying = 1u << 0;
    const uint ReqOffline = 1u << 1;
    const uint ReqFreeRun = 1u << 2;
    const uint ReqMuteLocal = 1u << 3;
    const uint ReqHasTime = 1u << 4;

    const uint RespOk = 1u << 0;
    const uint RespTlPlaying = 1u << 1;

    [StructLayout(LayoutKind.Explicit, Size = 96 + MaxFrames * 4 * 2)]
    struct SharedBridgeBlock
    {
        [FieldOffset(0)] public uint Magic;
        [FieldOffset(4)] public uint Version;
        [FieldOffset(8)] public uint ServerPid;
        [FieldOffset(12)] public uint ServerActive;
        [FieldOffset(16)] public long ServerHeartbeatMs;
        [FieldOffset(24)] public int ServerSampleRate;
        [FieldOffset(28)] public int Reserved0;

        [FieldOffset(32)] public uint ReqSeq;
        [FieldOffset(36)] public uint ReqFlags;
        [FieldOffset(40)] public int ReqSampleRate;
        [FieldOffset(44)] public uint ReqNumFrames;
        [FieldOffset(48)] public double ReqTimeSec;
        [FieldOffset(56)] public double ReqTempoBpm;

        [FieldOffset(64)] public uint AckSeq;
        [FieldOffset(68)] public uint RespFlags;
        [FieldOffset(72)] public uint RespFrames;
        [FieldOffset(76)] public uint Reserved1;
        [FieldOffset(80)] public double RespProjectTimeSec;
        [FieldOffset(88)] public double RespProjectEndSec;

        [FieldOffset(96)] public fixed float Left[MaxFrames];
        [FieldOffset(96 + MaxFrames * 4)] public fixed float Right[MaxFrames];
    }

    static readonly object sLifecycleLock = new();
    static SynchronizationContext? sUiContext;
    static bool sInitialized;
    static bool sRunning;
    static Thread? sWorkerThread;
    static IntPtr sStopEvent;
    static IntPtr sShmHandle;
    static IntPtr sMutexHandle;
    static IntPtr sReqEventHandle;
    static IntPtr sAckEventHandle;
    static SharedBridgeBlock* sBlock;

    public static void Init(SynchronizationContext? uiContext = null)
    {
        if (!OperatingSystem.IsWindows())
            return;

        lock (sLifecycleLock)
        {
            if (sInitialized)
                return;
            sInitialized = true;
            sUiContext = uiContext;
            Settings.DawBridgeEnabled.Modified.Subscribe(ApplySetting);
            AppDomain.CurrentDomain.ProcessExit += (_, _) => Destroy();
        }

        ApplySetting();
    }

    public static void Destroy()
    {
        if (!OperatingSystem.IsWindows())
            return;

        lock (sLifecycleLock)
        {
            if (sInitialized)
            {
                Settings.DawBridgeEnabled.Modified.Unsubscribe(ApplySetting);
                sInitialized = false;
            }
        }
        Stop();
    }

    static void ApplySetting()
    {
        if (Settings.DawBridgeEnabled.Value)
            Start();
        else
            Stop();
    }

    public static void Start()
    {
        if (!OperatingSystem.IsWindows())
            return;

        lock (sLifecycleLock)
        {
            if (sRunning)
                return;

            uint size = (uint)sizeof(SharedBridgeBlock);
            IntPtr shm = CreateFileMappingW(new IntPtr(-1), IntPtr.Zero, PAGE_READWRITE, 0, size, ShmName);
            if (shm == IntPtr.Zero)
            {
                Log.Error("DAW Bridge: CreateFileMappingW failed, err=" + Marshal.GetLastWin32Error());
                return;
            }

            IntPtr view = MapViewOfFile(shm, FILE_MAP_ALL_ACCESS, 0, 0, (UIntPtr)size);
            if (view == IntPtr.Zero)
            {
                CloseHandle(shm);
                Log.Error("DAW Bridge: MapViewOfFile failed, err=" + Marshal.GetLastWin32Error());
                return;
            }

            IntPtr mtx = CreateMutexW(IntPtr.Zero, false, MutexName);
            IntPtr reqEv = CreateEventW(IntPtr.Zero, false, false, ReqEventName);
            IntPtr ackEv = CreateEventW(IntPtr.Zero, false, false, AckEventName);
            IntPtr stopEv = CreateEventW(IntPtr.Zero, true, false, null);

            if (mtx == IntPtr.Zero || reqEv == IntPtr.Zero || ackEv == IntPtr.Zero || stopEv == IntPtr.Zero)
            {
                if (mtx != IntPtr.Zero) CloseHandle(mtx);
                if (reqEv != IntPtr.Zero) CloseHandle(reqEv);
                if (ackEv != IntPtr.Zero) CloseHandle(ackEv);
                if (stopEv != IntPtr.Zero) CloseHandle(stopEv);
                UnmapViewOfFile(view);
                CloseHandle(shm);
                Log.Error("DAW Bridge: failed to create sync primitives, err=" + Marshal.GetLastWin32Error());
                return;
            }

            sShmHandle = shm;
            sBlock = (SharedBridgeBlock*)view;
            sMutexHandle = mtx;
            sReqEventHandle = reqEv;
            sAckEventHandle = ackEv;
            sStopEvent = stopEv;

            // 初始化共享内存头
            sBlock->Magic = ProtocolMagic;
            sBlock->Version = ProtocolVersion;
            sBlock->ServerPid = (uint)Environment.ProcessId;
            sBlock->ServerSampleRate = AudioEngine.SampleRate.Value;
            sBlock->ServerHeartbeatMs = Environment.TickCount64;
            sBlock->AckSeq = sBlock->ReqSeq;
            Thread.MemoryBarrier();
            sBlock->ServerActive = 1;
            Thread.MemoryBarrier();

            sRunning = true;
            sWorkerThread = new Thread(WorkerLoop)
            {
                Name = "TuneLab-DawBridge",
                IsBackground = true,
                Priority = ThreadPriority.Highest,
            };
            sWorkerThread.Start();
            Log.Info("DAW Bridge server started");
        }
    }

    public static void Stop()
    {
        Thread? threadToJoin;
        lock (sLifecycleLock)
        {
            if (!sRunning)
                return;
            sRunning = false;

            if (sBlock != null)
            {
                sBlock->ServerActive = 0;
                sBlock->ServerPid = 0;
                Thread.MemoryBarrier();
            }
            if (sStopEvent != IntPtr.Zero)
                SetEvent(sStopEvent);

            threadToJoin = sWorkerThread;
            sWorkerThread = null;
        }

        if (threadToJoin != null && threadToJoin != Thread.CurrentThread)
        {
            threadToJoin.Join(1000);
        }

        lock (sLifecycleLock)
        {
            AudioEngine.IsLocalOutputMutedByDawBridge = false;

            if (sBlock != null)
            {
                UnmapViewOfFile((IntPtr)sBlock);
                sBlock = null;
            }
            if (sShmHandle != IntPtr.Zero) { CloseHandle(sShmHandle); sShmHandle = IntPtr.Zero; }
            if (sMutexHandle != IntPtr.Zero) { CloseHandle(sMutexHandle); sMutexHandle = IntPtr.Zero; }
            if (sReqEventHandle != IntPtr.Zero) { CloseHandle(sReqEventHandle); sReqEventHandle = IntPtr.Zero; }
            if (sAckEventHandle != IntPtr.Zero) { CloseHandle(sAckEventHandle); sAckEventHandle = IntPtr.Zero; }
            if (sStopEvent != IntPtr.Zero) { CloseHandle(sStopEvent); sStopEvent = IntPtr.Zero; }
        }
        Log.Info("DAW Bridge server stopped");
    }

    static void WorkerLoop()
    {
        var waitHandles = new[] { sStopEvent, sReqEventHandle };
        uint lastHandledSeq = sBlock != null ? sBlock->ReqSeq : 0;
        long lastDawActiveTick = 0;
        long lastUiSyncTick = 0;
        float[] scratchInterleaved = new float[MaxFrames * 4];

        while (sRunning)
        {
            uint wait = WaitForMultipleObjects(2, waitHandles, false, 200);
            if (!sRunning || wait == WAIT_OBJECT_0)
                break;

            var block = sBlock;
            if (block == null)
                break;

            long now = Environment.TickCount64;
            block->ServerSampleRate = AudioEngine.SampleRate.Value;
            block->ServerHeartbeatMs = now;
            Thread.MemoryBarrier();

            // 超过 300ms 没收到 DAW 播放态请求，自动解除本地静音（防止 DAW 闪退或卸载插件后 TuneLab 哑音）
            if (AudioEngine.IsLocalOutputMutedByDawBridge && now - lastDawActiveTick > 300)
            {
                AudioEngine.IsLocalOutputMutedByDawBridge = false;
            }

            if (wait != WAIT_OBJECT_0 + 1)
                continue;

            uint seq = block->ReqSeq;
            if (seq == 0 || seq == lastHandledSeq)
                continue;
            lastHandledSeq = seq;

            uint flags = block->ReqFlags;
            int dawSr = block->ReqSampleRate;
            int numFrames = (int)Math.Clamp(block->ReqNumFrames, 1u, (uint)MaxFrames);
            double reqTimeSec = block->ReqTimeSec;
            bool dawPlaying = (flags & ReqPlaying) != 0;
            bool offline = (flags & ReqOffline) != 0;
            bool freeRun = (flags & ReqFreeRun) != 0;
            bool muteLocal = (flags & ReqMuteLocal) != 0;
            bool hasTime = (flags & ReqHasTime) != 0;

            if (dawPlaying && !offline)
            {
                lastDawActiveTick = now;
                AudioEngine.IsLocalOutputMutedByDawBridge = muteLocal;
                if (muteLocal && !freeRun && AudioEngine.IsPlaying)
                {
                    PostToUi(() =>
                    {
                        if (AudioEngine.IsPlaying)
                            AudioEngine.Pause();
                    });
                }
            }
            else if (!dawPlaying && !freeRun)
            {
                AudioEngine.IsLocalOutputMutedByDawBridge = false;
            }

            var leftSpan = new Span<float>(block->Left, numFrames);
            var rightSpan = new Span<float>(block->Right, numFrames);

            if (dawPlaying || freeRun)
            {
                AudioEngine.RenderForBridge(reqTimeSec, dawSr, numFrames, leftSpan, rightSpan, freeRun, ref scratchInterleaved);
            }
            else
            {
                leftSpan.Clear();
                rightSpan.Clear();
            }

            double reportedTime = freeRun ? AudioEngine.CurrentTime : Math.Max(0.0, reqTimeSec);
            block->RespFrames = (uint)numFrames;
            block->RespProjectTimeSec = reportedTime;
            block->RespProjectEndSec = AudioEngine.EndTime;
            block->RespFlags = RespOk | (AudioEngine.IsPlaying ? RespTlPlaying : 0u);
            block->ServerHeartbeatMs = now;
            Thread.MemoryBarrier();
            block->AckSeq = seq;
            Thread.MemoryBarrier();

            SetEvent(sAckEventHandle);

            // 节流把 DAW 播放头位置同步回 TuneLab UI（~30fps，仅实时模式）
            if (dawPlaying && !offline && !freeRun && hasTime && now - lastUiSyncTick >= 33)
            {
                lastUiSyncTick = now;
                double clampedTime = Math.Max(0.0, reqTimeSec);
                PostToUi(() => AudioEngine.SyncPlayheadFromDawBridge(clampedTime));
            }
        }
    }

    static void PostToUi(Action action)
    {
        var ctx = sUiContext;
        if (ctx != null)
        {
            ctx.Post(static state => ((Action)state!)(), action);
        }
    }

    const uint PAGE_READWRITE = 0x04;
    const uint FILE_MAP_ALL_ACCESS = 0x000F001F;
    const uint WAIT_OBJECT_0 = 0x00000000;

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern IntPtr CreateFileMappingW(
        IntPtr hFile, IntPtr lpFileMappingAttributes, uint flProtect,
        uint dwMaximumSizeHigh, uint dwMaximumSizeLow, string lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern IntPtr MapViewOfFile(
        IntPtr hFileMappingObject, uint dwDesiredAccess,
        uint dwFileOffsetHigh, uint dwFileOffsetLow, UIntPtr dwNumberOfBytesToMap);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool UnmapViewOfFile(IntPtr lpBaseAddress);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern IntPtr CreateMutexW(IntPtr lpMutexAttributes, bool bInitialOwner, string lpName);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    static extern IntPtr CreateEventW(IntPtr lpEventAttributes, bool bManualReset, bool bInitialState, string? lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool SetEvent(IntPtr hEvent);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern uint WaitForMultipleObjects(uint nCount, IntPtr[] lpHandles, bool bWaitAll, uint dwMilliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    static extern bool CloseHandle(IntPtr hObject);
}
