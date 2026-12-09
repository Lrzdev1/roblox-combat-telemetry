using System.Diagnostics;

namespace CombatTelemetry.Infrastructure;

public static class BrowserLauncher
{
    public static void Open(string url, ILogger logger)
    {
        try
        {
            ProcessStartInfo psi;
            if (OperatingSystem.IsWindows())
            {
                psi = new ProcessStartInfo(url) { UseShellExecute = true };
            }
            else if (OperatingSystem.IsMacOS())
            {
                psi = new ProcessStartInfo("open", url);
            }
            else
            {
                psi = new ProcessStartInfo("xdg-open", url);
            }

            psi.RedirectStandardOutput = !psi.UseShellExecute;
            psi.RedirectStandardError = !psi.UseShellExecute;
            using var _ = Process.Start(psi);
        }
        catch (Exception ex)
        {
            logger.LogWarning("Could not open the browser automatically ({Message}). Open {Url} manually.", ex.Message, url);
        }
    }
}
