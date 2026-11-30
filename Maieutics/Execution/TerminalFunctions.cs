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
                "Sends a batch of input lines to the interactive terminal. Each line is either 't <text>' " +
                "for raw text (no escape processing) or 'k <keys>' for key sequences in vim notation, for " +
                "example k <Esc>, k 5<Down>, or k <C-c>. The keys include <CR>, <Esc>, <Tab>, <S-Tab>, <BS>, " +
                "<Del>, <Ins>, <Space>, <Up>, <Down>, <Left>, <Right>, <Home>, <End>, <PageUp>, <PageDown>, " +
                "<F1>-<F12>, C-<letter> controls such as <C-c> and <C-d>, <C-Space> (the NUL byte), and " +
                "M-<letter>/A-<letter> meta keys. To type " +
                "ordinary characters use 't ' lines; to enter ':' in a vim command, send k <Esc> then t :w " +
                "then k <CR> separately. Returns the screen rows that changed since the last frame, plus the " +
                "cursor and whether the program is drawing the alternate screen (vim, less, or a full-screen " +
                "UI). The first call of a session returns the full screen; pass full=true to force a full snapshot. " +
                "For IDE-backed builds/tests set saveWorkspace=true to save all workspace documents before " +
                "sending input; a save failure sends no input."),
            CreateFunction(
                (Func<string, AIFunctionArguments, string[]?, int?, bool?, int?, bool?, bool, CancellationToken, ValueTask<TerminalRunResult>>)
                RunAsync,
                "terminal_run",
                "Starts a PTY session running an executable with arguments and returns its screen. Without " +
                "timeout this creates a persistent interactive session (state 'idle'); pass timeout to run " +
                "the program as a one-shot command. Set outsideSandbox=true to request one-time approval " +
                "for a command that must run outside the sandbox. Such a command cannot receive terminal input. " +
                "A one-shot returns state 'completed' with the exitCode and final frame when " +
                "it finishes in time, or state 'running' with sessionId as a live handle to poll with " +
                "terminal_snapshot, feed input with terminal_input, interrupt with terminal_interrupt, or " +
                "close with terminal_close; a running one-shot also returns taskUri, a " +
                "task://terminal/... resource whose read_text snapshot shows its current status. The " +
                "one-shot session reports 'completed' after the program exits. For IDE-backed builds/tests set " +
                "saveWorkspace=true; all workspace documents must save successfully before the process is started."),
            CreateFunction(
                (Func<AIFunctionArguments, bool?, int?, string?, CancellationToken, ValueTask<TerminalSnapshotResult>>)
                SnapshotAsync,
                "terminal_snapshot",
                "Returns the current terminal screen as the rows that changed since the last frame. Pass " +
                "full=true to get the complete screen. Use this after running commands that print more than " +
                "one screenful, or to re-read the screen after a delay. Requires an existing session: the " +
                "default session is created by the first terminal_input or terminal_paste."),
            CreateFunction(
                (Func<string, AIFunctionArguments, bool?, int?, string?, bool?, CancellationToken, ValueTask<TerminalPasteResult>>)
                PasteAsync,
                "terminal_paste",
                "Pastes multi-line text into the terminal. When the running program has enabled bracketed " +
                "paste (as vim and modern line editors do), the text is wrapped in bracketed-paste markers so " +
                "it is inserted literally without auto-indent mangling or being treated as key presses. " +
                "For IDE-backed builds/tests set saveWorkspace=true; save failure sends no pasted text."),
            CreateFunction(
                (Func<AIFunctionArguments, string?, CancellationToken, ValueTask<TerminalCloseResult>>)CloseAsync,
                "terminal_close",
                "Closes a terminal session, gracefully closing the program and then force-killing it if it " +
                "does not exit. Omit sessionId to close the default session."),
            CreateFunction(
                (Func<AIFunctionArguments, CancellationToken, ValueTask<TerminalInfo[]>>)ListAsync,
                "terminal_list",
                "Lists the terminal sessions owned by the current Agent session as an array of session " +
                "infos, each with sessionId, state, kind, and exitCode."),
            CreateFunction(
                (Func<AIFunctionArguments, bool?, int?, string?, CancellationToken, ValueTask<TerminalInterruptResult>>)
                InterruptAsync,
                "terminal_interrupt",
                "Interrupts the running foreground program (Ctrl-C). An approved one-shot outside the sandbox " +
                "is closed without writing input. Returns the screen after the interrupt settles. Requires an existing session; the default session is " +
                "created by the first terminal_input or terminal_paste.")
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
            new AIFunctionFactoryOptions
            {
                Name = name,
                Description = description,
                SerializerOptions = SerializerOptions
            });
    }

    [Description("Sends a batch of input lines to the interactive terminal.")]
    private async ValueTask<TerminalInputResult> InputAsync(
        [Description("Lines starting with 't ' (raw text) or 'k ' (vim-notation key sequences).")]
        string input,
        AIFunctionArguments arguments,
        [Description("Whether to return the full screen instead of only the changed rows. Defaults to false.")]
        bool? full = null,
        [Description("The maximum characters the frame may carry, from 1 through 1048576. Defaults to the session limit.")]
        int? maxCharacters = null,
        [Description("An opaque session ID returned by terminal_run. Omit to use the lazy default session.")]
        string? sessionId = null,
        [Description("For IDE-backed builds/tests set true: save all dirty workspace documents before starting/sending input. Any save failure prevents execution. Defaults to false.")]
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
        [Description("Whether to return the full screen instead of only the changed rows. Defaults to false.")]
        bool? full = null,
        [Description("The maximum characters the frame may carry, from 1 through 1048576. Defaults to the session limit.")]
        int? maxCharacters = null,
        [Description("For IDE-backed builds/tests set true: save all dirty workspace documents before starting/sending input. Any save failure prevents execution. Defaults to false.")]
        bool? saveWorkspace = null,
        [Description("Request one-time approval to run outside the sandbox. Requires a one-shot timeout.")]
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
    private ValueTask<TerminalSnapshotResult> SnapshotAsync(
        AIFunctionArguments arguments,
        [Description("Whether to return the full screen instead of only the changed rows. Defaults to false.")]
        bool? full = null,
        [Description("The maximum characters the frame may carry, from 1 through 1048576. Defaults to the session limit.")]
        int? maxCharacters = null,
        [Description("An opaque session ID returned by terminal_run. Omit to use the default session.")]
        string? sessionId = null,
        CancellationToken cancellationToken = default)
    {
        try
        {
            ValidateSnapshotRequest(maxCharacters);
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(_registry.Snapshot(
                ProcessExecution.RequireOwner(arguments),
                new TerminalSnapshotRequest(full, maxCharacters),
                sessionId));
        }
        catch (Exception exception)
        {
            return ValueTask.FromException<TerminalSnapshotResult>(exception);
        }
    }

    [Description("Pastes multi-line text into the terminal.")]
    private async ValueTask<TerminalPasteResult> PasteAsync(
        [Description("The text to paste. May contain newlines; must not contain escape bytes.")]
        string text,
        AIFunctionArguments arguments,
        [Description("Whether to return the full screen instead of only the changed rows. Defaults to false.")]
        bool? full = null,
        [Description("The maximum characters the frame may carry, from 1 through 1048576. Defaults to the session limit.")]
        int? maxCharacters = null,
        [Description("An opaque session ID returned by terminal_run. Omit to use the lazy default session.")]
        string? sessionId = null,
        [Description("For IDE-backed builds/tests set true: save all dirty workspace documents before starting/sending input. Any save failure prevents execution. Defaults to false.")]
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
        [Description("Whether to return the full screen instead of only the changed rows. Defaults to false.")]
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
