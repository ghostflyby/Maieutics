using System.Collections.Frozen;
using System.Text.Json;
using Maieutics.Agent;
using Maieutics.Execution;
using Microsoft.Extensions.AI;

namespace Maieutics;

/// <summary>
///     The approval classification every built-in tool declares to the Agent runtime's approval
///     gate (docs/contracts/permissions-and-sandbox.md §3). The hint is attached through
///     <see cref="AIFunctionFactoryOptions.AdditionalProperties" />, so the gate sees the same
///     provider-neutral shape a plugin or MCP tool publishes. Every built-in tool construction
///     resolves its classification here, and an unlisted name throws at construction time rather
///     than silently reaching the gate unclassified.
/// </summary>
internal static class BuiltInToolClassifications
{
    /// <summary>The tool only reads state.</summary>
    internal static readonly AgentToolClassification ReadOnly = new(ReadOnly: true, Destructive: false);

    /// <summary>The tool changes state without destroying existing data.</summary>
    internal static readonly AgentToolClassification Mutating = new(ReadOnly: false, Destructive: false);

    /// <summary>The tool may destroy data or resources.</summary>
    internal static readonly AgentToolClassification Destructive = new(ReadOnly: false, Destructive: true);

    /// <summary>The classification of every built-in tool the model can call.</summary>
    private static readonly FrozenDictionary<string, AgentToolClassification> ByName =
        new Dictionary<string, AgentToolClassification>(StringComparer.Ordinal)
        {
            // Workspace read surface.
            ["list_directory"] = ReadOnly,
            ["read_text"] = ReadOnly,
            ["search_text"] = ReadOnly,
            ["read_image"] = ReadOnly,

            // External web read. A GET can still reach third-party state and is the only built-in
            // egress the model can initiate, so it is classified non-read-only to let an approval
            // rule name it (read-only tools are exempt from name rules by default).
            ["web_fetch"] = Mutating,

            // Workspace write surface. apply_patch is mutating at the tool level; its
            // per-invocation resolver escalates a patch carrying a file deletion to
            // destructive so the default posture prompts only for the risky call.
            ["write_text"] = Mutating,
            ["edit_text"] = Mutating,
            ["apply_patch"] = Mutating,

            // Durable memory notes.
            ["memory_list"] = ReadOnly,
            ["memory_write"] = Mutating,
            ["memory_delete"] = Destructive,

            // Session presentation state: the model replaces its checklist; no workspace or
            // machine state changes.
            ["update_plan"] = Mutating,

            // Virtual resource and stored-object reads.
            ["list_resources"] = ReadOnly,
            ["object_fetch"] = ReadOnly,

            // Terminal: every command runs under the process sandbox's own launch decision; the
            // tool itself mutates the machine it is pointed at.
            ["terminal_run"] = Mutating,
            ["terminal_input"] = Mutating,
            ["terminal_paste"] = Mutating,
            ["terminal_interrupt"] = Mutating,
            ["terminal_close"] = Mutating,
            ["terminal_snapshot"] = ReadOnly,
            ["terminal_list"] = ReadOnly,

            // Deno REPL sessions and evaluation.
            ["repl_execute"] = Mutating,
            ["repl_create"] = Mutating,
            ["repl_restart"] = Mutating,
            ["repl_close"] = Mutating,
            ["repl_list"] = ReadOnly,

            // Subagent and task plane.
            ["agent_spawn"] = Mutating,
            ["task_wait"] = ReadOnly,
            ["task_cancel"] = Mutating,

            // Script plumbing exposed to the REPL file plane.
            ["workspace_fs_read"] = ReadOnly,
            ["workspace_fs_write"] = Mutating,
            ["workspace_fs_list"] = ReadOnly,

            // Process spawn: the sandbox decides the launch, and an outside-sandbox request has
            // its own single-use approval path.
            ["process_spawn"] = Mutating,

            // IDE language-service surface.
            ["ide_save_all"] = Mutating,
            ["ide_diagnostics"] = ReadOnly,
            ["ide_hover"] = ReadOnly,
            ["ide_navigate"] = ReadOnly,
            ["ide_document_symbols"] = ReadOnly,
            ["ide_workspace_symbols"] = ReadOnly,
            ["ide_rename"] = Mutating,
            ["ide_code_actions"] = ReadOnly,
            ["ide_format_document"] = Mutating,
            ["ide_fs_list"] = ReadOnly,
            ["ide_fs_read"] = ReadOnly,
            ["ide_fs_search"] = ReadOnly,
            ["ide_apply_edit"] = Mutating,
            ["ide_request"] = ReadOnly,

            // IDE debug: configuration/state inspection reads, while starting, mutating
            // breakpoints, controlling, or evaluating code in the debuggee can destroy state.
            ["ide_debug_configurations"] = ReadOnly,
            ["ide_debug_state"] = ReadOnly,
            ["ide_debug_stack"] = ReadOnly,
            ["ide_debug_variables"] = ReadOnly,
            ["ide_debug_start"] = Destructive,
            ["ide_debug_evaluate"] = Destructive,
            ["ide_debug_breakpoints"] = Destructive,
            ["ide_debug_control"] = Destructive
        }.ToFrozenDictionary(StringComparer.Ordinal);

