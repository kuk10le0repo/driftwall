namespace Driftwall;

internal static class Program
{
    public const string ShowEventName = "Driftwall.ShowLibrary.v1";

    [STAThread]
    static void Main(string[] args)
    {
        using var mutex = new Mutex(true, "Driftwall.SingleInstance.v1", out bool firstInstance);
        if (!firstInstance)
        {
            // Already running: ask that copy to open its window.
            try
            {
                using var show = EventWaitHandle.OpenExisting(ShowEventName);
                show.Set();
            }
            catch
            {
                // The other copy is still starting up.
            }
            return;
        }

        Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) => Log.Error("UI thread", e.Exception);
        AppDomain.CurrentDomain.UnhandledException += (_, e) => Log.Error("Unhandled", e.ExceptionObject as Exception);

        bool startHidden = args.Contains("--tray", StringComparer.OrdinalIgnoreCase);
        using var app = new AppController(startHidden);
        Application.Run(app);
    }
}
