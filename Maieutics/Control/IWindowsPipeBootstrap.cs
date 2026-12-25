namespace Maieutics.Control;

/// <summary>Windows named-pipe credential bootstrap surface used by the control host.</summary>
internal interface IWindowsPipeBootstrap
{
    /// <summary>Pipe name REPL and plugin-host children connect to during bootstrap, or null on non-Windows hosts.</summary>
    string? PipeName { get; }

    /// <summary>Publishes the bound loopback control address once the server is listening.</summary>
    void SetControlAddress(string address);
}

/// <summary>No-op bootstrap implementation for platforms that use Unix domain sockets.</summary>
internal sealed class NullWindowsPipeBootstrap : IWindowsPipeBootstrap
{
    public string? PipeName => null;

    public void SetControlAddress(string address)
    {
    }
}
