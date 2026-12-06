using System.Windows;

namespace CadTranslate.Installer;

internal static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        var uninstall = args.Any(a =>
            string.Equals(a, "/uninstall", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(a, "-uninstall", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(a, "--uninstall", StringComparison.OrdinalIgnoreCase));

        var silent = args.Any(a =>
            string.Equals(a, "/S", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(a, "/silent", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(a, "--silent", StringComparison.OrdinalIgnoreCase));

        var force = args.Any(a =>
            string.Equals(a, "/force", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(a, "--force", StringComparison.OrdinalIgnoreCase));

        if (silent)
        {
            try
            {
                if (uninstall)
                {
                    InstallEngine.Uninstall(removeUserData: false, (_, _) => { }, out var scheduled);
                    if (scheduled) InstallEngine.ScheduleBundleDirectoryCleanup();
                }
                else
                {
                    InstallEngine.Install((_, _) => { }, ignoreMissingRuntime: force);
                }
                return 0;
            }
            catch (Exception ex)
            {
                try
                {
                    var logPath = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "CadTranslate-Setup.log");
                    var line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] Silent {(uninstall ? "uninstall" : "install")} failed: {ex}{Environment.NewLine}";
                    System.IO.File.AppendAllText(logPath, line);
                }
                catch { }
                return 1;
            }
        }

        var app = new Application();
        var window = new InstallerWindow(uninstall);
        app.Run(window);
        return 0;
    }
}
