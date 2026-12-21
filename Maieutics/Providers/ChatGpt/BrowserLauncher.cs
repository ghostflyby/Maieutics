using System.Diagnostics;

namespace Maieutics.Providers.ChatGpt;

/// <summary>Opens an HTTPS authorization URL in the user's local system browser when available.</summary>
internal static class BrowserLauncher
{
    internal static bool TryOpen(string? rawUrl)
    {
        if (IsDisabledByEnvironment()) return false;
        if (string.IsNullOrWhiteSpace(rawUrl) ||
            !Uri.TryCreate(rawUrl.Trim(), UriKind.Absolute, out var uri) ||
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        try
        {
            ProcessStartInfo startInfo;
            if (OperatingSystem.IsMacOS())
            {
                startInfo = new ProcessStartInfo("open")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                startInfo.ArgumentList.Add(uri.AbsoluteUri);
            }
            else if (OperatingSystem.IsLinux())
            {
                if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("DISPLAY")) &&
                    string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("WAYLAND_DISPLAY")))
                {
                    return false;
                }

                startInfo = new ProcessStartInfo("xdg-open")
                {
                    UseShellExecute = false,
                    CreateNoWindow = true
                };
                startInfo.ArgumentList.Add(uri.AbsoluteUri);
            }
            else if (OperatingSystem.IsWindows())
            {
                startInfo = new ProcessStartInfo(uri.AbsoluteUri)
                {
                    UseShellExecute = true
                };
            }
            else
            {
                return false;
            }

            using var process = Process.Start(startInfo);
            return process is not null;
        }
        catch
        {
            return false;
        }
    }

    private static bool IsDisabledByEnvironment()
    {
        var value = Environment.GetEnvironmentVariable("MAIEUTICS_NO_BROWSER");
        return string.Equals(value, "1", StringComparison.Ordinal) ||
               string.Equals(value, "true", StringComparison.OrdinalIgnoreCase) ||
               !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("SSH_CONNECTION")) ||
               !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("SSH_TTY"));
    }
}
