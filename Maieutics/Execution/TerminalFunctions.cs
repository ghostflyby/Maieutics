using System.ComponentModel;
using System.Text.Json;
using System.Text.Json.Serialization;
using Maieutics.Agent;
using Maieutics.Processes;
using Microsoft.Extensions.AI;

namespace Maieutics.Execution;

/// <summary>The model-facing terminal tools. The screen stays structured until an output adapter renders it;
/// today the frame is delivered to the model as JSON and is never pushed to the notebook.</summary>
internal sealed class TerminalFunctions
{
    private const int MaximumFrameCharacters = 1_048_576;

    private static readonly JsonSerializerOptions SerializerOptions =
        TerminalJsonSerializerContext.Default.Options;

    private readonly TerminalRegistry _registry;
    private readonly IWorkspaceSavePreparation? _savePreparation;

    public TerminalFunctions(TerminalRegistry registry, IWorkspaceSavePreparation? savePreparation = null)
    {
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        _savePreparation = savePreparation;
        Functions =
        [
            CreateFunction(
                (Func<string, AIFunctionArguments, bool?, int?, string?, bool?, CancellationToken, ValueTask<TerminalInputResult>>)
                InputAsync,
                "terminal_input",
                "Send ordered lines without waiting between them. 't text' sends ordinary UTF-8 input without Enter " +
                "or paste protection. Consecutive t lines concatenate and may trigger completion. 'x text' adds Enter. " +
                "Use 'k <Esc>', 'k <CR>', 'k <C-c>' or 'k 5<Down>' for keys. Use terminal_paste for editor text. " +
                "If settled=false or only the input echoed, use terminal_snapshot with afterVersion=frame.version. " +
                "See skill://maieutics-terminal for TUI examples."),
            CreateFunction(
                (Func<string, AIFunctionArguments, string[]?, int?, bool?, int?, bool?, bool, CancellationToken, ValueTask<TerminalRunResult>>)
                RunAsync,
                "terminal_run",
                "Run an executable in the workspace. Pass timeout for a one-shot command. Timeout limits the wait, " +
                "so a taskUri means the session remains available for inspection and terminal_close. " +
                "Omit timeout for interactive programs. Check frame.launch for the initial directory, sandbox grants " +
                "and session limit. If settled=false, request terminal_snapshot with afterVersion=frame.version. " +
                "Use outsideSandbox with a timeout to request approval for a command without follow-up input. " +
                "Release retained sessions with terminal_close, including after exit."),
            CreateFunction(
                (Func<AIFunctionArguments, bool?, int?, string?, long?, CancellationToken, ValueTask<TerminalSnapshotResult>>)
                SnapshotAsync,
                "terminal_snapshot",
                "Read an existing session, including after exit. Replace the screen on frame.full (first read, resize, " +
                "buffer switch or at least half the rows changed). Otherwise apply rows to frame.baseVersion. " +
                "Use full=true to resync. Pass afterVersion to wait briefly for output. " +
                "An unchanged live screen after waiting returns settled=false. Check state for exit. Cursor shape is a hint."),
            CreateFunction(
                (Func<string, AIFunctionArguments, bool?, int?, string?, bool?, CancellationToken, ValueTask<TerminalPasteResult>>)
                PasteAsync,
                "terminal_paste",
                "Prefer this for prose, code and multiline text in editors or REPLs. Check frame.bracketedPaste first. " +
                "Without it the terminal receives raw text and newlines may execute commands. The result reports " +
                "whether paste markers were used. If output is missing, use terminal_snapshot with afterVersion=frame.version."),
            CreateFunction(
                (Func<AIFunctionArguments, string?, CancellationToken, ValueTask<TerminalCloseResult>>)CloseAsync,
                "terminal_close",
                "Release a terminal slot and stop any remaining program. Returns state, exitCode or terminationSignal " +
                "when known. Omit sessionId for the default session."),
            CreateFunction(
                (Func<AIFunctionArguments, CancellationToken, ValueTask<TerminalInfo[]>>)ListAsync,
                "terminal_list",
                "List this agent's terminals with sessionId, launch program, kind, state, exitCode, screen version " +
                "and alternateBuffer. Use terminal_close to release unused sessions."),
            CreateFunction(
                (Func<AIFunctionArguments, bool?, int?, string?, CancellationToken, ValueTask<TerminalInterruptResult>>)
                InterruptAsync,
                "terminal_interrupt",
                "Interrupts the running foreground program (Ctrl-C). An approved one-shot outside the sandbox " +
                "is closed without writing input. Requires an existing session. The default session starts " +
                "on the first terminal_input or terminal_paste.")
        ];
    }

    internal IReadOnlyList<AIFunction> Functions { get; }

