using System.Security.Cryptography;
using System.Text;
using LocalSync.Core;
using LocalSync.UI;

namespace LocalSync;

internal static class Program
{
    private const string MutexName = @"Local\LocalSyncDesktop.SingleInstance";
    private const string ShowEventName = @"Local\LocalSyncDesktop.ShowMain";

    [STAThread]
    private static int Main(string[] args)
    {
        var isScheduled = args.Any(a => string.Equals(a, "--scheduled", StringComparison.OrdinalIgnoreCase));
        var startInTray = args.Any(a => string.Equals(a, "--tray", StringComparison.OrdinalIgnoreCase));
        var openSettings = args.Any(a => string.Equals(a, "--settings", StringComparison.OrdinalIgnoreCase));
        var qaMode = args.Any(a => string.Equals(a, "--qa", StringComparison.OrdinalIgnoreCase));

        string? customDataDir = null;
        for (var i = 0; i < args.Length - 1; i++)
        {
            if (string.Equals(args[i], "--data-dir", StringComparison.OrdinalIgnoreCase))
            {
                customDataDir = args[i + 1];
                break;
            }
        }

        var engine = new SyncEngine(customDataDir);

        if (isScheduled)
        {
            return SyncCoordinator.RunHeadlessScheduledAsync(engine).GetAwaiter().GetResult();
        }

        var suffix = "";
        if (!string.IsNullOrWhiteSpace(customDataDir))
        {
            var normalized = Path.GetFullPath(customDataDir).ToLowerInvariant();
            var hash = SHA256.HashData(Encoding.UTF8.GetBytes(normalized));
            suffix = "." + Convert.ToHexString(hash)[..12];
        }
        var mutexName = MutexName + suffix;
        var eventName = ShowEventName + suffix;

        using var mutex = new Mutex(true, mutexName, out var createdNew);
        if (!createdNew)
        {
            try
            {
                using var evt = EventWaitHandle.OpenExisting(eventName);
                evt.Set();
            }
            catch { }
            return 0;
        }

        using var showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, eventName);

        ApplicationConfiguration.Initialize();
        Application.Run(new TrayAppContext(engine, startInTray, openSettings, qaMode, showSignal));
        return 0;
    }
}