    /// <summary>Every classified built-in tool name.</summary>
    internal static IReadOnlyCollection<string> Names => ByName.Keys;

    /// <summary>Every kernel-owned tool name (classified built-ins plus runtime interaction
    /// and title tools) that MCP and plugin tools must never shadow.</summary>
    internal static FrozenSet<string> ReservedToolNames { get; } = new[]
    {
        "set_task_title",
        AgentRequestFunctions.RequestToolName,
        AgentRequestFunctions.ListToolName,
        AgentRequestFunctions.AnswerToolName
    }.Concat(ByName.Keys).ToFrozenSet(StringComparer.Ordinal);

    /// <summary>Returns the classification one built-in tool must declare.</summary>
    /// <exception cref="InvalidOperationException">The tool is not in the classification table;
    /// adding a model-callable built-in requires classifying it.</exception>
    internal static AgentToolClassification For(string toolName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(toolName);
        return ByName.TryGetValue(toolName, out var classification)
            ? classification
            : throw new InvalidOperationException(
                $"The built-in tool '{toolName}' has no AgentToolClassification; classify it before exposing it.");
    }

    /// <summary>Builds the factory options for one classified built-in tool.</summary>
    internal static AIFunctionFactoryOptions Options(
        string name,
        string description,
        JsonSerializerOptions? serializerOptions = null,
        AgentToolClassificationResolver? resolver = null,
        Func<JsonElement, AgentToolApprovalScope?>? scope = null,
        Func<JsonElement, AgentSessionId?, AgentToolApprovalScope?>? sessionScope = null)
    {
        var properties = Properties(For(name));
        if (name is "process_spawn" or "terminal_run")
            resolver = static arguments => arguments.TryGetProperty("outsideSandbox", out var outside)
                && outside.ValueKind != JsonValueKind.False ? Destructive : null;
        if (sessionScope is not null) properties[AgentToolApprovalScope.ResolverKey] = sessionScope;
        else if (scope is not null) properties[AgentToolApprovalScope.ResolverKey] = scope;
        if (resolver is not null)
            properties[AgentToolClassification.ResolverPropertiesKey] = resolver;
        return new AIFunctionFactoryOptions
        {
            Name = name,
            Description = description,
            SerializerOptions = serializerOptions,
            AdditionalProperties = properties
        };
    }

    /// <summary>The additional-properties payload carrying one classification.</summary>
    internal static AdditionalPropertiesDictionary Properties(AgentToolClassification classification)
    {
        return new AdditionalPropertiesDictionary
        {
            [AgentToolClassification.PropertiesKey] = classification
        };
    }
}
