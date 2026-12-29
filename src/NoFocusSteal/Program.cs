using System;
using System.Linq;
using System.Windows.Forms;

namespace NoFocusSteal;

internal static class Program
{
    private const string MutexName = @"Local\NoFocusSteal-5b7e0d2c";
    private const string ShowEventName = @"Local\NoFocusSteal-5b7e0d2c-show";

    [STAThread]
    private static int Main(string[] args)
    {
        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);

        int testIndex = Array.FindIndex(args, a => a.Equals("--steal-test", StringComparison.OrdinalIgnoreCase));
        if (testIndex >= 0)
        {
            int delay = testIndex + 1 < args.Length && int.TryParse(args[testIndex + 1], out int d) ? d : 5;
            string method = testIndex + 2 < args.Length ? args[testIndex + 2].ToLowerInvariant() : "both";
            int repeat = testIndex + 3 < args.Length && int.TryParse(args[testIndex + 3], out int r) ? r : 0;
            StealTest.Run(delay, method, repeat);
            return 0;
        }

        bool startHidden = args.Any(a => a.Equals("--tray", StringComparison.OrdinalIgnoreCase));

        using var instance = SingleInstance.Acquire(MutexName, ShowEventName);
        if (!instance.IsFirst)
        {
            // Already running: bring up its window instead of starting a second copy.
            if (startHidden) return 0;
            if (instance.Unreachable)
                MessageBox.Show("NoFocusSteal is already running as administrator. Look for its icon in the tray.",
                    "NoFocusSteal", MessageBoxButtons.OK, MessageBoxIcon.Information);
            else
                instance.SignalShow();
            return 0;
        }

        var app = new TrayApp(startHidden);
        instance.Listen(app.ShowFromOtherInstance);
        Application.Run(app);
        return 0;
    }
}
