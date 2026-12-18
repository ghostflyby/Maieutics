using System.Diagnostics;
using System.Text.Json;
using Maieutics.Control;

namespace Maieutics.Plugins;

internal sealed class PluginViewException(string message) : Exception(message);

internal sealed record PluginViewResult(string ViewId, string State, JsonElement? Result = null);

internal sealed partial class PluginHostManager
{
    private static bool IsApprovedState(PluginApprovalState state) =>
        state is PluginApprovalState.Approved or PluginApprovalState.BuiltIn;

    private PluginUiFormDefinition? GetUiFormTemplateLock(string pluginId) =>
        IsApprovedState(_approvals.StateLock(pluginId))
            ? PublishedDescriptorsLock().FirstOrDefault(item => item.Id == pluginId)?.UiForm
            : null;

    private sealed class PluginView(string plugin, string owner, string fingerprint, long stamp)
    {
        internal string Plugin { get; } = plugin;
        internal string Owner { get; } = owner;
        internal string Fingerprint { get; } = fingerprint;
        internal TaskCompletionSource Closed { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        internal long LastUse { get; set; } = stamp;
        internal bool Submitting { get; set; }
        internal JsonElement? Values { get; set; }
    }

    private readonly Dictionary<string, PluginView> _pluginViews = new(StringComparer.Ordinal);
    internal Func<string, JsonElement, string, CancellationToken, Task<JsonElement>>? FormToolExecutor { get; set; }

    private void InvalidatePluginViewsLock()
    {
        Debug.Assert(_gate.IsHeldByCurrentThread);
        // ReSharper disable InconsistentlySynchronizedField
        foreach (var (id, view) in _pluginViews.ToArray())
        {
            if (IsApprovedState(_approvals.StateLock(view.Plugin)) &&
                _approvals.FingerprintLock(view.Plugin) == view.Fingerprint) continue;
            _pluginViews.Remove(id);
            view.Closed.TrySetResult();
        }
        // ReSharper restore InconsistentlySynchronizedField
    }

    internal async Task<PluginViewResult> ChangePluginViewAsync(string plugin, string session, string? workspace,
        string action, string? viewId, JsonElement? values, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        PluginView view;
        string tool;
        Func<string, JsonElement, string, CancellationToken, Task<JsonElement>> execute;
        JsonElement arguments;
        lock (_gate)
        {
            if (!_contributionsEnabled || _lifetime.IsCancellationRequested ||
                GetUiFormTemplateLock(plugin) is not { Error: null } form ||
                _approvals.FingerprintLock(plugin) is not { } fingerprint)
                throw new PluginViewException("The approved form is unavailable.");
            var owner = form.Scope == "workspace"
                ? "workspace:" + (workspace ?? throw new PluginViewException("A workspace is required."))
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
                _pluginViews.Add(id, new PluginView(plugin, owner, fingerprint, now));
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
                !IsCapabilityGranted(plugin, ReplCapabilityName.ToolsInvoke) || FormToolExecutor is not { } executor)
                throw new PluginViewException("This form has no approved tool action.");
            execute = executor;
            arguments = data.Clone();
            tool = target;
            view.Submitting = true;
        }

        try
        {
            using var operation = CancellationTokenSource.CreateLinkedTokenSource(_lifetime.Token, cancellationToken);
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
}
