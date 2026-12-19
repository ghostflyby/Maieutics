using Maieutics.Agent;

namespace Maieutics.Execution;

/// <summary>Fixed limits and defaults for the terminal tooling.</summary>
internal sealed class TerminalOptions
{
    internal const string SectionName = "Maieutics:Terminal";

    /// <summary>The program the lazy default interactive session starts with; other sessions name their own
    /// executable through <c>terminal_run</c>. The default resolves through PATH.</summary>
    public string Shell { get; set; } = OperatingSystem.IsWindows() ? "powershell.exe" : "/bin/sh";

    /// <summary>The command-line arguments passed to the lazy default interactive session's program.</summary>
    public string[] Arguments { get; set; } = [];

    /// <summary>The maximum number of terminal sessions one Agent session may own.</summary>
    public int MaxSessionsPerAgent { get; set; } = 4;

    /// <summary>The initial terminal width in characters.</summary>
    public int Columns { get; set; } = 120;

    /// <summary>The initial terminal height in characters.</summary>
    public int Rows { get; set; } = 30;

    /// <summary>The time allowed for a PTY child to start.</summary>
    public TimeSpan StartupTimeout { get; set; } = TimeSpan.FromSeconds(15);

    /// <summary>The bounded window a frame waits for the emulator to stop changing before returning.</summary>
    public TimeSpan SettleTimeout { get; set; } = TimeSpan.FromMilliseconds(600);

    /// <summary>The grace window between a graceful close request and a force kill.</summary>
    public TimeSpan GracefulExitTimeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>The default character budget for one screen frame.</summary>
    public int MaxSnapshotCharacters { get; set; } = 16 * 1024;

    internal void Validate()
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(Shell);
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxSessionsPerAgent, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(Columns, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(Rows, 1);
        ValidatePositive(StartupTimeout, nameof(StartupTimeout));
        ValidatePositive(SettleTimeout, nameof(SettleTimeout));
        ValidatePositive(GracefulExitTimeout, nameof(GracefulExitTimeout));
        ArgumentOutOfRangeException.ThrowIfLessThan(MaxSnapshotCharacters, 1);
    }

    private static void ValidatePositive(TimeSpan value, string name)
    {
        if (value <= TimeSpan.Zero) throw new ArgumentOutOfRangeException(name, "The timeout must be positive.");
    }
}

/// <summary>One parsed input line awaiting execution against the session's terminal.</summary>
internal abstract record TerminalInputOperation(int Line);

/// <summary>A UTF-8 payload including the trailing carriage return for a submit operation.</summary>
internal sealed record TerminalTextOperation(int Line, string Text) : TerminalInputOperation(Line);

/// <summary>A <c>k </c> line whose keys are encoded at write time against the live terminal mode.</summary>
internal sealed record TerminalKeysOperation(int Line, IReadOnlyList<TerminalKey> Keys) : TerminalInputOperation(Line);

/// <summary>The static parse of a <c>terminal_input</c> input batch.</summary>
internal sealed record TerminalInputBatch(IReadOnlyList<TerminalInputOperation> Operations, int LineCount);

/// <summary>Controls how a frame is produced for a snapshot-style call.</summary>
internal sealed record TerminalSnapshotRequest(bool? Full = null, int? MaxCharacters = null, bool TrackBaseline = true)
{
    internal static TerminalSnapshotRequest Viewer { get; } = new(Full: true, TrackBaseline: false);
}

internal enum TerminalSessionKind
{
    /// <summary>An interactive process whose final screen remains available until closed.</summary>
    Persistent,

    /// <summary>A single command run with a deadline; the session completes when the child exits.</summary>
    OneShot
}

internal enum TerminalSessionState
{
    Created,
    Starting,
    Idle,
    Busy,
    Completed,
    Closing,
    Closed,
    Faulted
}

internal sealed record TerminalInfo(
    string SessionId,
    string State,
    string Kind,
    int? ExitCode,
    string Program,
    long Version,
    bool AlternateBuffer);

/// <summary>The live state of one one-shot terminal session as a task resource handle
/// (ADR 0028): timed-out one-shots stay readable at their task URI until closed.</summary>
/// <param name="OwnerSessionId">The Agent session owning the terminal session.</param>
/// <param name="SessionId">The terminal session id (the terminal_* tool handle).</param>
/// <param name="State">The session's wire state ("running", "completed", ...).</param>
/// <param name="ExitCode">The child's exit code once the one-shot settled.</param>
internal sealed record TerminalTaskHandle(
    AgentSessionId OwnerSessionId,
    string SessionId,
    string State,
    int? ExitCode);

internal sealed record TerminalCloseResult(string State, int? ExitCode, int? TerminationSignal);

internal sealed record TerminalLaunchInfo(
    string WorkingDirectory,
    int MaxSessions,
    bool Sandboxed,
    bool? HostRead,
    bool? NetworkAllowed,
    string[]? WriteGrants,
    bool? HasWriteDenials,
    string? TemporaryDirectory);

/// <summary>
///     The cursor as a deterministic row/column address plus a small content window so the model can
///     locate the insertion gap by sight instead of arithmetic. The window is unique within its row
///     when <see cref="Unambiguous"/> is true; otherwise the caller falls back to <see cref="Column"/>.
///     <see cref="Style"/> and <see cref="Blink"/> reflect the program's cursor shape (DECSCUSR).
///     Applications choose the shape independently of their editing mode.
/// </summary>
internal sealed record TerminalCursor(
    int Row,
    int Column,
    bool Visible,
    string Style,
    bool Blink,
    string Left,
    string Right,
    bool Unambiguous);

internal sealed record TerminalScreenRow(int Row, string Text);

/// <summary>One bounded view of the emulator screen: the changed rows, or every row when full.</summary>
internal sealed record TerminalFrame(
    long Version,
    int Columns,
    int Rows,
    TerminalCursor Cursor,
    bool AlternateBuffer,
    IReadOnlyList<TerminalScreenRow> Lines,
    bool Full,
    bool Truncated,
    int OmittedCharacters,
    long? BaseVersion,
    bool BracketedPaste,
    TerminalLaunchInfo? Launch);

internal sealed record TerminalSnapshotResult(
    string State,
    int? ExitCode,
    bool Settled,
    TerminalFrame Frame);

/// <summary>The initial interactive screen or a one-shot result with a task URI when retained.</summary>
internal sealed record TerminalRunResult(
    string SessionId,
    string State,
    int? ExitCode,
    bool Settled,
    TerminalFrame Frame,
    string? TaskUri = null);

internal sealed record TerminalInputResult(
    int ExecutedLines,
    int? FailedLine,
    bool Settled,
    TerminalFrame Frame,
    string State,
    int? ExitCode);

internal sealed record TerminalPasteResult(
    bool Bracketed,
    bool Settled,
    TerminalFrame Frame,
    string State,
    int? ExitCode);

internal sealed record TerminalInterruptResult(
    bool Settled,
    TerminalFrame Frame,
    string State,
    int? ExitCode);