    private async Task PrepareWorkspaceAsync(bool? saveWorkspace, AIFunctionArguments arguments, CancellationToken cancellationToken)
    {
        if (saveWorkspace != true) return;
        if (_savePreparation is not { } preparation)
            throw new AgentToolException("ide_unavailable", "No IDE workspace save service is available; the command was not started.");
        await preparation.SaveAllAsync(ProcessExecution.RequireOwner(arguments), cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
    }

    private static void ValidateSnapshotRequest(int? maxCharacters)
    {
        if (maxCharacters is { } and (< 1 or > MaximumFrameCharacters))
            throw new AgentToolException(
                "terminal_invalid_arguments",
                $"maxCharacters must be between 1 and {MaximumFrameCharacters}.");
    }

    private static AIFunction CreateFunction(Delegate method, string name, string description)
    {
        return AIFunctionFactory.Create(
            method,
            BuiltInToolClassifications.Options(name, description, SerializerOptions));
    }

    [Description("Sends a batch of input lines to the interactive terminal.")]
    private async ValueTask<TerminalInputResult> InputAsync(
        [Description("Use 't ' for text, 'x ' for text plus Enter, 'k ' for keys. Blank lines are ignored.")]
        string input,
        AIFunctionArguments arguments,
        [Description("Force a full screen. Otherwise the terminal chooses a full frame or changed rows.")]
        bool? full = null,
        [Description("The maximum characters the frame may carry, from 1 through 1048576. Defaults to the session limit.")]
        int? maxCharacters = null,
        [Description("An opaque session ID returned by terminal_run. Omit to use the lazy default session.")]
        string? sessionId = null,
        [Description("Require a successful IDE workspace save before execution.")]
        bool? saveWorkspace = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(input))
            throw new AgentToolException("terminal_invalid_arguments", "input is required and cannot be empty.");

        ValidateSnapshotRequest(maxCharacters);
        var batch = TerminalInputBatchParser.Parse(input);
        await PrepareWorkspaceAsync(saveWorkspace, arguments, cancellationToken).ConfigureAwait(false);
        return await _registry.ExecuteAsync(
            ProcessExecution.RequireOwner(arguments),
            batch,
            new TerminalSnapshotRequest(full, maxCharacters),
            sessionId,
            cancellationToken).ConfigureAwait(false);
    }

    [Description("Starts a PTY session running an executable with arguments.")]
    private async ValueTask<TerminalRunResult> RunAsync(
        [Description("The executable to launch; resolved through PATH when it has no path separator.")]
        string executable,
        AIFunctionArguments arguments,
        [Description("The command-line arguments passed to the executable. Defaults to none.")]
        string[]? argumentsList = null,
        [Description("The deadline in seconds, from 1 through 600. Omit to create a persistent interactive session.")]
        int? timeout = null,
        [Description("Force a full screen. Otherwise the terminal chooses a full frame or changed rows.")]
        bool? full = null,
        [Description("The maximum characters the frame may carry, from 1 through 1048576. Defaults to the session limit.")]
        int? maxCharacters = null,
        [Description("Require a successful IDE workspace save before execution.")]
        bool? saveWorkspace = null,
        [Description("Request approval to run outside the sandbox. Requires a one-shot timeout.")]
        bool outsideSandbox = false,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(executable))
            throw new AgentToolException("terminal_invalid_arguments", "executable is required and cannot be empty.");

        if (outsideSandbox && !timeout.HasValue)
            throw new AgentToolException("terminal_invalid_arguments", "outsideSandbox requires a one-shot timeout.");

        ValidateSnapshotRequest(maxCharacters);
        if (timeout is { } and (< 1 or > 600))
            throw new AgentToolException(
                "terminal_invalid_arguments",
                "timeout must be between 1 and 600 seconds.");

