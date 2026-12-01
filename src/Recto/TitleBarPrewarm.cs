using Microsoft.UI.Dispatching;
using Microsoft.UI.Windowing;

namespace Recto;

/// <summary>Experiment: pays the one-time cost of extending a window's content into its title bar on another thread.</summary>
internal static class TitleBarPrewarm
{
    private static Thread? _thread;

    public static void FrameChange(IntPtr hwnd) => SetWindowPos(hwnd, IntPtr.Zero, 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0004 | 0x0010 | 0x0020);

    [System.Runtime.InteropServices.DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hwnd, IntPtr after, int x, int y, int cx, int cy, uint flags);

    public static void Join() => _thread?.Join();

    public static void Start()
    {
        var thread = new Thread(() =>
        {
            StartupTrace.Mark("prewarm.start");
            var controller = DispatcherQueueController.CreateOnCurrentThread();
            StartupTrace.Mark("prewarm.dq");
            var window = AppWindow.Create();
            StartupTrace.Mark("prewarm.created");
            window.TitleBar.ExtendsContentIntoTitleBar = true;
            StartupTrace.Mark("prewarm.extended");
            window.Destroy();
            StartupTrace.Mark("prewarm.destroyed");
            _ = controller.ShutdownQueueAsync();
        })
        { IsBackground = true, Name = "TitleBarPrewarm" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        _thread = thread;
    }
}
