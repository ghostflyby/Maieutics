namespace Maieutics.Control;

/// <summary>Startup-fixed socket path for the process-wide control channel.</summary>
internal sealed record ControlChannelOptions(string SocketPath);

/// <summary>
///     Owns the process-wide control-channel address and optional Windows bootstrap pipe name,
///     decoupling REPL session factories from <see cref="ReplControlHost" />.
/// </summary>
internal sealed class ControlChannelEndpoint(
    ControlChannelOptions options,
    IWindowsPipeBootstrap windowsPipeBootstrap)
{
    private string? _controlAddress;

    internal ControlChannelEndpoint(string socketPath, IWindowsPipeBootstrap? windowsPipeBootstrap = null)
        : this(new ControlChannelOptions(socketPath), windowsPipeBootstrap ?? new NullWindowsPipeBootstrap())
    {
    }

    public string SocketPath { get; } = !string.IsNullOrWhiteSpace(options.SocketPath)
        ? options.SocketPath
        : throw new ArgumentException("The control channel socket path must not be empty.", nameof(options));

    public string ControlAddress => Volatile.Read(ref _controlAddress) ?? SocketPath;

    public string? WindowsPipeName => windowsPipeBootstrap.PipeName;

    internal void SetControlAddress(string address)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(address);
        Volatile.Write(ref _controlAddress, address);
    }
}
