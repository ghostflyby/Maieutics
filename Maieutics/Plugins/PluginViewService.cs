using System.Text.Json;
using Maieutics.Control;

namespace Maieutics.Plugins;

internal sealed class PluginViewException(string message) : Exception(message);

internal sealed record PluginViewResult(string ViewId, string State, JsonElement? Result = null);

/// <summary>Owns interactive plugin form view sessions and declarative UI form publication.</summary>
internal sealed class PluginViewService : IDisposable
{
    private readonly PluginHostManager _pluginHosts;
    private readonly Func<string, JsonElement, string, CancellationToken, Task<JsonElement>>? _formToolExecutor;
    private readonly PluginUiFrameSink? _uiFrameSink;
    private readonly Func<string, PluginUiFramePayload, string?, CancellationToken, ValueTask>? _scopedUiFrameSink;
    private readonly TimeProvider _timeProvider;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, PluginView> _pluginViews = new(StringComparer.Ordinal);
    private int _disposed;

    public PluginViewService(
        PluginHostManager pluginHosts,
        IPluginToolExecutor toolExecutor,
        IPluginUiFramePublisher uiPublisher,
        TimeProvider timeProvider)
        : this(
            pluginHosts,
            toolExecutor.InvokeFormToolAsync,
            uiFrameSink: null,
            timeProvider,
            uiPublisher.PublishAsync)
    {
    }

    internal PluginViewService(
        PluginHostManager pluginHosts,
        Func<string, JsonElement, string, CancellationToken, Task<JsonElement>>? formToolExecutor = null,
        PluginUiFrameSink? uiFrameSink = null,
        TimeProvider? timeProvider = null,
        Func<string, PluginUiFramePayload, string?, CancellationToken, ValueTask>? scopedUiFrameSink = null)
    {
        _pluginHosts = pluginHosts;
        _formToolExecutor = formToolExecutor;
        _uiFrameSink = uiFrameSink;
        _scopedUiFrameSink = scopedUiFrameSink;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _pluginHosts.ApprovalSnapshotChanged += OnApprovalSnapshotChanged;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        _pluginHosts.ApprovalSnapshotChanged -= OnApprovalSnapshotChanged;
        List<PluginView> views;
        lock (_gate)
        {
            views = [.. _pluginViews.Values];
            _pluginViews.Clear();
        }

        foreach (var view in views) view.Closed.TrySetResult();
    }

    private void OnApprovalSnapshotChanged(
        string? changedWorkspaceRoot,
        IReadOnlyDictionary<string, (PluginApprovalState State, string? Fingerprint)> snapshot)
    {
        List<PluginView>? closed = null;
        lock (_gate)
        {
            foreach (var (id, view) in _pluginViews.ToArray())
            {
                if (!ViewMatchesApprovalHost(view.WorkspaceRoot, changedWorkspaceRoot))
                    continue;
                if (snapshot.TryGetValue(view.Plugin, out var current) &&
                    IsApprovedState(current.State) &&
                    current.Fingerprint == view.Fingerprint)
                    continue;
                _pluginViews.Remove(id);
                (closed ??= []).Add(view);
            }
        }

        if (closed is not null)
            foreach (var view in closed)
                view.Closed.TrySetResult();
    }

    private bool ViewMatchesApprovalHost(string? viewWorkspaceRoot, string? changedWorkspaceRoot)
    {
        if (changedWorkspaceRoot is not null)
            return viewWorkspaceRoot is not null &&
                   Execution.WorkspacePaths.Equals(viewWorkspaceRoot, changedWorkspaceRoot);

        // Global host approval changes apply only to views served by the global host, not to
        // workspaces currently served by their own overlay host.
        return viewWorkspaceRoot is null ||
               ReferenceEquals(_pluginHosts.TryGetActiveOverlay(viewWorkspaceRoot), _pluginHosts);
    }

