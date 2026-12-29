using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Maieutics.Frontend;

/// <summary>The discovery file a frontend reads to reach this executable.</summary>
internal sealed record FrontendDiscoveryFile(
    [property: System.Text.Json.Serialization.JsonPropertyName("version")]
    int Version,
    [property: System.Text.Json.Serialization.JsonPropertyName("url")]
    string Url,
    [property: System.Text.Json.Serialization.JsonPropertyName("token")]
    string Token,
    [property: System.Text.Json.Serialization.JsonPropertyName("pid")]
    int Pid)
{
    internal const int CurrentVersion = 1;
}

/// <summary>
///     Frontend listener options: the discovery file to publish, a loopback port reserved
///     before Kestrel binds (ephemeral ports cannot be attributed per-listener through the
///     server address features once two TCP listeners share one <c>WebApplication</c>), and
///     the bearer token gating every frontend request.
/// </summary>
internal sealed class FrontendOptions
{
    private ITempRootPath? _discoveryTempRoot;

    /// <summary>Gets the discovery file path, or null when the frontend API is disabled.</summary>
    public string? DiscoveryFile { get; private init; }

    /// <summary>Gets the reserved loopback port.</summary>
    public int Port { get; private init; }

    /// <summary>Gets the per-process bearer token.</summary>
    public string Token { get; private init; } = string.Empty;

    /// <summary>Gets whether the frontend API is enabled.</summary>
    public bool Enabled => DiscoveryFile is not null || BrowserEnabled;

    /// <summary>Gets whether the local, bundled browser host is enabled.</summary>
    public bool BrowserEnabled { get; private init; }

    /// <summary>Creates frontend options with a reserved port and a fresh token.</summary>
    public static FrontendOptions Create(string? discoveryFile) => CreateCore(discoveryFile, false);

    /// <summary>Enables the browser listener, optionally also publishing discovery.</summary>
    public static FrontendOptions CreateBrowser(string? discoveryFile, ITempRootPath tempRoot)
    {
        ArgumentNullException.ThrowIfNull(tempRoot);
        var generatedInTempRoot = string.IsNullOrWhiteSpace(discoveryFile);
        var options = CreateCore(
            generatedInTempRoot
                ? Path.Combine(tempRoot.TempRoot, $"maieutics-web-{Environment.ProcessId}-{Guid.NewGuid():N}.json")
                : discoveryFile,
            true);
        if (generatedInTempRoot) options._discoveryTempRoot = tempRoot;
        return options;
    }

    private static FrontendOptions CreateCore(string? discoveryFile, bool browser)
    {
        if (discoveryFile is null && !browser)
            return new FrontendOptions { DiscoveryFile = null, Port = 0, Token = string.Empty };

        return new FrontendOptions
        {
            DiscoveryFile = discoveryFile is null ? null : Path.GetFullPath(discoveryFile),
            BrowserEnabled = browser,
            Port = ReserveLoopbackPort(),
            Token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant()
        };
    }

    /// <summary>Publishes the discovery file. The file's appearance is the readiness signal:
    /// it is written only after Kestrel has bound the reserved port. The file carries the
    /// bearer token, so it is created owner-only before any bytes are written; the atomic
    /// rename preserves that mode on the published name. (Windows: no explicit ACL is set —
    /// the file lands in the user-scoped temp directory whose default ACLs already exclude
    /// other principals.)</summary>
    public void WriteDiscoveryFile()
    {
        if (DiscoveryFile is null) return;

        var file = new FrontendDiscoveryFile(
            FrontendDiscoveryFile.CurrentVersion,
            $"http://127.0.0.1:{Port}",
            Token,
            Environment.ProcessId);
        if (_discoveryTempRoot is not null)
        {
            ApplicationPaths.EnsureTempRoot(_discoveryTempRoot);
        }
        else
        {
            var directory = Path.GetDirectoryName(DiscoveryFile);
            if (directory is { Length: > 0 }) Directory.CreateDirectory(directory);
        }
        var json = JsonSerializer.Serialize(file, FrontendCoreJsonContext.Default.FrontendDiscoveryFile);
        var temporary = $"{DiscoveryFile}.tmp-{Environment.ProcessId}";
        using (var stream = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            if (!OperatingSystem.IsWindows())
                File.SetUnixFileMode(stream.SafeFileHandle, UnixFileMode.UserRead | UnixFileMode.UserWrite);

            stream.Write(Encoding.UTF8.GetBytes(json));
        }

        File.Move(temporary, DiscoveryFile, overwrite: true);
    }

    /// <summary>Removes the discovery file so a stopped process cannot be rediscovered.</summary>
    public void DeleteDiscoveryFile()
    {
        if (DiscoveryFile is null) return;

        try
        {
            File.Delete(DiscoveryFile);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Best-effort cleanup must not mask shutdown; AV scanners can deny the
            // delete briefly on Windows.
        }
    }

    private static int ReserveLoopbackPort()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        try
        {
            return ((IPEndPoint)listener.LocalEndpoint).Port;
        }
        finally
        {
            listener.Stop();
        }
    }
}
