using System.Globalization;
using System.Text;
using Maieutics.Agent;
using Maieutics.Configuration;
using Maieutics.Execution;
using Maieutics.Mcp;
using Maieutics.Permissions;
using Maieutics.Plugins;
using Maieutics.Providers.ChatGpt;

namespace Maieutics.Commands;

/// <summary>
///     Executes Maieutics command cells (<c>%model</c>, <c>%mcp</c>, <c>%permissions</c>,
///     <c>%plugin</c>, <c>%prompts</c>, <c>%session</c>, <c>%status</c>, <c>%workspace</c>, legacy <c>%maieutics</c>) and renders
///     their markdown answer. This is the shared control surface every frontend adapter
///     delegates to, so command semantics cannot drift between frontends.
///     Unavailable subsystems and expected failures surface as
///     <see cref="MaieuticsCommandException" />.
/// </summary>
internal sealed class MaieuticsCommandExecutor
{
    private readonly MaieuticsAgentSessionManager? _sessionManager;
    private readonly IMaieuticsModelProfileController? _runtimeConfiguration;
    private readonly SessionWorkspaceRouter? _workspaces;
    private readonly MaieuticsStatusProvider? _statusProvider;
    private readonly IMaieuticsMcpController? _mcpController;
    private readonly PluginHostManager? _pluginHosts;
    private readonly PermissionOverrideRegistry? _permissionOverrides;
    private readonly PermissionPolicyAcquirer? _permissionAcquirer;
    private readonly ChatGptAuthService? _chatGptAuth;

    public MaieuticsCommandExecutor(
        MaieuticsAgentSessionManager sessionManager,
        IMaieuticsModelProfileController runtimeConfiguration,
        SessionWorkspaceRouter workspaces,
        MaieuticsStatusProvider statusProvider,
        IMaieuticsMcpController mcpController,
        PluginHostManager pluginHosts,
        PermissionOverrideRegistry permissionOverrides,
        PermissionPolicyAcquirer permissionAcquirer,
        ChatGptAuthService chatGptAuth)
        : this(
            sessionManager,
            runtimeConfiguration,
            workspaces,
            statusProvider,
            mcpController,
            pluginHosts,
            permissionOverrides,
            permissionAcquirer,
            chatGptAuth,
            testing: false)
    {
    }

    internal static MaieuticsCommandExecutor CreateForTesting(
        MaieuticsAgentSessionManager? sessionManager = null,
        IMaieuticsModelProfileController? runtimeConfiguration = null,
        SessionWorkspaceRouter? workspaces = null,
        MaieuticsStatusProvider? statusProvider = null,
        IMaieuticsMcpController? mcpController = null,
        PluginHostManager? pluginHosts = null,
        PermissionOverrideRegistry? permissionOverrides = null,
        PermissionPolicyAcquirer? permissionAcquirer = null,
        ChatGptAuthService? chatGptAuth = null) =>
        new(
            sessionManager,
            runtimeConfiguration,
            workspaces,
            statusProvider,
            mcpController,
            pluginHosts,
            permissionOverrides,
            permissionAcquirer,
            chatGptAuth,
            testing: true);

    private MaieuticsCommandExecutor(
        MaieuticsAgentSessionManager? sessionManager,
        IMaieuticsModelProfileController? runtimeConfiguration,
        SessionWorkspaceRouter? workspaces,
        MaieuticsStatusProvider? statusProvider,
        IMaieuticsMcpController? mcpController,
        PluginHostManager? pluginHosts,
        PermissionOverrideRegistry? permissionOverrides,
        PermissionPolicyAcquirer? permissionAcquirer,
        ChatGptAuthService? chatGptAuth,
        bool testing)
    {
        _ = testing;
        _sessionManager = sessionManager;
        _runtimeConfiguration = runtimeConfiguration;
        _workspaces = workspaces;
        _statusProvider = statusProvider;
        _mcpController = mcpController;
        _pluginHosts = pluginHosts;
        _permissionOverrides = permissionOverrides;
        _permissionAcquirer = permissionAcquirer;
        _chatGptAuth = chatGptAuth;
    }
    internal PluginHostManager? Plugins => _pluginHosts;

    private string? ResolveWorkspaceRoot(AgentSessionId? session) =>
        _workspaces?.TryResolve(session)?.RootPath;

    internal bool IsCommand(string text, AgentSessionId? session = null) => MaieuticsCommandLanguage.IsCommandCell(text) ||
        _pluginHosts?.ForWorkspace(ResolveWorkspaceRoot(session)).FindCommand(text) is not null;

    /// <summary>The command cell's markdown rendering plus whether this execution moved
    /// the foreground session (a switch the calling notebook should follow).</summary>
    internal sealed record MaieuticsCommandAnswer(string Markdown, bool MovedForeground);