    internal async ValueTask PublishUiFormAsync(
        string pluginId,
        CancellationToken cancellationToken,
        string? workspaceRoot = null)
    {
        var template = await _pluginHosts.ForWorkspace(workspaceRoot)
            .GetUiFormTemplateAsync(pluginId, cancellationToken)
            .ConfigureAwait(false);
        if (template is null)
            throw new InvalidOperationException($"Plugin '{pluginId}' declares no ui data entry.");
        if (template.Error is { } error)
            throw new InvalidOperationException($"Plugin '{pluginId}' ui entry is unusable: {error}");
        if (_scopedUiFrameSink is null && _uiFrameSink is null)
            throw new InvalidOperationException("The kernel UI frame sink is not available.");

        var commId = Guid.NewGuid().ToString("N");
        var state = new Dictionary<string, object?>
        {
            ["fields"] = template.Fields,
            ["values"] = new Dictionary<string, object?>()
        };
        if (template.Title is not null) state["title"] = template.Title;
        if (template.SubmitLabel is not null) state["submitLabel"] = template.SubmitLabel;
        if (template.CancelLabel is not null) state["cancelLabel"] = template.CancelLabel;

        var data = JsonSerializer.SerializeToElement(
            new Dictionary<string, object?> { ["state"] = state },
            ReplControlJsonContext.Default.DictionaryStringJsonElement);
        var frame = new PluginUiFramePayload("open", commId, "maieutics.form", data);
        if (_scopedUiFrameSink is not null)
            await _scopedUiFrameSink(pluginId, frame, workspaceRoot, cancellationToken).ConfigureAwait(false);
        else if (_uiFrameSink is not null)
            await _uiFrameSink(pluginId, frame, cancellationToken).ConfigureAwait(false);
    }

    internal async Task<PluginViewResult> ChangePluginViewAsync(
        string plugin,
        string session,
        string? workspace,
        string action,
        string? viewId,
        JsonElement? values,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var viewContext = await _pluginHosts.ForWorkspace(workspace)
            .GetViewContextAsync(plugin, cancellationToken)
            .ConfigureAwait(false);
        if (viewContext is null || viewContext.Form is not { Error: null } form || viewContext.Fingerprint is not { } fingerprint)
            throw new PluginViewException("The approved form is unavailable.");

        var normalizedWorkspace = string.IsNullOrWhiteSpace(workspace)
            ? null
            : Execution.WorkspacePaths.Normalize(workspace);

        PluginView view;
        string tool;
        Func<string, JsonElement, string, CancellationToken, Task<JsonElement>> execute;
        JsonElement arguments;
        lock (_gate)
        {
            var owner = form.Scope == "workspace"
                ? "workspace:" + (normalizedWorkspace ?? throw new PluginViewException("A workspace is required."))
                : "session:" + session;
            var now = _timeProvider.GetTimestamp();
            foreach (var pair in _pluginViews.Where(entry => !entry.Value.Submitting &&
                         _timeProvider.GetElapsedTime(entry.Value.LastUse, now) >= TimeSpan.FromMinutes(30)).ToArray())
                _pluginViews.Remove(pair.Key);
            if (action == "mount")
            {
                if (viewId is not null || _pluginViews.Count >= 256 ||
                    form.Fields.Count > 64 || form.Fields.Any(item => string.IsNullOrWhiteSpace(item.Name)) ||
                    form.Fields.Select(item => item.Name).Distinct(StringComparer.Ordinal).Count() != form.Fields.Count)
                    throw new PluginViewException("The form could not be mounted.");
                var id = Guid.NewGuid().ToString("N");
                _pluginViews.Add(id, new PluginView(plugin, owner, fingerprint, now, normalizedWorkspace));
                return new(id, "mounted");
            }

            if (viewId is null || !_pluginViews.TryGetValue(viewId, out var active) ||
                active.Plugin != plugin || active.Owner != owner || active.Fingerprint != fingerprint)
                throw new PluginViewException("This view is unavailable in the current scope.");
            view = active;
            if (action is "unmount" or "cancel")
            {
                _pluginViews.Remove(viewId);
                view.Closed.TrySetResult();
                return new(viewId, "closed");
            }

            if (view.Submitting || action is not ("update" or "submit"))
                throw new PluginViewException("Invalid or repeated form action.");
            if ((values ?? view.Values) is not { ValueKind: JsonValueKind.Object } data)
                throw new PluginViewException("Expected form values.");
            ValidateFormValues(form, data, action == "submit");
            if (action == "update")
            {
                view.LastUse = now;
                view.Values = data.Clone();
                return new(viewId, "updated");
            }

            if (form.SubmitTool is not { Length: > 0 } target ||
                !viewContext.CanInvokeTools || _formToolExecutor is not { } executor)
                throw new PluginViewException("This form has no approved tool action.");
            execute = executor;
            arguments = data.Clone();
            tool = target;
            view.Submitting = true;
        }

        try
        {
            using var operation = CancellationTokenSource.CreateLinkedTokenSource(viewContext.HostLifetime, cancellationToken);
            operation.CancelAfter(TimeSpan.FromMinutes(2));
            if (view.Closed.Task.IsCompleted) throw new PluginViewException("The form was closed.");
            operation.Token.ThrowIfCancellationRequested();
            var invocation = execute(tool, arguments, session, operation.Token);
            if (await Task.WhenAny(invocation, view.Closed.Task).ConfigureAwait(false) != invocation)
                await operation.CancelAsync().ConfigureAwait(false);
            var result = await invocation.ConfigureAwait(false);
            operation.Token.ThrowIfCancellationRequested();
            lock (_gate)
            {
                if (!_pluginViews.Remove(viewId)) throw new PluginViewException("The form was closed.");
            }

            return new(viewId, "submitted", result);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new PluginViewException("Form submission cancelled.");
        }
        finally
        {
            lock (_gate) _pluginViews.Remove(viewId);
        }
    }

