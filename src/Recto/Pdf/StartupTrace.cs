using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Recto;

/// <summary>Temporary startup timing marks, written when RECTO_STARTUP_TRACE names a folder.</summary>
/// <summary>Lets the sampler, which only the app compiles, hand its samples to the trace.</summary>
internal static class StackSamplerHook
{
    public static Func<IEnumerable<string>>? Lines = null;
}

internal static class StartupTrace
{
    private static readonly string? Dir = Environment.GetEnvironmentVariable("RECTO_STARTUP_TRACE");
    private static readonly List<(long Qpc, string Name, int Thread, long Cpu, int Modules)> Marks = new(128);
    private static int _flushed;
    public static bool On => Dir is not null;

    public static void Mark(string name)
    {
        if (Dir is null) return;
        long t = Stopwatch.GetTimestamp();
        QueryThreadCycleTime(GetCurrentThread(), out long cycles);
        EnumProcessModules(GetCurrentProcess(), IntPtr.Zero, 0, out int needed);
        lock (Marks) Marks.Add((t, name, Environment.CurrentManagedThreadId, cycles, needed / IntPtr.Size));
    }

    private static readonly List<string> Probes = [];
    private static readonly bool ProbeOn = Environment.GetEnvironmentVariable("RECTO_PROBE") == "1";

    /// <summary>Records the process's modules, windows and threads, for diffing between probes. Slow: only with RECTO_PROBE=1.</summary>
    public static void Probe(string name)
    {
        if (Dir is null || !ProbeOn) return;
        var p = Process.GetCurrentProcess();
        var lines = new List<string> { $"## {name} thread={Environment.CurrentManagedThreadId} threads={p.Threads.Count}" };
        foreach (ProcessModule m in p.Modules) lines.Add("mod " + m.ModuleName);
        uint pid = (uint)Environment.ProcessId;
        EnumWindows((h, _) =>
        {
            GetWindowThreadProcessId(h, out uint wp);
            if (wp == pid)
            {
                lines.Add("win " + Describe(h));
                EnumChildWindows(h, (c, _) => { lines.Add("child " + Describe(c) + " parent=" + h.ToString("x")); return true; }, IntPtr.Zero);
            }
            return true;
        }, IntPtr.Zero);
        lock (Probes) Probes.AddRange(lines);
    }

    private static string Describe(IntPtr h)
    {
        var cls = new System.Text.StringBuilder(256);
        GetClassName(h, cls, 256);
        uint tid = GetWindowThreadProcessId(h, out _);
        return $"{cls} hwnd={h:x} tid={tid} visible={IsWindowVisible(h)}";
    }

    private delegate bool EnumProc(IntPtr h, IntPtr l);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumProc proc, IntPtr l);
    [DllImport("user32.dll")] private static extern bool EnumChildWindows(IntPtr parent, EnumProc proc, IntPtr l);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(IntPtr h, System.Text.StringBuilder s, int n);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(IntPtr h);

    public static void Flush()
    {
        if (Dir is null || Interlocked.Exchange(ref _flushed, 1) != 0) return;
        // Process creation on the QPC clock: pair the precise system time with QPC now, then step back.
        GetProcessTimes(Process.GetCurrentProcess().Handle, out long created, out _, out _, out _);
        GetSystemTimePreciseAsFileTime(out long nowFt);
        long nowQpc = Stopwatch.GetTimestamp();
        long createdQpc = nowQpc - (long)((nowFt - created) / 1e7 * Stopwatch.Frequency);
        QueryThreadCycleTime(GetCurrentThread(), out long c0); long w0 = Stopwatch.GetTimestamp(); while (Stopwatch.GetElapsedTime(w0).TotalMilliseconds < 30) { } QueryThreadCycleTime(GetCurrentThread(), out long c1);
        var lines = new List<string> { $"pid {Environment.ProcessId}", $"cyclesPerMs {(c1 - c0) / Stopwatch.GetElapsedTime(w0).TotalMilliseconds:F0}", $"freq {Stopwatch.Frequency}", $"created {createdQpc}" };
        lock (Marks) lines.AddRange(Marks.Select(m => $"{m.Qpc} {m.Thread} {m.Name}	{m.Cpu}	{m.Modules}"));
        Directory.CreateDirectory(Dir);
        File.WriteAllLines(Path.Combine(Dir, $"{Environment.ProcessId}.txt"), lines);
        if (Recto.StackSamplerHook.Lines is { } samples) File.WriteAllLines(Path.Combine(Dir, $"{Environment.ProcessId}.samples.txt"), samples());
        lock (Probes) if (Probes.Count > 0) File.WriteAllLines(Path.Combine(Dir, $"{Environment.ProcessId}.probe.txt"), Probes);
    }

    [DllImport("kernel32.dll")]
    private static extern bool GetProcessTimes(IntPtr process, out long creation, out long exit, out long kernel, out long user);

    [DllImport("kernel32.dll")]
    private static extern bool GetThreadTimes(IntPtr thread, out long creation, out long exit, out long kernel, out long user);
    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentThread();
    [DllImport("kernel32.dll")]
    private static extern bool QueryThreadCycleTime(IntPtr thread, out long cycles);
    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();
    [DllImport("psapi.dll")]
    private static extern bool EnumProcessModules(IntPtr process, IntPtr modules, int cb, out int needed);

    [DllImport("kernel32.dll")]
    private static extern void GetSystemTimePreciseAsFileTime(out long time);
}
