using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Maieutics.Control;

/// <summary>
///     Windows bootstrap endpoint: listens on a named pipe, verifies the connecting REPL child
///     through its client process id, and issues a session credential for the loopback TCP control
///     channel. One pipe connection per REPL child; the child learns only the pipe name from its
///     environment.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class WindowsPipeBootstrap : IWindowsPipeBootstrap, IAsyncDisposable
{
    private readonly TaskCompletionSource<string> _controlAddress =
        new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly ReplControlCredentialRegistry _credentialRegistry;
    private readonly CancellationTokenSource _lifetime = new();
    private readonly ILogger<WindowsPipeBootstrap> _logger;
    private readonly Task _loop;
    private readonly ReplControlSessionRegistry _sessionRegistry;

    public WindowsPipeBootstrap(
        string pipeName,
        ReplControlSessionRegistry sessionRegistry,
        ReplControlCredentialRegistry credentialRegistry,
        ILogger<WindowsPipeBootstrap> logger)
    {
        PipeName = pipeName;
        _sessionRegistry = sessionRegistry ?? throw new ArgumentNullException(nameof(sessionRegistry));
        _credentialRegistry = credentialRegistry ?? throw new ArgumentNullException(nameof(credentialRegistry));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _loop = RunAsync();
    }

    public async ValueTask DisposeAsync()
    {
        await _lifetime.CancelAsync();
        try
        {
            await _loop.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Expected at shutdown.
        }
    }

    public string PipeName { get; }

    public void SetControlAddress(string address)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(address);
        _controlAddress.TrySetResult(address);
    }

    private async Task RunAsync()
    {
        while (!_lifetime.IsCancellationRequested)
        {
            await using var pipe = new NamedPipeServerStream(
                PipeName,
                PipeDirection.InOut,
                1,
                PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous);
            try
            {
                await pipe.WaitForConnectionAsync(_lifetime.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            try
            {
                await ServeConnectionAsync(pipe).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
            {
                return;
            }
            catch (Exception exception)
            {
                // One client vanishing mid-bootstrap must not fault the accept loop: later
                // REPL children would never receive a control credential. The pipe instance
                // is disposed by the await using above; keep serving.
                _logger.LogWarning(exception, "Named-pipe bootstrap of a control credential failed.");
            }
        }
    }

    private async Task ServeConnectionAsync(NamedPipeServerStream pipe)
    {
        var processId = GetClientProcessId(pipe);
        if (processId <= 0 || !TryResolveIdentity(processId, out var identity, out var isPluginHost))
        {
            if (processId > 0)
            {
                using var registrationWait = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
                registrationWait.CancelAfter(TimeSpan.FromSeconds(2));
                try
                {
                    await _sessionRegistry.WaitForIdentityAsync(processId, registrationWait.Token)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!_lifetime.IsCancellationRequested)
                {
                    // Falls through to rejection below.
                }
            }

            if (processId <= 0 || !TryResolveIdentity(processId, out identity, out isPluginHost))
            {
                _logger.LogWarning(
                    "Rejected named-pipe bootstrap from an unexpected process (pid {ProcessId}).",
                    processId);
                return;
            }
        }

        string? controlAddress = null;
        if (_controlAddress.Task.IsCompletedSuccessfully)
        {
            controlAddress = _controlAddress.Task.Result;
        }
        else if (isPluginHost)
        {
            // Plugin hosts launch during hosted-service startup before Kestrel binds its
            // loopback port; wait for the bound address so the host receives a reachable endpoint.
            using var addressWait = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token);
            addressWait.CancelAfter(TimeSpan.FromSeconds(10));
            try
            {
                controlAddress = await _controlAddress.Task.WaitAsync(addressWait.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!_lifetime.IsCancellationRequested)
            {
                _logger.LogWarning(
                    "Timed out waiting for the loopback control address while bootstrapping plugin host {HostId}.",
                    LogText.Escape(identity));
                return;
            }
        }

        var credential = _credentialRegistry.Issue(identity, processId);
        var encodedIdentity = JsonEncodedText.Encode(identity);
        var encodedCredential = JsonEncodedText.Encode(credential);
        var json = controlAddress is { Length: > 0 }
            ? $"{{\"sessionId\":\"{encodedIdentity}\",\"credential\":\"{encodedCredential}\",\"controlAddress\":\"{JsonEncodedText.Encode(controlAddress)}\"}}"
            : $"{{\"sessionId\":\"{encodedIdentity}\",\"credential\":\"{encodedCredential}\"}}";
        var payload = Encoding.UTF8.GetBytes(json);
        await pipe.WriteAsync(payload, _lifetime.Token).ConfigureAwait(false);
        await pipe.FlushAsync(_lifetime.Token).ConfigureAwait(false);
        _logger.LogInformation("Issued a control credential to {Kind} {Identity}.",
            isPluginHost ? "plugin host" : "session", LogText.Escape(identity));
    }

    private bool TryResolveIdentity(int processId, out string identity, out bool isPluginHost)
    {
        if (_sessionRegistry.TryGetSession(processId, out identity))
        {
            isPluginHost = false;
            return true;
        }

        if (_sessionRegistry.TryGetPluginHost(processId, out identity))
        {
            isPluginHost = true;
            return true;
        }

        identity = string.Empty;
        isPluginHost = false;
        return false;
    }

    private static int GetClientProcessId(NamedPipeServerStream pipe)
    {
        var handle = pipe.SafePipeHandle.DangerousGetHandle();
        if (GetNamedPipeClientProcessId(handle, out var processId)) return unchecked((int)processId);

        return 0;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern bool GetNamedPipeClientProcessId(
        IntPtr pipeHandle,
        out uint clientProcessId);
}