    private static bool IsApprovedState(PluginApprovalState state) =>
        state is PluginApprovalState.Approved or PluginApprovalState.BuiltIn;

    private static void ValidateFormValues(PluginUiFormDefinition form, JsonElement data, bool submit)
    {
        var seen = new HashSet<string>(StringComparer.Ordinal);
        if (data.GetRawText().Length > 32_000) throw new PluginViewException("Form values are too large.");
        foreach (var property in data.EnumerateObject())
        {
            if (!seen.Add(property.Name) || form.Fields.FirstOrDefault(item => item.Name == property.Name) is not { } field)
                throw new PluginViewException("Unexpected form field.");
            var value = property.Value;
            var valid = field.Type switch
            {
                "boolean" => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
                "number" => value.ValueKind == JsonValueKind.Number && value.TryGetDouble(out var number) && double.IsFinite(number),
                "choice" => value.ValueKind == JsonValueKind.String && field.Choices?.Any(item => item.Value == value.GetString()) == true,
                "text" or "password" or "textarea" => value.ValueKind == JsonValueKind.String,
                _ => false
            };
            if (!valid || submit && field.Required == true && value.ValueKind == JsonValueKind.String &&
                string.IsNullOrWhiteSpace(value.GetString())) throw new PluginViewException("Invalid form value.");
        }

        if (submit && form.Fields.Any(field => field.Required == true && !seen.Contains(field.Name)))
            throw new PluginViewException("Missing required form field.");
    }

    private sealed class PluginView(string plugin, string owner, string fingerprint, long stamp, string? workspaceRoot)
    {
        internal string Plugin { get; } = plugin;
        internal string Owner { get; } = owner;
        internal string Fingerprint { get; } = fingerprint;
        internal string? WorkspaceRoot { get; } = workspaceRoot;
        internal TaskCompletionSource Closed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal long LastUse { get; set; } = stamp;
        internal bool Submitting { get; set; }
        internal JsonElement? Values { get; set; }
    }
}