        await PrepareWorkspaceAsync(saveWorkspace, arguments, cancellationToken).ConfigureAwait(false);
        return await _registry.RunOnceAsync(
            ProcessExecution.RequireOwner(arguments),
            executable,
            argumentsList ?? [],
            timeout is { } deadline
                ? TimeSpan.FromSeconds(deadline)
                : null,
            new TerminalSnapshotRequest(full, maxCharacters),
            cancellationToken,
            outsideSandbox, ProcessExecution.RunContext(arguments)).ConfigureAwait(false);
    }

    [Description("Returns the current terminal screen.")]
    private async ValueTask<TerminalSnapshotResult> SnapshotAsync(
        AIFunctionArguments arguments,
        [Description("Force a full screen. Otherwise the terminal chooses a full frame or changed rows.")]
        bool? full = null,
        [Description("The maximum characters the frame may carry, from 1 through 1048576. Defaults to the session limit.")]
        int? maxCharacters = null,
        [Description("An opaque session ID returned by terminal_run. Omit to use the default session.")]
        string? sessionId = null,
        [Description("Wait up to the session settle timeout for a newer frame or exit. Omit for an immediate read.")]
        long? afterVersion = null,
        CancellationToken cancellationToken = default)
    {
        ValidateSnapshotRequest(maxCharacters);
        if (afterVersion < 0)
            throw new AgentToolException("terminal_invalid_arguments", "afterVersion must be nonnegative.");
        cancellationToken.ThrowIfCancellationRequested();
        var owner = ProcessExecution.RequireOwner(arguments);
        var request = new TerminalSnapshotRequest(full, maxCharacters);
        return afterVersion is { } version
            ? await _registry.WaitForSnapshotAsync(owner, request, sessionId, version, cancellationToken).ConfigureAwait(false)
            : _registry.Snapshot(owner, request, sessionId);
    }

    [Description("Pastes multi-line text into the terminal.")]
    private async ValueTask<TerminalPasteResult> PasteAsync(
        [Description("The text to paste. May contain newlines; must not contain escape bytes.")]
        string text,
        AIFunctionArguments arguments,
        [Description("Force a full screen. Otherwise the terminal chooses a full frame or changed rows.")]
        bool? full = null,
        [Description("The maximum characters the frame may carry, from 1 through 1048576. Defaults to the session limit.")]
        int? maxCharacters = null,
        [Description("An opaque session ID returned by terminal_run. Omit to use the lazy default session.")]
        string? sessionId = null,
        [Description("Require a successful IDE workspace save before execution.")]
        bool? saveWorkspace = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrEmpty(text))
            throw new AgentToolException("terminal_invalid_arguments", "text is required and cannot be empty.");

        ValidateSnapshotRequest(maxCharacters);
        await PrepareWorkspaceAsync(saveWorkspace, arguments, cancellationToken).ConfigureAwait(false);
        return await _registry.PasteAsync(
            ProcessExecution.RequireOwner(arguments),
            text,
            new TerminalSnapshotRequest(full, maxCharacters),
            sessionId,
            cancellationToken).ConfigureAwait(false);
    }

    [Description("Closes a terminal session.")]
    private async ValueTask<TerminalCloseResult> CloseAsync(
        AIFunctionArguments arguments,
        [Description("An opaque session ID returned by terminal_run. Omit to close the default session.")]
        string? sessionId = null,
        CancellationToken cancellationToken = default)
    {
        return await _registry.CloseAsync(
            ProcessExecution.RequireOwner(arguments),
            sessionId,
            cancellationToken).ConfigureAwait(false);
    }

    [Description("Lists terminal sessions owned by the current Agent session.")]
    private ValueTask<TerminalInfo[]> ListAsync(
        AIFunctionArguments arguments,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return ValueTask.FromResult(_registry.List(ProcessExecution.RequireOwner(arguments)));
    }

    [Description("Sends the terminal interrupt byte (Ctrl-C) to the foreground program.")]
    private async ValueTask<TerminalInterruptResult> InterruptAsync(
        AIFunctionArguments arguments,
        [Description("Force a full screen. Otherwise the terminal chooses a full frame or changed rows.")]
        bool? full = null,
        [Description("The maximum characters the frame may carry, from 1 through 1048576. Defaults to the session limit.")]
        int? maxCharacters = null,
        [Description("An opaque session ID returned by terminal_run. Omit to use the default session.")]
        string? sessionId = null,
        CancellationToken cancellationToken = default)
    {
        ValidateSnapshotRequest(maxCharacters);
        return await _registry.InterruptAsync(
            ProcessExecution.RequireOwner(arguments),
            new TerminalSnapshotRequest(full, maxCharacters),
            sessionId,
            cancellationToken).ConfigureAwait(false);
    }
}

[JsonSourceGenerationOptions(
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(string[]))]
[JsonSerializable(typeof(int?))]
[JsonSerializable(typeof(long?))]
[JsonSerializable(typeof(bool?))]
[JsonSerializable(typeof(TerminalInfo))]
[JsonSerializable(typeof(TerminalInfo[]))]
[JsonSerializable(typeof(TerminalCloseResult))]
[JsonSerializable(typeof(TerminalCursor))]
[JsonSerializable(typeof(TerminalScreenRow))]
[JsonSerializable(typeof(TerminalFrame))]
[JsonSerializable(typeof(TerminalSnapshotResult))]
[JsonSerializable(typeof(TerminalInputResult))]
[JsonSerializable(typeof(TerminalPasteResult))]
[JsonSerializable(typeof(TerminalInterruptResult))]
[JsonSerializable(typeof(TerminalRunResult))]
internal sealed partial class TerminalJsonSerializerContext : JsonSerializerContext;
