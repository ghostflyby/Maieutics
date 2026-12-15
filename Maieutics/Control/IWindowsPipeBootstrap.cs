namespace Maieutics.Control;

/// <summary>Windows named-pipe credential bootstrap surface used by the control host.</summary>
internal interface IWindowsPipeBootstrap
{
    /// <summary>Pipe name REPL and plugin-host children connect to during bootstrap.</summary>
    string PipeName { get; }

    /// <summary>Publishes the bound loopback control address once the server is listening.</summary>
    void SetControlAddress(string address);
}
