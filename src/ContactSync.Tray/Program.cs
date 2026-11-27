using ContactSync.Hosting;
using Microsoft.Extensions.Logging;

namespace ContactSync.Tray;

internal static class Program
{
    private const string MutexName = @"Local\ContactSync.Tray";
    internal const string ShowEventName = @"Local\ContactSync.Tray.Show";

    /// <param name="args">--background: started by Windows at sign-in; don't open any window unless something needs attention.</param>
    [STAThread]
    private static int Main(string[] args)
    {
        var background = args.Any(a => string.Equals(a, "--background", StringComparison.OrdinalIgnoreCase));

        // One tray icon per Windows user. Launching again just opens the existing instance's window.
        using var mutex = new Mutex(initiallyOwned: true, MutexName, out var isFirstInstance);
        if (!isFirstInstance)
        {
            try
            {
                using var show = EventWaitHandle.OpenExisting(ShowEventName);
                show.Set();
            }
            catch (WaitHandleCannotBeOpenedException) { /* the other instance is still starting or exiting */ }
            return 0;
        }
        using var showEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowEventName);

        ApplicationConfiguration.Initialize();
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);

        AppHost host;
        try
        {
            host = AppHost.Create(new AppHostOptions { ConsoleLogging = false, ParentWindow = () => UiOwner.Handle });
        }
        catch (Exception ex)
        {
            MessageBox.Show($"ContactSync couldn't start:\n\n{ex.Message}", "ContactSync", MessageBoxButtons.OK, MessageBoxIcon.Error);
            return 1;
        }

        using (host)
        {
            var log = host.Loggers.CreateLogger("Tray");
            Application.ThreadException += (_, e) =>
            {
                log.LogError(e.Exception, "Unhandled UI exception");
                Dialogs.Error(null, "Something went wrong in ContactSync.", e.Exception);
            };
            AppDomain.CurrentDomain.UnhandledException += (_, e) =>
                log.LogCritical(e.ExceptionObject as Exception, "Unhandled exception (terminating: {Terminating})", e.IsTerminating);
            TaskScheduler.UnobservedTaskException += (_, e) =>
            {
                log.LogError(e.Exception, "Unobserved task exception");
                e.SetObserved();
            };

            log.LogInformation("ContactSync {Version} starting (background: {Background})", Dialogs.Version, background);
            using (var app = new TrayApp(host, showEvent, background))
                Application.Run(app);
            log.LogInformation("ContactSync exiting");
        }
        return 0;
    }
}

/// <summary>Window that should own the Microsoft sign-in prompt (whatever dialog is in front).</summary>
internal static class UiOwner
{
    private static long _handle;

    public static IntPtr Handle
    {
        get => (IntPtr)Interlocked.Read(ref _handle);
        set => Interlocked.Exchange(ref _handle, (long)value);
    }
}
