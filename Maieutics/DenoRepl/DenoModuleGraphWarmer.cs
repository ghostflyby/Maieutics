using System.Diagnostics;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Maieutics.DenoRepl;

/// <summary>
///     Warms the Deno REPL module graph at process startup so the first REPL session does not pay
///     the full network fetch of the jsr.io module graph inside its startup timeout (a cold
///     <c>DENO_DIR</c> could exceed it; ADR 0018 resolved decision 4). Runs in the background and
///     never fails startup: a failed warm is logged and the REPL session falls back to the existing
///     on-demand install path.
/// </summary>
internal sealed class DenoModuleGraphWarmer(
    DenoReplOptions options,
    DenoReplModule modules,
    ILogger<DenoModuleGraphWarmer> logger) : IHostedService
{
    private readonly CancellationTokenSource _lifetime = new();
    private Task? _warming;

    /// <summary>Completes when the background warm finishes (success or failure). Test seam; the
    /// host never waits on it.</summary>
    internal Task? WarmCompletion => _warming;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        if (options.AutoInstallModuleGraph) _warming = modules.StartWarmup(WarmAsync);
        return Task.CompletedTask;
    }

    public async Task StopAsync(CancellationToken cancellationToken)
    {
        await _lifetime.CancelAsync();
        if (_warming is not null)
        {
            try
            {
                await _warming.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Expected when shutdown cancels the warm.
            }
            catch (Exception exception)
            {
                logger.LogDebug(exception, "Deno REPL module-graph warm was cancelled or failed during shutdown.");
            }
        }
    }

    private async Task WarmAsync()
    {
        await Task.Yield();
        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = options.Executable,
                WorkingDirectory = modules.ModuleDirectory,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            startInfo.ArgumentList.Add("cache");
            startInfo.ArgumentList.Add($"--config={modules.ConfigFile}");
            startInfo.ArgumentList.Add($"--lock={modules.LockFile}");
            startInfo.ArgumentList.Add(modules.MainUrl);

            // Kill-on-cancellation: the helper kills the `deno cache` tree when shutdown cancels
            // the warm, so disposal below can never orphan a still-running child.
            var run = await DenoHelperProcess.RunAsync(
                    startInfo,
                    "to warm the Deno REPL module graph.",
                    _lifetime.Token)
                .ConfigureAwait(false);
            if (run.ExitCode != 0)
                logger.LogDebug(
                    "Deno REPL module-graph warm failed with exit code {ExitCode}: {Error}",
                    run.ExitCode,
                    run.StandardError.Trim());
            else
                logger.LogInformation("Deno REPL module graph warmed successfully.");
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
            // Shutdown cancelled the warm; the helper already killed the child tree.
        }
        catch (Exception exception)
        {
            // A failed warm must not take down the host; the REPL session re-installs on demand.
            logger.LogDebug(exception, "Deno REPL module-graph warm failed; the REPL will install on demand.");
        }
    }
}