    /// <summary>Executes one command cell and returns its markdown rendering. The optional
    /// addressing session scopes session-aware commands (<c>%session current</c>,
    /// <c>%model use/current/reset</c> target that session's override); without it the
    /// foreground/process semantics apply (the session-blind command endpoint).</summary>
    /// <exception cref="MaieuticsCommandException">The text is not a valid command or the
    /// command failed in an expected way.</exception>
    public async Task<MaieuticsCommandAnswer> ExecuteAsync(
        string code,
        AgentSessionId? session,
        CancellationToken cancellationToken)
    {
        var movedForeground = false;
        cancellationToken.ThrowIfCancellationRequested();
        var originalArguments = code.Split((char[]?)null,
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var workspaceRoot = ResolveWorkspaceRoot(session);
        if (_pluginHosts is not null &&
            code.TrimStart().StartsWith('/') &&
            await _pluginHosts.ForWorkspace(workspaceRoot).FindCommandAsync(code, cancellationToken)
                .ConfigureAwait(false) is { } command)
        {
            var input = code.TrimStart()[originalArguments[0].Length..].TrimStart();
            if (input.Length <= 32_000 &&
                await _pluginHosts.ForWorkspace(workspaceRoot).InvokeProviderAsync(command,
                    new("execute", command.Name, input, session?.Value.ToString("N")),
                    cancellationToken).ConfigureAwait(false) is { } reply &&
                PluginHostManager.ProviderField(reply, "markdown", 64_000) is { } markdown)
                return new MaieuticsCommandAnswer(markdown, false);
            throw new MaieuticsCommandException(MaieuticsCommandException.CommandError, "Plugin command unavailable.");
        }
        var arguments = MaieuticsCommandLanguage.NormalizeCommandArguments(originalArguments);
        if (arguments is null)
            throw new MaieuticsCommandException(
                MaieuticsCommandException.CommandError, "Unknown Maieutics command.");

        try
        {
            if (string.Equals(arguments[1], MaieuticsCommandLanguage.Workspace, StringComparison.OrdinalIgnoreCase))
            {
                var pathTokenCount = originalArguments[0].Equals(
                    MaieuticsCommandLanguage.LegacyRoot,
                    StringComparison.OrdinalIgnoreCase)
                    ? 3
                    : 2;
                return new MaieuticsCommandAnswer(
                    ExecuteWorkspaceCommand(code, arguments, pathTokenCount, session), MovedForeground: false);
            }

            if (string.Equals(arguments[1], MaieuticsCommandLanguage.Auth, StringComparison.OrdinalIgnoreCase))
            {
                var markdown = await ExecuteAuthCommandAsync(arguments, cancellationToken).ConfigureAwait(false);
                return new MaieuticsCommandAnswer(markdown, MovedForeground: false);
            }

            if (string.Equals(arguments[1], MaieuticsCommandLanguage.Model, StringComparison.OrdinalIgnoreCase))
            {
                var markdown = await ExecuteModelCommandAsync(arguments, session, cancellationToken).ConfigureAwait(false);
                return new MaieuticsCommandAnswer(markdown, MovedForeground: false);
            }

            if (string.Equals(arguments[1], MaieuticsCommandLanguage.Mcp, StringComparison.OrdinalIgnoreCase))
                return new MaieuticsCommandAnswer(ExecuteMcpCommand(arguments, session), MovedForeground: false);

            if (string.Equals(arguments[1], MaieuticsCommandLanguage.Plugin, StringComparison.OrdinalIgnoreCase))
            {
                var markdown = await ExecutePluginCommandAsync(arguments, session, cancellationToken).ConfigureAwait(false);
                return new MaieuticsCommandAnswer(markdown, MovedForeground: false);
            }

            if (string.Equals(arguments[1], MaieuticsCommandLanguage.Prompts, StringComparison.OrdinalIgnoreCase))
            {
                if (arguments.Length != 2)
                    throw new MaieuticsCommandException(
                        MaieuticsCommandException.CommandError, "The prompts command does not accept arguments.");
                return new MaieuticsCommandAnswer(ExecutePromptsCommand(session), MovedForeground: false);
            }

            if (string.Equals(arguments[1], MaieuticsCommandLanguage.Status, StringComparison.OrdinalIgnoreCase))
            {
                var markdown = await ExecuteStatusCommandAsync(arguments, session, cancellationToken).ConfigureAwait(false);
                return new MaieuticsCommandAnswer(markdown, MovedForeground: false);
            }

            if (string.Equals(arguments[1], MaieuticsCommandLanguage.Permissions, StringComparison.OrdinalIgnoreCase))
                return new MaieuticsCommandAnswer(
                    ExecutePermissionsCommand(arguments, session),
                    MovedForeground: false);

            if (string.Equals(arguments[1], MaieuticsCommandLanguage.Session, StringComparison.OrdinalIgnoreCase))
            {
                if (_sessionManager is null)
                    throw new MaieuticsCommandException(
                        MaieuticsCommandException.Unavailable, "Session commands are not available in this host.");

                if (arguments.Length == 3 &&
                    string.Equals(arguments[2], MaieuticsCommandLanguage.Compact, StringComparison.OrdinalIgnoreCase))
                    return new MaieuticsCommandAnswer(
                        await CompactSessionAsync(_sessionManager, session, cancellationToken).ConfigureAwait(false),
                        MovedForeground: false);

                var titleTokenCount = originalArguments[0].Equals(
                    MaieuticsCommandLanguage.LegacyRoot,
                    StringComparison.OrdinalIgnoreCase)
                    ? 4
                    : 3;
                var markdown = ExecuteSessionCommand(code, arguments, titleTokenCount, session, ref movedForeground);
                return new MaieuticsCommandAnswer(markdown, movedForeground);
            }

            throw new MaieuticsCommandException(
                MaieuticsCommandException.CommandError, "Unknown Maieutics command.");
        }
        catch (Exception exception) when (exception is ArgumentException or IOException or
                                              UnauthorizedAccessException or NotSupportedException)
        {
            throw new MaieuticsCommandException(
                MaieuticsCommandException.CommandError, exception.Message);
        }
    }

    private async Task<string> ExecuteModelCommandAsync(
        string[] arguments,
        AgentSessionId? session,
        CancellationToken cancellationToken)
    {
        if (_runtimeConfiguration is null)
            throw new MaieuticsCommandException(
                MaieuticsCommandException.Unavailable, "Model profile commands are not available in this host.");

        if (arguments.Length == 2 ||
            (arguments.Length == 3 &&
             string.Equals(arguments[2], MaieuticsCommandLanguage.Current, StringComparison.OrdinalIgnoreCase)))
            return RenderCurrent(_runtimeConfiguration.GetModelProfileSelection(), session);

        if (arguments.Length >= 3 &&
            string.Equals(arguments[2], MaieuticsCommandLanguage.Available, StringComparison.OrdinalIgnoreCase))
        {
            var refresh = arguments.Contains(MaieuticsCommandLanguage.RefreshFlag,
                StringComparer.OrdinalIgnoreCase);
            var sourceId = arguments.FirstOrDefault(arg =>
                !string.Equals(arg, MaieuticsCommandLanguage.RefreshFlag, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(arg, MaieuticsCommandLanguage.LegacyRoot, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(arg, MaieuticsCommandLanguage.Model, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(arg, MaieuticsCommandLanguage.Available, StringComparison.OrdinalIgnoreCase));
            var groups = await _runtimeConfiguration.GetDiscoveredModelsAsync(
                sourceId, refresh, cancellationToken).ConfigureAwait(false);
            return RenderAvailable(groups, _runtimeConfiguration.GetModelProfileSelection());
        }

        if (arguments.Length == 3 &&
            string.Equals(arguments[2], MaieuticsCommandLanguage.List, StringComparison.OrdinalIgnoreCase))
            return RenderList(_runtimeConfiguration.GetModelProfileSelection());

        if (arguments.Length == 4 &&
            string.Equals(arguments[2], MaieuticsCommandLanguage.Use, StringComparison.OrdinalIgnoreCase))
        {
            if (session is { } addressed)
            {
                // Session-scoped: only this session's next turns run on the profile.
                _sessionManager?.SetProfileOverride(addressed, arguments[3]);
            }
            else
            {
                await _runtimeConfiguration.SelectModelProfileAsync(arguments[3], cancellationToken).ConfigureAwait(false);
            }

            return RenderCurrent(_runtimeConfiguration.GetModelProfileSelection(), session);
        }

        if (arguments.Length == 3 &&
            string.Equals(arguments[2], MaieuticsCommandLanguage.Reset, StringComparison.OrdinalIgnoreCase))
        {
            if (session is { } addressed)
            {
                _sessionManager?.SetProfileOverride(addressed, null);
            }
            else
            {
                _runtimeConfiguration.ResetModelProfile();
            }

            return RenderCurrent(_runtimeConfiguration.GetModelProfileSelection(), session);
        }

        throw new MaieuticsCommandException(
            MaieuticsCommandException.CommandError, "Unknown model command or invalid arguments.");
    }

    private string ExecuteMcpCommand(string[] arguments, AgentSessionId? session)
    {
        if (_mcpController is null)
            throw new MaieuticsCommandException(
                MaieuticsCommandException.Unavailable, "MCP commands are not available in this host.");

        if (arguments.Length == 3 &&
            string.Equals(arguments[2], MaieuticsCommandLanguage.List, StringComparison.OrdinalIgnoreCase))
            return RenderMcpList(_mcpController.GetMcpServers(ResolveWorkspaceRoot(session)));

        throw new MaieuticsCommandException(
            MaieuticsCommandException.CommandError, "Unknown MCP command or invalid arguments.");
    }

    /// <summary>The plugin approval commands (ADR 0037): <c>%plugin list</c> renders every
    /// discovered plugin's approval state with the requested-versus-approved grant summary;
    /// <c>%plugin approve/revoke &lt;id&gt;</c> persist and apply the decision.</summary>
    private async Task<string> ExecutePluginCommandAsync(
        string[] arguments,
        AgentSessionId? session,
        CancellationToken cancellationToken)
    {
        if (_pluginHosts is null)
            throw new MaieuticsCommandException(
                MaieuticsCommandException.Unavailable, "Plugin commands are not available in this host.");

        var scoped = _pluginHosts.ForWorkspace(ResolveWorkspaceRoot(session));

        if (arguments.Length == 2 ||
            (arguments.Length == 3 &&
             string.Equals(arguments[2], MaieuticsCommandLanguage.List, StringComparison.OrdinalIgnoreCase)))
            return RenderPluginList(
                await scoped.ListPluginApprovalsAsync(cancellationToken).ConfigureAwait(false),
                scoped);

        if (arguments.Length == 4 &&
            string.Equals(arguments[2], MaieuticsCommandLanguage.Review, StringComparison.OrdinalIgnoreCase))
        {
            var review = await scoped.ReviewDeclarationAsync(arguments[3], cancellationToken).ConfigureAwait(false) ??
                         throw new MaieuticsCommandException(
                             MaieuticsCommandException.CommandError,
                             $"No discovered plugin has id '{arguments[3]}'.");
            return RenderPluginReview(review);
        }

        if (arguments.Length == 4 &&
            (string.Equals(arguments[2], MaieuticsCommandLanguage.Approve, StringComparison.OrdinalIgnoreCase) ||
             string.Equals(arguments[2], MaieuticsCommandLanguage.Revoke, StringComparison.OrdinalIgnoreCase)))
        {
            var approving = string.Equals(
                arguments[2],
                MaieuticsCommandLanguage.Approve,
                StringComparison.OrdinalIgnoreCase);
            try
            {
                return approving
                    ? await scoped.ApproveAsync(arguments[3], cancellationToken).ConfigureAwait(false)
                    : await scoped.RevokeAsync(arguments[3], cancellationToken).ConfigureAwait(false);
            }
            catch (InvalidOperationException exception)
            {
                throw new MaieuticsCommandException(MaieuticsCommandException.CommandError, exception.Message);
            }
        }

        throw new MaieuticsCommandException(
            MaieuticsCommandException.CommandError,
            "Unknown plugin command; expected list, review <id>, approve <id>, or revoke <id>.");
    }

    private static string RenderPluginList(
        IReadOnlyList<PluginApprovalInfo> plugins,
        PluginHostManager.WorkspaceView scoped)
    {
        if (plugins.Count == 0) return "### Plugins\n\nNo plugins are discovered.";

        var output = new StringBuilder("### Plugins\n\n");
        foreach (var plugin in plugins)
        {
            output.Append("- ")
                .Append(MarkdownText.CodeSpan(plugin.PluginId))
                .Append(" (")
                .Append(string.IsNullOrWhiteSpace(plugin.Name) ? plugin.PluginId : plugin.Name)
                .Append(") — ")
                .Append(MarkdownText.CodeSpan(StateName(plugin.State)))
                .Append(", ")
                .Append(plugin.WorkerCount)
                .Append(" worker(s)");
            if (plugin is { State: PluginApprovalState.Approved, RequestedFingerprint.Length: >= 8 })
                output.Append(", fingerprint ")
                    .Append(MarkdownText.CodeSpan(plugin.RequestedFingerprint[..8]));
            else if (plugin.State != PluginApprovalState.BuiltIn && plugin.RequestedFingerprint.Length >= 8)
                output.Append(", requested ")
                    .Append(MarkdownText.CodeSpan(plugin.RequestedFingerprint[..8]));

            output.AppendLine();
            if (scoped.ReviewDeclaration(plugin.PluginId) is { } review)
            {
                var observations = review.Proposed
                    .Where(static item => item.Kind is "observation" or "toolResultTransformFailurePolicy")
                    .Select(static item => item.Kind == "observation" ? item.Name : item.Value ?? item.Name)
                    .ToArray();
                if (observations.Length > 0)
                    output.Append("  - inspections: ")
                        .Append(MarkdownText.PlainText(string.Join(", ", observations)))
                        .AppendLine();
                foreach (var diagnostic in review.Proposed.Where(static item =>
                             item.Kind == "compatibilityDiagnostic"))
                    output.Append("  - diagnostic: ")
                        .Append(MarkdownText.PlainText(diagnostic.Value ?? diagnostic.Name))
                        .AppendLine();
            }
            if (scoped.GetPluginRecommendations() is { Count: > 0 } recommendations)
            {
                foreach (var recommendation in recommendations)
                    output.Append("  - recommended: ")
                        .Append(MarkdownText.CodeSpan(recommendation.Name))
                        .Append(" (")
                        .Append(MarkdownText.CodeSpan(recommendation.Source))
                        .Append(recommendation.Ref is { Length: > 0 } reference
                            ? ", pinned " + MarkdownText.CodeSpan(reference)
                            : string.Empty)
                        .Append(") — ")
                        .Append(recommendation.Installed
                            ? recommendation.Approved ? "installed and approved" : "installed, pending approval"
                            : "not installed")
                        .AppendLine();
            }

            switch (plugin.State)
            {
                case PluginApprovalState.PendingApproval:
                    output.Append("  - requested: ")
                        .Append(MarkdownText.PlainText(RenderGrantSummary(plugin.RequestedGrants)))
                        .AppendLine();
                    if (plugin.ApprovedGrants is { } approved)
                        output.Append("  - approved (stale): ")
                            .Append(MarkdownText.PlainText(RenderGrantSummary(approved)))
                            .AppendLine(" — the declarations changed since approval");
                    else
                        output.Append("  - approve with ")
                            .Append(MarkdownText.CodeSpan($"%plugin approve {plugin.PluginId}"))
                            .AppendLine();
                    break;
                case PluginApprovalState.BlockedByDependency:
                    output.Append("  - a transitive dependency is pending approval; approving it reactivates this plugin")
                        .AppendLine();
                    break;
            }
        }

        return output.ToString();
    }

    private static string RenderPluginReview(PluginDeclarationReview review)
    {
        var output = new StringBuilder("### Plugin review\n\n");
        output.Append("- Plugin: ")
            .Append(MarkdownText.CodeSpan(review.Id))
            .Append(" (")
            .Append(MarkdownText.PlainText(review.Name))
            .AppendLine(")")
            .Append("- State: ")
            .Append(MarkdownText.CodeSpan(StateName(review.State)))
            .AppendLine()
            .Append("- Proposed fingerprint: ")
            .Append(MarkdownText.CodeSpan(review.Fingerprint))
            .AppendLine()
            .Append("- Approved fingerprint: ")
            .Append(review.ApprovedFingerprint is { Length: > 0 } approved
                ? MarkdownText.CodeSpan(approved)
                : "none")
            .AppendLine()
            .AppendLine()
            .AppendLine("#### Proposed declarations");
        RenderReviewItems(output, review.Proposed);
        output.AppendLine().AppendLine("#### Approved declarations");
        if (review.Approved is { Length: > 0 } items) RenderReviewItems(output, items);
        else output.AppendLine("No approved declaration record exists.");
        return output.ToString();
    }

    private static void RenderReviewItems(StringBuilder output, IReadOnlyList<PluginDeclarationReviewItem> items)
    {
        foreach (var item in items)
            output.Append("- ")
                .Append(MarkdownText.CodeSpan(item.Kind))
                .Append(' ')
                .Append(MarkdownText.CodeSpan(item.Name))
                .Append(item.Value is { Length: > 0 } value
                    ? " — " + MarkdownText.PlainText(value)
                    : string.Empty)
                .AppendLine();
    }

    private string ExecutePromptsCommand(AgentSessionId? session)
    {
        if (_sessionManager is null)
            throw new MaieuticsCommandException(
                MaieuticsCommandException.Unavailable, "Prompt orchestration is not available in this host.");

        var sessionId = session ?? _sessionManager.Id;
        return PromptOrchestrationRenderer.Render(
            _sessionManager.PromptOrchestrator.DescribeContributors(),
            _sessionManager.PromptReports.Get(sessionId),
            sessionId);
    }

    private static string StateName(PluginApprovalState state)
    {
        return state switch
        {
            PluginApprovalState.Exempt => "exempt",
            PluginApprovalState.Approved => "approved",
            PluginApprovalState.BuiltIn => "built-in",
            PluginApprovalState.PendingApproval => "pending approval",
            PluginApprovalState.BlockedByDependency => "blocked by dependency",
            _ => throw new ArgumentOutOfRangeException(nameof(state), state, "Unknown plugin approval state.")
        };
    }

    /// <summary>One line summarizing which kinds carry grants (<c>env=all</c>,
    /// <c>read=/a,/b</c>); kinds without grants are omitted.</summary>
    private static string RenderGrantSummary(PluginPermissionGrants grants)
    {
        var parts = new List<string>();
        Add("env", grants.Env);
        Add("net", grants.Net);
        Add("read", grants.Read);
        Add("write", grants.Write);
        Add("run", grants.Run);
        Add("ffi", grants.Ffi);
        Add("sys", grants.Sys);
        Add("import", grants.Import);
        return parts.Count == 0 ? "no permission grants" : string.Join("; ", parts);

        void Add(string kind, PluginPermissionGrant grant)
        {
            if (grant.AllowAll) parts.Add($"{kind}=all");
            else if (grant.Values.Count > 0) parts.Add($"{kind}={string.Join(",", grant.Values)}");
        }
    }

    private string ExecuteWorkspaceCommand(string code, string[] arguments, int pathTokenCount, AgentSessionId? session)
    {
        if (_workspaces is null)
            throw new MaieuticsCommandException(
                MaieuticsCommandException.Unavailable, "Workspace commands are not available in this host.");

        var targetSession = session ?? _sessionManager?.Id;
        var workspace = _workspaces.Resolve(targetSession);
        if (arguments.Length == 2 ||
            (arguments.Length == 3 && string.Equals(
                arguments[2],
                MaieuticsCommandLanguage.Current,
                StringComparison.OrdinalIgnoreCase)))
        {
            return RenderWorkspace(workspace.Capture());
        }

        if (arguments.Length >= 4 &&
            string.Equals(arguments[2], MaieuticsCommandLanguage.Open, StringComparison.OrdinalIgnoreCase))
        {
            var remainder = GetRemainderAfterTokens(code, pathTokenCount);
            var (path, alias) = SplitOpenAlias(remainder);
            if (path.Length == 0 || path.IndexOfAny(['\r', '\n']) >= 0)
                throw new ArgumentException("A single-line workspace path is required.");

            return RenderWorkspace(workspace.OpenLink(path, alias));
        }

        if (arguments.Length == 4 &&
            string.Equals(arguments[2], MaieuticsCommandLanguage.Close, StringComparison.OrdinalIgnoreCase))
        {
            return RenderWorkspace(workspace.CloseLink(arguments[3]));
        }

        throw new MaieuticsCommandException(
            MaieuticsCommandException.CommandError, "Unknown workspace command or invalid arguments.");
    }

    /// <summary>Splits a trailing <c> as &lt;alias&gt;</c> off the open command's raw
    /// remainder, preserving interior whitespace in the path part.</summary>
    private static (string Path, string? Alias) SplitOpenAlias(string remainder)
    {
        var tokens = remainder.Split(
            (char[]?)null,
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (tokens.Length < 2 ||
            !string.Equals(tokens[^2], "as", StringComparison.OrdinalIgnoreCase))
            return (remainder, null);

        var index = remainder.Length;
        for (var token = 1; token <= 2; token++)
        {
            while (index > 0 && char.IsWhiteSpace(remainder[index - 1])) index--;

            index -= tokens[^token].Length;
        }

        while (index > 0 && char.IsWhiteSpace(remainder[index - 1])) index--;

        return (remainder[..index], tokens[^1]);
    }

    // The parameter exists to reject unexpected arguments — the precondition is the
    // status command's whole use of it.
    // ReSharper disable once ParameterOnlyUsedForPreconditionCheck.Local
    private async Task<string> ExecuteStatusCommandAsync(
        string[] arguments,
        AgentSessionId? session,
        CancellationToken cancellationToken)
    {
        if (arguments.Length != 2)
            throw new MaieuticsCommandException(
                MaieuticsCommandException.CommandError, "The status command does not accept arguments.");

        if (_statusProvider is null)
            throw new MaieuticsCommandException(
                MaieuticsCommandException.Unavailable, "Status is not available in this host.");

        var snapshot = await _statusProvider.CaptureAsync(session, cancellationToken).ConfigureAwait(false);
        return MaieuticsStatusRenderer.Render(snapshot);
    }

    /// <summary>Executes the <c>%permissions</c> family (ADR 0018 Phase 5 session overrides —
    /// the layer that had no reachable setter): <c>current</c> renders the session's composed
    /// policy, <c>allow</c>/<c>deny</c> accumulate patterns into the session's override layer,
    /// and <c>clear</c> drops it. Overrides never persist and die with the process. Patterns keep
    /// their <c>${env.*}</c>/<c>${var.*}</c> tokens unexpanded here — every acquisition expands
    /// them — but the merged layer is composed once immediately so an empty, stray-<c>*</c>,
    /// comma-bearing, or unresolvable pattern fails the command instead of a later launch.</summary>
    private string ExecutePermissionsCommand(string[] arguments, AgentSessionId? session)
    {
        if (_permissionOverrides is null || _permissionAcquirer is null)
            throw new MaieuticsCommandException(
                MaieuticsCommandException.Unavailable, "Permission commands are not available in this host.");

        PermissionPreset preset;
        try
        {
            preset = _permissionAcquirer.Preset;
        }
        catch (PermissionException exception)
        {
            throw new MaieuticsCommandException(MaieuticsCommandException.CommandError, exception.Message);
        }

        if (arguments.Length == 2 ||
            (arguments.Length == 3 && string.Equals(
                arguments[2],
                MaieuticsCommandLanguage.Current,
                StringComparison.OrdinalIgnoreCase)))
            return RenderPermissions(
                _permissionAcquirer.Acquire(PermissionLayer.Empty, session),
                session,
                preset);

        if (arguments.Length == 3 &&
            string.Equals(arguments[2], MaieuticsCommandLanguage.Clear, StringComparison.OrdinalIgnoreCase))
        {
            if (session is not { } cleared)
                throw new MaieuticsCommandException(
                    MaieuticsCommandException.CommandError,
                    "The permissions clear command requires an addressing session.");

            _permissionOverrides.Clear(cleared);
            return RenderPermissions(_permissionAcquirer.Acquire(PermissionLayer.Empty, session), session, preset);
        }

        var isAllow = string.Equals(arguments[2], MaieuticsCommandLanguage.Allow, StringComparison.OrdinalIgnoreCase);
        var isDeny = string.Equals(arguments[2], MaieuticsCommandLanguage.Deny, StringComparison.OrdinalIgnoreCase);
        if (isAllow || isDeny)
        {
            if (session is not { } addressed)
                throw new MaieuticsCommandException(
                    MaieuticsCommandException.CommandError,
                    "The permissions allow/deny commands require an addressing session.");
            if (arguments.Length < 5)
                throw new MaieuticsCommandException(
                    MaieuticsCommandException.CommandError,
                    "Usage: %permissions allow|deny <kind> <pattern> [...]");

            if (!PermissionKinds.TryParse(arguments[3], out var kind))
                throw new MaieuticsCommandException(
                    MaieuticsCommandException.CommandError,
                    $"'{arguments[3]}' is not a permission kind " +
                    "(read, write, net, env, run, ffi, sys, import, instructions).");

            // Path-kind patterns must anchor: every gate judges absolute physical paths, so a
            // relative pattern would compose into a silently dead rule (run/net/env keep bare
            // values — command names, hosts, variable names).
            if (PermissionKinds.IsFilePathKind(kind))
                foreach (var pattern in arguments[4..])
                {
                    if (Path.IsPathRooted(pattern) || pattern.StartsWith("${", StringComparison.Ordinal))
                        continue;
                    throw new MaieuticsCommandException(
                        MaieuticsCommandException.CommandError,
                        $"The {arguments[3]} pattern '{pattern}' is relative; path patterns must be " +
                        "absolute or use a ${env.*}/${var.*} token (for example ${var.workspace}/docs).");
                }

            var current = _permissionOverrides.TryGet(addressed) ?? PermissionLayer.Empty;
            var delta = new PermissionLayer
            {
                Kinds = new Dictionary<PermissionKind, PermissionKindRules>
                {
                    [kind] = isAllow
                        ? new PermissionKindRules { Allow = [.. arguments[4..]] }
                        : new PermissionKindRules { Deny = [.. arguments[4..]] }
                }
            };
            EffectivePolicy composed;
            try
            {
                // The passthrough merge validates shape (empty, stray '*', comma); the
                // acquisition below resolves every token so a bad variable fails here.
                composed = PermissionLayerStore.Build([current, delta], VariableTable.Expanded);
                _permissionAcquirer.Acquire(new PermissionLayer { Kinds = composed.Kinds }, addressed);
            }
            catch (PermissionException exception)
            {
                throw new MaieuticsCommandException(MaieuticsCommandException.CommandError, exception.Message);
            }

            _permissionOverrides.Set(addressed, new PermissionLayer { Kinds = composed.Kinds });
            return RenderPermissions(_permissionAcquirer.Acquire(PermissionLayer.Empty, session), session, preset);
        }

        throw new MaieuticsCommandException(
            MaieuticsCommandException.CommandError,
            "Usage: %permissions current | allow <kind> <pattern> [...] | deny <kind> <pattern> [...] | clear");
    }

    private static string RenderPermissions(
        EffectivePolicy policy,
        AgentSessionId? session,
        PermissionPreset preset)
    {
        var builder = new StringBuilder("Effective permissions");
        if (session is { } addressed) builder.Append($" (session {addressed.Value.ToString("N")[..8]}…)");
        builder.AppendLine(":");
        builder.AppendLine($"- preset: {PermissionPresets.GetName(preset)}");

        foreach (var kind in Enum.GetValues<PermissionKind>())
        {
            var rules = policy.For(kind);
            if (rules is { AllowAll: false, DenyAll: false, Allow.Count: 0, Deny.Count: 0 })
                continue;

            builder.Append("- ").Append(PermissionKinds.GetName(kind)).Append(": ");
            var parts = new List<string>();
            if (rules.AllowAll) parts.Add("allow-all");
            else if (rules.Allow.Count > 0) parts.Add("allow " + string.Join(", ", rules.Allow));
            if (rules.DenyAll) parts.Add("deny-all");
            else if (rules.Deny.Count > 0) parts.Add("deny " + string.Join(", ", rules.Deny));
            builder.AppendLine(string.Join("; ", parts));
        }

        return builder.ToString().TrimEnd();
    }

    private static async Task<string> CompactSessionAsync(
        MaieuticsAgentSessionManager manager,
        AgentSessionId? session,
        CancellationToken cancellationToken)
    {
        try
        {
            var result = await manager
                .CompactSessionHistoryAsync(session ?? manager.Id, "command", cancellationToken)
                .ConfigureAwait(false);
            if (result.SummarizedTurns == 0)
                return $"**Context** — no older turns to compact; {result.RetainedTurns} turn(s) remain for replay.";

            return $"**Context** — summarized {result.SummarizedTurns} older turn(s) into {result.SummaryCharacters} " +
                   $"characters; {result.RetainedTurns} turn(s) remain for replay. " +
                   "The raw turns stay in the transcript store for audit and export.";
        }
        catch (AgentException exception)
        {
            throw new MaieuticsCommandException(MaieuticsCommandException.CommandError, exception.Message);
        }
    }

    private string ExecuteSessionCommand(
        string code,
        string[] arguments,
        int titleTokenCount,
        AgentSessionId? session,
        ref bool movedForeground)
    {
        if (_sessionManager is null)
            throw new MaieuticsCommandException(
                MaieuticsCommandException.Unavailable, "Session commands are not available in this host.");

        if (arguments.Length == 2 ||
            (arguments.Length == 3 && string.Equals(
                arguments[2],
                MaieuticsCommandLanguage.Current,
                StringComparison.OrdinalIgnoreCase)))
            return session is { } addressed
                ? RenderSessionFor(_sessionManager, addressed)
                : RenderSession(_sessionManager);

        if (arguments.Length == 3 &&
            string.Equals(arguments[2], MaieuticsCommandLanguage.List, StringComparison.OrdinalIgnoreCase))
            return RenderStoredSessions(_sessionManager);

        if (arguments.Length == 3 &&
            string.Equals(arguments[2], MaieuticsCommandLanguage.New, StringComparison.OrdinalIgnoreCase))
        {
            _sessionManager.StartNew();
            movedForeground = true;
            return RenderSession(_sessionManager);
        }

        if (arguments.Length >= 5 &&
            string.Equals(arguments[2], MaieuticsCommandLanguage.Rename, StringComparison.OrdinalIgnoreCase))
        {
            var sessionId = ResolveStoredSessionId(_sessionManager, arguments[3]);
            var title = GetRemainderAfterTokens(code, titleTokenCount);
            string? stored;
            try
            {
                stored = _sessionManager.SetTitle(sessionId, title);
            }
            catch (ArgumentException exception)
            {
                throw new MaieuticsCommandException(
                    MaieuticsCommandException.CommandError, exception.Message);
            }

            var prefix = sessionId.Value.ToString("N")[..12];
            return stored is null
                ? $"**Session** `{prefix}` — title cleared."
                : $"**Session** `{prefix}` — renamed to \"{stored}\".";
        }

        if (arguments.Length == 4 &&
            string.Equals(arguments[2], MaieuticsCommandLanguage.Resume, StringComparison.OrdinalIgnoreCase))
        {
            var sessionId = ResolveStoredSessionId(_sessionManager, arguments[3]);
            try
            {
                _sessionManager.Resume(sessionId);
                movedForeground = true;
            }
            catch (AgentException exception)
            {
                throw new MaieuticsCommandException(
                    MaieuticsCommandException.CommandError, exception.Message);
            }

            return RenderSession(_sessionManager);
        }

        if (arguments.Length == 5 &&
            string.Equals(arguments[2], MaieuticsCommandLanguage.Fork, StringComparison.OrdinalIgnoreCase))
        {
            var sessionId = ResolveStoredSessionId(_sessionManager, arguments[3]);
            var forkPointSeq = ResolveForkPointSeq(_sessionManager, sessionId, arguments[4]);
            try
            {
                var forkId = _sessionManager.Fork(sessionId, forkPointSeq);
                movedForeground = true;
                return $"**Session** `{forkId.Value.ToString("N")[..12]}` — forked from `{sessionId.Value.ToString("N")[..12]}` " +
                       $"at turn {forkPointSeq + 1} and made active.";
            }
            catch (AgentException exception)
            {
                throw new MaieuticsCommandException(
                    MaieuticsCommandException.CommandError, exception.Message);
            }
        }

        if (arguments.Length is 3 or 4 &&
            string.Equals(arguments[2], MaieuticsCommandLanguage.Gc, StringComparison.OrdinalIgnoreCase))
        {
            var graceHours = 24;
            if (arguments.Length == 4 &&
                (!int.TryParse(arguments[3], out graceHours) || graceHours < 0))
                throw new MaieuticsCommandException(
                    MaieuticsCommandException.CommandError,
                    "The GC grace period must be a non-negative number of hours.");

            return RenderGc(_sessionManager, graceHours);
        }

        if (arguments.Length == 3 &&
            string.Equals(arguments[2], MaieuticsCommandLanguage.Repair, StringComparison.OrdinalIgnoreCase))
        {
            var links = _sessionManager.RepairObjectView();
            return $"**View** ensured {links} object link(s) under view/sessions.";
        }

        throw new MaieuticsCommandException(
            MaieuticsCommandException.CommandError, "Unknown session command or invalid arguments.");
    }

    private static string RenderGc(MaieuticsAgentSessionManager manager, int graceHours)
    {
        var removed = manager.PruneObjects(TimeSpan.FromHours(graceHours));
        return $"**GC** removed {removed} unreferenced object(s) (grace {graceHours} h).";
    }

    /// <summary>Interprets a <c>%session fork</c> point token: an integer is the number of the
    /// source's committed turns the fork keeps; anything else must be a run id, resolved to
    /// the index of the committed turn it produced (the fork re-runs that turn).</summary>
    private static int ResolveForkPointSeq(
        MaieuticsAgentSessionManager manager,
        AgentSessionId sessionId,
        string token)
    {
        if (int.TryParse(token, out var seq)) return seq;

        if (!Guid.TryParseExact(token, "N", out var runGuid) && !Guid.TryParse(token, out runGuid))
            throw new MaieuticsCommandException(
                MaieuticsCommandException.CommandError,
                "The fork point must be a turn number or a run id.");

        var transcript = manager.LoadStoredTranscript(sessionId);
        if (transcript is null)
            throw new MaieuticsCommandException(
                MaieuticsCommandException.CommandError, $"No stored session matches '{sessionId.Value.ToString("N")[..12]}'.");

        var runId = new AgentRunId(runGuid);
        for (var index = 0; index < transcript.Turns.Length; index++)
        {
            if (transcript.Turns[index].RunId == runId) return index;
        }

        throw new MaieuticsCommandException(
            MaieuticsCommandException.CommandError,
            $"No committed turn matches run '{token}'.");
    }

    private static AgentSessionId ResolveStoredSessionId(MaieuticsAgentSessionManager manager, string input)
    {
        if (Guid.TryParse(input, out var parsed)) return new AgentSessionId(parsed);

        var matches = manager.ListStoredSessions()
            .Where(session => session.Id.Value.ToString("N").StartsWith(input, StringComparison.OrdinalIgnoreCase))
            .ToArray();
        return matches.Length switch
        {
            1 => matches[0].Id,
            0 => throw new MaieuticsCommandException(
                MaieuticsCommandException.CommandError, $"No stored session matches '{input}'."),
            _ => throw new MaieuticsCommandException(
                MaieuticsCommandException.CommandError,
                $"'{input}' matches multiple stored sessions; use a longer prefix.")
        };
    }

    private static string RenderSession(MaieuticsAgentSessionManager manager)
    {
        var turns = manager.GetTranscriptSnapshot().Turns.Length;
        var persistence = manager.PersistenceEnabled ? "enabled" : "disabled";
        return $"**Session** `{manager.Id.Value.ToString("N")}` — {turns} turn(s) in memory · persistence {persistence}.";
    }

    /// <summary>Renders one addressed session (the <c>%session current</c> form inside a
    /// session-addressed cell): the conversation that cell belongs to, not the process
    /// foreground.</summary>
    private string RenderSessionFor(MaieuticsAgentSessionManager manager, AgentSessionId addressed)
    {
        var turns = manager.Resolve(addressed).GetTranscriptSnapshot().Turns.Length;
        var persistence = manager.PersistenceEnabled ? "enabled" : "disabled";
        var suffix = manager.GetProfileOverride(addressed) is { } profile
            ? $" · model override `{profile}`"
            : "";
        return $"**Session** `{addressed.Value.ToString("N")}` — {turns} turn(s) in memory · persistence {persistence}{suffix}.";
    }

    private static string RenderStoredSessions(MaieuticsAgentSessionManager manager)
    {
        if (!manager.PersistenceEnabled)
            return "Transcript persistence is disabled (`--ephemeral` sets `Maieutics:Agent:Persistence:Enabled=false`).";

        var sessions = manager.ListStoredSessions();
        if (sessions.Count == 0) return "No stored sessions yet.";

        var builder = new StringBuilder();
        builder.AppendLine("| Session | Title | Turns | Created (UTC) | Last activity (UTC) |");
        builder.Append("|---|---|---:|---|---|");
        foreach (var session in sessions)
        {
            builder.AppendLine();
            builder.Append(CultureInfo.InvariantCulture, $"| `{session.Id.Value.ToString("N")[..12]}` | {RenderTitle(session)} | {session.TurnCount} | {session.CreatedAt.ToUniversalTime():yyyy-MM-dd HH:mm} | {session.LastActivityAt.ToUniversalTime():yyyy-MM-dd HH:mm} |");
        }

        return builder.ToString();
    }

    /// <summary>Renders the display title column: the user title, else the preview in
    /// parentheses, else a dash. Newlines collapse to spaces and pipes are escaped so the
    /// markdown table survives arbitrary titles. Forks carry their lineage in the same cell
    /// (the auto-title already names the branch point; a renamed fork still shows it).</summary>
    private static string RenderTitle(AgentSessionDescriptor session)
    {
        const string dash = "—";
        string? raw;
        if (!string.IsNullOrEmpty(session.Title)) raw = session.Title;
        else if (string.IsNullOrEmpty(session.Preview)) return dash;
        else
        {
            var preview = session.Preview;
            raw = preview.Length <= 40 ? preview : preview[..40] + "…";
        }

        var oneLine = string.Join(' ', raw.Split(['\r', '\n'],
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
        var escaped = oneLine.Replace("|", "\\|", StringComparison.Ordinal);
        if (session.ParentSessionId is not null && !escaped.Contains("branch @ turn", StringComparison.Ordinal))
        {
            var point = session.ForkPointSeq is { } seq ? $" · branch @ turn {seq + 1}" : " · branch";
            escaped += point;
        }

        return ReferenceEquals(raw, session.Title) ? escaped : $"({escaped})";
    }

    private static string GetRemainderAfterTokens(string code, int tokenCount)
    {
        var index = 0;
        for (var token = 0; token < tokenCount; token++)
        {
            while (index < code.Length && char.IsWhiteSpace(code[index])) index++;

            while (index < code.Length && !char.IsWhiteSpace(code[index])) index++;
        }

        while (index < code.Length && char.IsWhiteSpace(code[index])) index++;

        return code[index..].TrimEnd();
    }

    private string RenderCurrent(MaieuticsModelProfileSelection selection, AgentSessionId? session = null)
    {
        if (selection.Profiles.Count == 0) return "### Current model\n\nNo model profile is configured.";

        // An addressed session's own override wins over the process selection.
        // A stale override (removed by a reload) falls back exactly like the
        // turn path does instead of failing the render.
        string? sessionOverride = null;
        if (session is { } addressed && _sessionManager is not null)
        {
            sessionOverride = _sessionManager.GetProfileOverride(addressed);
        }

        var selected = selection.Profiles.Single(profile => profile.IsSelected);
        // A session override may reference a registered automatic @source/model selector,
        // which the process-level selection view does not list; the runtime describes it.
        MaieuticsModelProfileInfo? profile = sessionOverride is null
            ? selected
            : selection.Profiles.FirstOrDefault(candidate =>
                  string.Equals(candidate.Id, sessionOverride, StringComparison.OrdinalIgnoreCase)) ??
              _runtimeConfiguration?.GetRegisteredAutomaticProfile(sessionOverride);
        if (profile is null)
        {
            profile = selected;
            sessionOverride = null;
        }

        var selectionSource = profile.IsAutomatic && sessionOverride is not null
            ? "automatic session override"
            : sessionOverride is not null
                ? "session override"
                : profile.IsAutomatic
                    ? "automatic session override"
                    : selection.HasSessionOverride
                        ? "foreground override"
                        : "configured default";
        return $"""
                ### Current model

                - Profile: {MarkdownText.CodeSpan(profile.Id)} ({selectionSource})
                - Source: {MarkdownText.CodeSpan(profile.SourceId)}
                - Provider: {MarkdownText.CodeSpan(profile.Provider)}
                - Model: {MarkdownText.CodeSpan(profile.Model)}
                """;
    }

    private static string RenderWorkspace(WorkspaceSnapshot selection)
    {
        var output = new StringBuilder("### Current workspace\n\n");
        output.Append("- Root: ")
            .Append(MarkdownText.CodeSpan(selection.RootPath))
            .Append(" (workspace home)")
            .AppendLine();

        var links = selection.Links;
        if (links is null || links.Records.Count == 0)
        {
            output.AppendLine("- Projects: none");
            return output.ToString();
        }

        output.AppendLine("- Projects:");
        foreach (var record in links.Records)
        {
            output.Append("  - ")
                .Append(MarkdownText.CodeSpan(record.Name))
                .Append(" → ")
                .Append(MarkdownText.CodeSpan(record.Target));
            if (record.Alias is not null) output.Append(" (alias)");

            if (links.HealthByName.TryGetValue(record.Name, out var health) &&
                health.State is not WorkspaceLinkState.Verified)
            {
                output.Append(" — ").Append(health.State switch
                {
                    WorkspaceLinkState.Relocated => "relocated; the link now follows the project",
                    WorkspaceLinkState.TargetMissing => "target missing; the entry stays reserved",
                    WorkspaceLinkState.IdentityChanged =>
                        "identity changed — the path holds a different directory, " +
                        "so the link is withheld; close and re-open",
                    _ => "remount failed: " + (health.Detail ?? "unknown error")
                });
            }

            output.AppendLine();
        }

        return output.ToString();
    }

    private static string RenderMcpList(IReadOnlyList<MaieuticsMcpServerInfo> servers)
    {
        if (servers.Count == 0) return "### MCP servers\n\nNo MCP servers are enabled.";

        var output = new StringBuilder("### MCP servers\n\n");
        foreach (var server in servers)
        {
            output.Append("- ")
                .Append(MarkdownText.CodeSpan(server.Id))
                .Append(" — transport ")
                .Append(MarkdownText.CodeSpan(server.Transport))
                .Append(", state ")
                .Append(MarkdownText.CodeSpan(server.State.ToString()));
            if (server is { State: MaieuticsMcpServerState.Reconnecting, NextReconnectDelay: { } reconnectDelay })
                output.Append(", next reconnect in ")
                    .Append(MarkdownText.CodeSpan(reconnectDelay.ToString()));

            output.AppendLine();
            foreach (var tool in server.Tools)
            {
                output.Append("  - ")
                    .Append(MarkdownText.CodeSpan(tool.RemoteName))
                    .Append(" → ")
                    .Append(MarkdownText.CodeSpan(tool.ExposedName));
                if (!tool.Available) output.Append(" (unavailable)");

                output.AppendLine();
            }
        }

        return output.ToString();
    }

    private static string RenderList(MaieuticsModelProfileSelection selection)
    {
        if (selection.Profiles.Count == 0) return "### Model profiles\n\nNo model profiles are configured.";

        var output = new StringBuilder("### Model profiles\n\n");
        foreach (var profile in selection.Profiles)
        {
            var markers = new List<string>(2);
            if (profile.IsSelected) markers.Add("selected");

            if (profile.IsDefault) markers.Add("default");

            if (profile.IsAutomatic) markers.Add("automatic");

            var suffix = markers.Count == 0 ? string.Empty : $" ({string.Join(", ", markers)})";
            output.Append("- ")
                .Append(MarkdownText.CodeSpan(profile.Id))
                .Append(": ")
                .Append(MarkdownText.CodeSpan(profile.Provider))
                .Append(" / ")
                .Append(MarkdownText.CodeSpan(profile.Model))
                .Append(", source ")
                .Append(MarkdownText.CodeSpan(profile.SourceId))
                .AppendLine(suffix);
        }

        return output.ToString();
    }

    private static string RenderAvailable(
        IReadOnlyList<DiscoveredModelGroup> groups,
        MaieuticsModelProfileSelection profiles)
    {
        if (groups.Count == 0)
        {
            var message = profiles.Profiles.Count == 0
                ? "No model sources are configured."
                : "No model sources support automatic discovery.";
            return $"### Available models\n\n{message}";
        }

        var output = new StringBuilder("### Available models\n\n");
        var configuredModelIds = profiles.Profiles
            .Where(static profile => !profile.IsAutomatic)
            .Select(static p => (p.SourceId, p.Model))
            .ToHashSet(TupleComparer.Instance);

        foreach (var group in groups)
        {
            output.Append(MarkdownText.CodeSpan(group.Provider))
                .Append(" (source: ")
                .Append(MarkdownText.CodeSpan(group.SourceId))
                .Append(')');

            if (group.Failure is not null)
            {
                output.AppendLine()
                    .Append("  ❌ ")
                    .Append(MarkdownText.PlainText(
                        "The provider could not return available models. Check the Maieutics logs for details."))
                    .Append(" (")
                    .Append(MarkdownText.CodeSpan(ModelDiscoveryFailureCode(group.Failure.Value)))
                    .AppendLine(")");
                continue;
            }

            if (group.Models.Count == 0)
            {
                output.AppendLine()
                    .AppendLine("  _No models returned._");
                continue;
            }

            output.AppendLine();
            foreach (var model in group.Models)
            {
                output.Append("- ").Append(MarkdownText.CodeSpan(model.Id));
                if (model.ContextWindow.HasValue)
                    output.Append(" (").Append(model.ContextWindow.Value).Append(" context)");
                else if (model.MaxOutputTokens.HasValue)
                    output.Append(" (").Append(model.MaxOutputTokens.Value).Append(" max output)");

                if (model.InputModalities.Count > 0)
                    output.Append(" — input: ").Append(string.Join(", ", model.InputModalities));
                if (model.GenerationMethods.Count > 0)
                    output.Append("; ").Append(string.Join(", ", model.GenerationMethods));

                var configured = configuredModelIds
                    .Contains((group.SourceId, model.Id));
                if (!configured)
                {
                    var selector = MaieuticsAutomaticProfileSelector.Format(group.SourceId, model.Id);
                    output.Append(" — automatic profile ")
                        .Append(MarkdownText.CodeSpan(selector));
                }

                output.AppendLine();
            }
        }

        var missingFromApi = profiles.Profiles
            .Where(static profile => !profile.IsAutomatic)
            .Where(profile => !groups.Any(g =>
                string.Equals(g.SourceId, profile.SourceId, StringComparison.OrdinalIgnoreCase) &&
                g.Failure is null &&
                g.Models.Any(m => string.Equals(m.Id, profile.Model, StringComparison.OrdinalIgnoreCase))))
            .ToArray();
        if (missingFromApi.Length > 0)
        {
            output.AppendLine();
            output.AppendLine("> ⚠️ The following configured models were not found in API results:");
            foreach (var profile in missingFromApi)
                output.Append("- ").Append(MarkdownText.CodeSpan(profile.Id))
                    .Append(": ").Append(MarkdownText.CodeSpan(profile.Model))
                    .Append(" (source ").Append(MarkdownText.CodeSpan(profile.SourceId)).AppendLine(")");
        }

        return output.ToString();
    }

    private async Task<string> ExecuteAuthCommandAsync(string[] arguments, CancellationToken cancellationToken)
    {
        if (_chatGptAuth is null)
            throw new MaieuticsCommandException(
                MaieuticsCommandException.Unavailable,
                "Subscription authentication is not available in this host.");

        if (arguments.Length == 2 ||
            (arguments.Length == 3 &&
             string.Equals(arguments[2], MaieuticsCommandLanguage.Status, StringComparison.OrdinalIgnoreCase)))
        {
            return RenderAuthStatus(_chatGptAuth);
        }

        if (string.Equals(arguments[2], MaieuticsCommandLanguage.Login, StringComparison.OrdinalIgnoreCase))
        {
            if (arguments.Length < 4 ||
                !string.Equals(arguments[3], MaieuticsCommandLanguage.ChatGpt, StringComparison.OrdinalIgnoreCase))
                throw new MaieuticsCommandException(
                    MaieuticsCommandException.CommandError,
                    "Usage: %auth login chatgpt [account] [--device]");

            string? account = null;
            var deviceMode = false;
            for (var index = 4; index < arguments.Length; index++)
            {
                var token = arguments[index];
                if (string.Equals(token, MaieuticsCommandLanguage.DeviceFlag, StringComparison.OrdinalIgnoreCase))
                {
                    deviceMode = true;
                }
                else if (account is null)
                {
                    account = token;
                }
                else
                {
                    throw new MaieuticsCommandException(
                        MaieuticsCommandException.CommandError,
                        "Usage: %auth login chatgpt [account] [--device]");
                }
            }

            try
            {
                var started = await _chatGptAuth.StartLoginAsync(
                        account,
                        deviceMode ? ChatGptLoginMode.Device : ChatGptLoginMode.Pkce,
                        cancellationToken)
                    .ConfigureAwait(false);
                var browserOpened = !deviceMode && BrowserLauncher.TryOpen(started.AuthorizeUrl);
                return RenderAuthLoginStarted(started, browserOpened);
            }
            catch (ChatGptAuthException exception)
            {
                var hint = string.Equals(exception.Code, "oauth_callback_port_in_use", StringComparison.Ordinal)
                    ? "\n\nTip: run `%auth login chatgpt --device` to sign in using a device code."
                    : string.Empty;
                throw new MaieuticsCommandException(
                    MaieuticsCommandException.CommandError,
                    exception.Message + hint);
            }
        }

        if (string.Equals(arguments[2], MaieuticsCommandLanguage.Logout, StringComparison.OrdinalIgnoreCase))
        {
            if (arguments.Length is < 4 or > 5 ||
                !string.Equals(arguments[3], MaieuticsCommandLanguage.ChatGpt, StringComparison.OrdinalIgnoreCase))
                throw new MaieuticsCommandException(
                    MaieuticsCommandException.CommandError,
                    "Usage: %auth logout chatgpt [account]");

            var account = arguments.Length == 5 ? arguments[4] : ChatGptProtocol.DefaultAccount;
            try
            {
                var removed = await _chatGptAuth.LogoutAsync(account, cancellationToken).ConfigureAwait(false);
                return removed
                    ? $"Signed out ChatGPT subscription account {MarkdownText.CodeSpan(account)}."
                    : $"ChatGPT subscription account {MarkdownText.CodeSpan(account)} was not signed in.";
            }
            catch (ChatGptAuthException exception)
            {
                throw new MaieuticsCommandException(MaieuticsCommandException.CommandError, exception.Message);
            }
        }

        throw new MaieuticsCommandException(
            MaieuticsCommandException.CommandError,
            "Usage: %auth [status | login chatgpt [account] [--device] | logout chatgpt [account]]");
    }

    private static string RenderAuthStatus(ChatGptAuthService auth)
    {
        var output = new StringBuilder();
        output.AppendLine("### ChatGPT Subscription Authentication");
        output.AppendLine();
        output.Append("- Secret storage: ")
            .Append(MarkdownText.CodeSpan(auth.StorageBackendWireName))
            .AppendLine(auth.IsNativeProtected ? " (platform-native)" : " (restricted file fallback)");

        var accounts = auth.ListAccounts();
        if (accounts.Count == 0)
        {
            output.AppendLine();
            output.AppendLine("No ChatGPT subscription accounts are signed in.");
            output.AppendLine("Run `%auth login chatgpt` (or `%auth login chatgpt --device` in remote environments) to sign in.");
            return output.ToString();
        }

        output.AppendLine();
        output.AppendLine("| Account | Status | Email | Plan | Workspace |");
        output.AppendLine("| --- | --- | --- | --- | --- |");
        foreach (var account in accounts)
        {
            var state = account.NeedsReauth ? "reauth required" : account.SignedIn ? "signed in" : "signed out";
            output.Append("| ")
                .Append(MarkdownText.CodeSpan(account.Account))
                .Append(" | ").Append(MarkdownText.PlainText(state))
                .Append(" | ").Append(MarkdownText.PlainText(account.Email ?? "—"))
                .Append(" | ").Append(MarkdownText.PlainText(account.PlanType ?? "—"))
                .Append(" | ").Append(MarkdownText.PlainText(account.AccountId ?? "—"))
                .AppendLine(" |");
        }

        return output.ToString();
    }

    private static string RenderAuthLoginStarted(ChatGptLoginStartResult started, bool browserOpened)
    {
        var output = new StringBuilder();
        output.Append("### ChatGPT Sign-in Started (")
            .Append(MarkdownText.CodeSpan(started.Account))
            .AppendLine(")");
        output.AppendLine();
        if (started.Mode == "device")
        {
            output.AppendLine($"1. Open [{started.VerificationUrl}]({started.VerificationUrl})");
            output.AppendLine($"2. Enter one-time code: **{MarkdownText.CodeSpan(started.UserCode ?? string.Empty)}**");
            output.AppendLine("3. Complete sign-in in your browser; Maieutics will activate the `chatgpt` model profile automatically.");
        }
        else
        {
            if (browserOpened)
                output.AppendLine($"1. Opened your browser for sign-in. If it did not appear, open [ChatGPT Sign-In]({started.AuthorizeUrl}).");
            else
                output.AppendLine($"1. Open [ChatGPT Sign-In]({started.AuthorizeUrl}) in your browser.");
            output.AppendLine("2. Sign in to your ChatGPT account and approve access; the browser will redirect back to Maieutics automatically.");
            output.AppendLine("3. Once complete, run `%auth status` or `%model list` (models are ready without restarting).");
        }

        output.AppendLine();
        output.AppendLine($"Expires at `{started.ExpiresAt:O}`. Flow id: `{started.FlowId}`.");
        return output.ToString();
    }

    private static string ModelDiscoveryFailureCode(ModelDiscoveryFailureKind failure)
    {
        return failure switch
        {
            ModelDiscoveryFailureKind.ProviderError => "provider_error",
            _ => throw new ArgumentOutOfRangeException(nameof(failure), failure, "Unknown discovery failure.")
        };
    }

    private sealed class TupleComparer : IEqualityComparer<(string SourceId, string Model)>
    {
        internal static readonly TupleComparer Instance = new();

        public bool Equals((string SourceId, string Model) x, (string SourceId, string Model) y)
        {
            return string.Equals(x.SourceId, y.SourceId, StringComparison.OrdinalIgnoreCase) &&
                   string.Equals(x.Model, y.Model, StringComparison.OrdinalIgnoreCase);
        }

        public int GetHashCode((string SourceId, string Model) obj)
        {
            return HashCode.Combine(
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.SourceId),
                StringComparer.OrdinalIgnoreCase.GetHashCode(obj.Model));
        }
    }
}
