using System.Diagnostics;

namespace Psps.Cli.OAuth;

/// <summary>Opens the provider's consent URL in whatever the user's desktop calls a browser
/// (<c>UseShellExecute</c> hands the URL to the shell, which is the one portable way to do it).
///
/// <para>Failing to open one is not an error: a headless VPS or an SSH session has no browser at all, and
/// the command has already printed the URL for the user to open somewhere else — the same thing
/// <c>--no-browser</c> asks for on purpose.</para></summary>
public static class BrowserLauncher
{
    public static bool TryOpen(string url)
    {
        ArgumentException.ThrowIfNullOrEmpty(url);

        try
        {
            using var process = Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
            return process is not null;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException or PlatformNotSupportedException or IOException)
        {
            return false;
        }
    }
}
