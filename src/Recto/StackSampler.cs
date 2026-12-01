using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Recto;

/// <summary>Experiment: samples the UI thread's stack about every millisecond, written with the startup trace (RECTO_SAMPLE=1).</summary>
internal static unsafe class StackSampler
{
    private const int MaxSamples = 60000, MaxFrames = 64;
    private static readonly long[] Frames = new long[MaxSamples * MaxFrames];
    private static readonly int[] Counts = new int[MaxSamples];
    private static readonly long[] Times = new long[MaxSamples];
    private static readonly uint[] Tids = new uint[MaxSamples];
    private static uint _target;
    private static int _samples;
    private static volatile bool _running;
    private static Thread? _thread;
    public static readonly bool On = Environment.GetEnvironmentVariable("RECTO_SAMPLE") == "1" && StartupTrace.On;

    public static void Start()
    {
        if (!On || _thread is not null) return;
        uint target = GetCurrentThreadId();
        StackSamplerHook.Lines = Lines;
        _running = true;
        _thread = new Thread(() => Run(target)) { IsBackground = true, Name = "StackSampler", Priority = ThreadPriority.Highest };
        _thread.Start();
    }

    public static void Stop()
    {
        _running = false;
        _thread?.Join();
    }

    private static void Run(uint target)
    {
        timeBeginPeriod(1);
        _target = target;
        uint self = GetCurrentThreadId();
        var handles = new Dictionary<uint, IntPtr>();
        // CONTEXT (x64): 1232 bytes, 16-byte aligned.
        byte* ctx = (byte*)NativeMemory.AlignedAlloc(1232, 16);
        int tick = 0;
        var tids = new List<uint>();
        var cycleSeen = new Dictionary<uint, ulong>();
        while (_running && _samples < MaxSamples - 200)
        {
            if (tick++ % 10 == 0)
            {
                tids.Clear();
                IntPtr snap = CreateToolhelp32Snapshot(0x4, 0);
                var te = new THREADENTRY32 { dwSize = (uint)sizeof(THREADENTRY32) };
                for (bool ok = Thread32First(snap, ref te); ok; ok = Thread32Next(snap, ref te))
                {
                    if (te.th32OwnerProcessID == (uint)Environment.ProcessId && te.th32ThreadID != self) tids.Add(te.th32ThreadID);
                }
                CloseHandle(snap);
                foreach (uint tid in tids)
                {
                    if (!handles.ContainsKey(tid)) handles[tid] = OpenThread(0x0002 | 0x0008 | 0x0010 | 0x0040, false, tid);
                }
            }
            foreach (uint tid in tids)
            {
                IntPtr h = handles[tid];
                if (h == IntPtr.Zero || _samples >= MaxSamples) continue;
                // Other threads only when they've run since the last tick: idle ones would swamp the samples.
                QueryThreadCycleTime(h, out ulong cycles);
                cycleSeen.TryGetValue(tid, out ulong last);
                cycleSeen[tid] = cycles;
                if (tid == target || cycles != last) Sample(h, tid, ctx);
            }
            Sleep(1);
        }
        NativeMemory.AlignedFree(ctx);
        foreach (var h in handles.Values) CloseHandle(h);
        timeEndPeriod(1);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct THREADENTRY32
    {
        public uint dwSize, cntUsage, th32ThreadID, th32OwnerProcessID;
        public int tpBasePri, tpDeltaPri;
        public uint dwFlags;
    }

    [DllImport("kernel32.dll")] private static extern bool QueryThreadCycleTime(IntPtr h, out ulong cycles);
    [DllImport("kernel32.dll")] private static extern IntPtr CreateToolhelp32Snapshot(uint flags, uint pid);
    [DllImport("kernel32.dll")] private static extern bool Thread32First(IntPtr snap, ref THREADENTRY32 te);
    [DllImport("kernel32.dll")] private static extern bool Thread32Next(IntPtr snap, ref THREADENTRY32 te);

    private static void Sample(IntPtr h, uint tid, byte* ctx)
    {
        int i = _samples;
        new Span<byte>(ctx, 1232).Clear();
        *(uint*)(ctx + 0x30) = 0x10000B; // CONTEXT_FULL
        if (SuspendThread(h) == uint.MaxValue) return;
        long t = Stopwatch.GetTimestamp();
        int n = 0;
        if (GetThreadContext(h, ctx))
        {
            ulong* rsp = (ulong*)(ctx + 0x98);
            ulong* rip = (ulong*)(ctx + 0xF8);
            fixed (long* frames = &Frames[i * MaxFrames])
            {
                while (n < MaxFrames && *rip != 0)
                {
                    frames[n++] = (long)*rip;
                    IntPtr fn = RtlLookupFunctionEntry(*rip, out ulong imageBase, IntPtr.Zero);
                    if (fn == IntPtr.Zero)
                    {
                        // Leaf: the return address is on top of the stack.
                        *rip = *(ulong*)*rsp;
                        *rsp += 8;
                    }
                    else RtlVirtualUnwind(0, imageBase, *rip, fn, ctx, out _, out _, IntPtr.Zero);
                }
            }
        }
        ResumeThread(h);
        Times[i] = t;
        Tids[i] = tid;
        Counts[i] = n;
        _samples = i + 1;
    }

    /// <summary>The samples as lines of "qpc module+rva;module+rva…", leaf first.</summary>
    public static IEnumerable<string> Lines()
    {
        var modules = new Dictionary<IntPtr, string>();
        string Name(long ip)
        {
            if (!GetModuleHandleExW(0x4 | 0x2, (IntPtr)ip, out IntPtr mod)) return "?+" + ip.ToString("x");
            if (!modules.TryGetValue(mod, out var name))
            {
                var buffer = new char[1024];
                int len = (int)GetModuleFileNameW(mod, buffer, 1024);
                name = new string(buffer, 0, len);
                modules[mod] = name;
            }
            return name + "+" + (ip - (long)mod).ToString("x");
        }
        for (int i = 0; i < _samples; i++)
        {
            var parts = new List<string>(Counts[i]);
            for (int f = 0; f < Counts[i]; f++) parts.Add(Name(Frames[i * MaxFrames + f]));
            yield return Times[i] + " " + (Tids[i] == _target ? "ui" : Tids[i].ToString()) + " " + string.Join(";", parts);
        }
    }

    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("kernel32.dll")] private static extern IntPtr OpenThread(uint access, bool inherit, uint id);
    [DllImport("kernel32.dll"), SuppressGCTransition] private static extern uint SuspendThread(IntPtr h);
    [DllImport("kernel32.dll"), SuppressGCTransition] private static extern uint ResumeThread(IntPtr h);
    [DllImport("kernel32.dll"), SuppressGCTransition] private static extern bool GetThreadContext(IntPtr h, byte* ctx);
    [DllImport("kernel32.dll"), SuppressGCTransition] private static extern IntPtr RtlLookupFunctionEntry(ulong pc, out ulong imageBase, IntPtr history);
    [DllImport("kernel32.dll"), SuppressGCTransition]
    private static extern IntPtr RtlVirtualUnwind(uint type, ulong imageBase, ulong pc, IntPtr fn, byte* ctx, out IntPtr handlerData, out ulong establisher, IntPtr pointers);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(IntPtr h);
    [DllImport("kernel32.dll")] private static extern void Sleep(uint ms);
    [DllImport("winmm.dll")] private static extern uint timeBeginPeriod(uint ms);
    [DllImport("winmm.dll")] private static extern uint timeEndPeriod(uint ms);
    [DllImport("kernel32.dll")] private static extern bool GetModuleHandleExW(uint flags, IntPtr address, out IntPtr module);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern uint GetModuleFileNameW(IntPtr module, [Out] char[] name, uint size);
}
