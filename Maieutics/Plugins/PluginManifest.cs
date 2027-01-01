using System.Diagnostics.CodeAnalysis;
using System.Text.Json;
using System.Text.Json.Serialization;
using Maieutics.Control;
using Maieutics.Mcp;

namespace Maieutics.Plugins;

/// <summary>The discovery layer that owns one plugin descriptor.</summary>
internal enum PluginScope
{
    BuiltIn,
    User,
    Workspace
}

/// <summary>Canonical ES-module identity helpers used as the global approval key for plugins.
/// Registry plugins carry their full versioned specifier (<c>jsr:@scope/pkg@1.2.3</c>,
/// <c>npm:pkg@1.2.3</c>), local plugins carry the canonical <c>file://</c> URL of their root
/// directory, and embedded plugins carry their reserved <c>builtin:&lt;id&gt;</c> id.</summary>
internal static class PluginModuleIdentity
{
    internal static string ForLocalDirectory(string directory)
    {
        if (string.IsNullOrWhiteSpace(directory)) return string.Empty;
        try
        {
            return new Uri(Execution.WorkspacePaths.Normalize(directory)).AbsoluteUri;
        }
        catch (Exception exception) when (
            exception is ArgumentException or NotSupportedException or PathTooLongException or UriFormatException)
        {
            return directory;
        }
    }

    internal static string ForJsr(string packageName, string version) =>
        $"jsr:{packageName}@{version}";

    internal static string ForNpm(string packageName, string? version, string packageDir) =>
        !string.IsNullOrWhiteSpace(packageName) && !string.IsNullOrWhiteSpace(version)
            ? $"npm:{packageName}@{version}"
            : ForLocalDirectory(packageDir);

    internal static string ForBuiltIn(string id) =>
        id.StartsWith("builtin:", StringComparison.OrdinalIgnoreCase) ? id : "builtin:" + id;

    /// <summary>Compares canonical ES-module approval keys: <c>file:</c> keys match
    /// case-insensitively on Windows and macOS (matching <see cref="Execution.WorkspacePaths.IsCaseInsensitive" />),
    /// while registry specifiers (<c>jsr:</c>/<c>npm:</c>), <c>builtin:</c> ids, and Linux paths
    /// compare strictly ordinally.</summary>
    internal static IEqualityComparer<string> KeyComparer { get; } = new ModuleIdentityEqualityComparer();

    private static bool IsCaseInsensitiveFileKey(string? key) =>
        Execution.WorkspacePaths.IsCaseInsensitive &&
        key is not null &&
        key.StartsWith("file:", StringComparison.OrdinalIgnoreCase);

    private sealed class ModuleIdentityEqualityComparer : IEqualityComparer<string>
    {
        public bool Equals(string? x, string? y)
        {
            if (ReferenceEquals(x, y)) return true;
            if (x is null || y is null) return false;
            return IsCaseInsensitiveFileKey(x) && IsCaseInsensitiveFileKey(y)
                ? StringComparer.OrdinalIgnoreCase.Equals(x, y)
                : StringComparer.Ordinal.Equals(x, y);
        }

        public int GetHashCode(string obj) =>
            IsCaseInsensitiveFileKey(obj)
                ? StringComparer.OrdinalIgnoreCase.GetHashCode(obj)
                : StringComparer.Ordinal.GetHashCode(obj);
    }
}

internal static class PluginScopeExtensions
{
    /// <summary>Returns whether a plugin from <paramref name="scope" /> and
    /// <paramref name="pluginWorkspaceRoot" /> is visible in <paramref name="targetWorkspaceRoot" />.
    /// A null target restricts visibility to host-wide (<see cref="PluginScope.BuiltIn" /> and
    /// <see cref="PluginScope.User" />) plugins.</summary>
    internal static bool IsVisibleToWorkspace(
        this PluginScope scope,
        string? pluginWorkspaceRoot,
        string? targetWorkspaceRoot)
    {
        if (scope != PluginScope.Workspace) return true;
        if (string.IsNullOrWhiteSpace(targetWorkspaceRoot) || string.IsNullOrWhiteSpace(pluginWorkspaceRoot))
            return false;
        return Execution.WorkspacePaths.Equals(pluginWorkspaceRoot, targetWorkspaceRoot);
    }
}

internal sealed record PluginDescriptor(
    string Id,
    string Name,
    string RootDirectory,
    IReadOnlyList<PluginWorkerDescriptor> Workers,
    PluginPermissionGrants Permissions,
    string? Isolation,
    IReadOnlyList<string> Dependencies,
    IReadOnlyList<PluginImportEntry> Imports,
    IReadOnlyList<string> Capabilities,
    IReadOnlyList<PluginExtensionEntry> Extensions,
    IReadOnlyList<PluginDataEntry> DataEntries,
    IReadOnlyList<McpServerDefinition> McpServers,
    IReadOnlyList<PluginTrigger> Triggers,
    IReadOnlyList<string> ExtensionDiagnostics,
    bool InspectionsContentReadAll,
    string? McpServersError = null,
    PluginUiFormDefinition? UiForm = null)
{
    internal IReadOnlyList<AgentHookGrant> AgentHooks { get; init; } = [];

    /// <summary>The normalized workspace-relative globs the plugin claims as instruction
    /// surfaces. These are additive to the kernel's built-in AGENTS.md and <c>.agents/</c>
    /// protection.</summary>
    internal IReadOnlyList<string> InstructionSurfacePatterns { get; init; } = [];

    /// <summary>Whether the kernel materialized this descriptor from its embedded
    /// built-in plugin set. Only kernel discovery sets it; manifests cannot.</summary>
    internal bool IsBuiltIn { get; init; }

    /// <summary>The discovery layer that produced this plugin, used for permission,
    /// approval, storage isolation, and audit attribution.</summary>
    internal PluginScope Scope { get; init; } = PluginScope.User;

    /// <summary>Canonical workspace root for workspace-origin plugins, or null for built-in
    /// and user-layer plugins; used for permission and audit attribution.</summary>
    internal string? WorkspaceRoot { get; init; }

    /// <summary>Explicit canonical ES-module identity for registry-installed plugins
    /// (<c>jsr:</c>/<c>npm:</c>). Built-in and local plugins derive <see cref="ModuleIdentity" />
    /// directly from <see cref="IsBuiltIn" />, <see cref="Id" />, and <see cref="RootDirectory" />.</summary>
    internal string? RegistryModuleIdentity { get; init; }

    /// <summary>Canonical ES-module identity for global approval and audit attribution:
    /// versioned <c>jsr:</c>/<c>npm:</c> specifier for registry plugins, canonical <c>file://</c>
    /// URL for local plugins, or <c>builtin:&lt;id&gt;</c> for embedded plugins.</summary>
    internal string ModuleIdentity =>
        IsBuiltIn
            ? PluginModuleIdentity.ForBuiltIn(Id)
            : RegistryModuleIdentity ?? PluginModuleIdentity.ForLocalDirectory(RootDirectory);

    internal bool InspectionsUserInputRead { get; init; }

    internal bool InspectionsAssistantOutputRead { get; init; }

    internal bool InspectionsToolResultTransform { get; init; }

    /// <summary>The unified content-access inspection matrix applied by every content consumer.</summary>
    internal PluginContentAccessInspections ContentAccess => new(
        InspectionsContentReadAll,
        InspectionsUserInputRead,
        InspectionsAssistantOutputRead,
        InspectionsToolResultTransform);

    internal string ToolResultTransformFailurePolicy { get; init; } = "failOpen";

    internal PluginSettingsSchema? SettingsSchema { get; init; }

    internal bool InspectionsTurnStopSubagents { get; init; }

    /// <summary>Host-served SSR modules declared in the manifest's `ssrFragments` map.</summary>
    internal IReadOnlyList<PluginSsrFragmentDescriptor> SsrFragments { get; init; } = [];

    /// <summary>Declared tool presentation transforms and component presenters.</summary>
    internal IReadOnlyList<Contributions.PluginToolPresenterDescriptor> ToolPresenters { get; init; } = [];

    /// <summary>Declared offline assistant artifact renderers.</summary>
    internal IReadOnlyList<Contributions.PluginArtifactPresenterDescriptor> ArtifactPresenters { get; init; } = [];

    /// <summary>Declared sandboxed component modules compiled from `entrypoints.components`.</summary>
    internal IReadOnlyList<PluginComponentDescriptor> Components { get; init; } = [];

    /// <summary>Declared frontend-exposed actor endpoints from `frontendActors`.</summary>
    internal IReadOnlyList<PluginFrontendActorDescriptor> FrontendActors { get; init; } = [];

    /// <summary>Worker export that performs fragment Actor calls for a multi-worker plugin.</summary>
    internal string? ActorRequester { get; init; }

    /// <summary>The foreign package format this descriptor was compiled from, or null for a
    /// native Maieutics manifest.</summary>
    internal string? CompatibilityFormat { get; init; }

    /// <summary>Fail-closed provenance and rejection diagnostics produced by the compatibility
    /// adapter that compiled this descriptor.</summary>
    internal IReadOnlyList<string> CompatibilityDiagnostics { get; init; } = [];
}

internal sealed record AgentHookGrant(string ExportName, string Point);

internal readonly record struct PluginContentAccessInspections(
    bool ContentReadAll,
    bool UserInputRead,
    bool AssistantOutputRead,
    bool ToolResultTransform)
{
    internal bool CanReadToolContent => ContentReadAll;

    internal bool CanReadUserInput => UserInputRead || ContentReadAll;

    internal bool CanReadAssistantOutput => AssistantOutputRead || ContentReadAll;

    internal bool CanTransformToolResult => ContentReadAll && ToolResultTransform;
}

/// <summary>One named SSR module inside the plugin root exposed through the host.</summary>
internal sealed record PluginSsrFragmentDescriptor(string Name, string EntryUrl);

/// <summary>One named actor export declared in `frontendActors` for Kestrel-relayed frontend access.</summary>
internal sealed record PluginFrontendActorDescriptor(string Name, string Worker, string Actor);

/// <summary>One declarative extension entry from the manifest's `extensions` section:
/// a kernel-known kind plus the raw data the kind's kernel interpreter consumes.
/// Entries are data-only — they never require or imply a worker.</summary>
internal sealed record PluginExtensionEntry(string Kind, JsonElement Data)
{
    internal Contributions.SandboxProfileDeclaration? SandboxProfile { get; init; }
}

/// <summary>One data entry point declared in the manifest's `entrypoints` section with a
/// plain string value: the kernel collects the referenced file as raw JSON instead of
/// launching it. Interpretation belongs to the entry name's kernel interpreter (the
/// contribution kind catalog's <c>ByDataEntryName</c>); a collection failure rides the
/// entry as an error marker and never fails the plugin load.</summary>
internal sealed record PluginDataEntry(string Name, JsonElement? Data, string? Error);

/// <summary>One declarative form field interpreted from a `ui` data entry.</summary>
internal sealed record PluginUiFormField(
    string Name,
    string? Label,
    string Type,
    IReadOnlyList<PluginUiFormChoice>? Choices,
    bool? Required,
    string? Placeholder);

/// <summary>One choice option of a declarative form field.</summary>
internal sealed record PluginUiFormChoice(string Value, string Label);

/// <summary>A `ui` data entry interpreted into a publishable form template: the kernel
/// maps declared actions onto grants the plugin already holds (capability-gated), so a
/// data-only form never runs code (ADR 0038 stage 3).</summary>
internal sealed record PluginUiFormDefinition(
    string? Title,
    IReadOnlyList<PluginUiFormField> Fields,
    string? SubmitLabel,
    string? CancelLabel,
    string? SubmitTool,
    string? Error,
    string Scope = "session",
    IReadOnlyList<string>? Slots = null);

/// <summary>Interprets the raw `ui` data-entry JSON into a definition; a malformed
/// entry produces a definition carrying the error (the sticky-marker pattern the
/// `mcp` entry uses — the plugin stays loaded, the form is unusable).</summary>
internal static class PluginUiFormInterpreter
{
    internal static PluginUiFormDefinition InterpretUiForm(JsonElement data)
    {
        try
        {
            if (data.ValueKind != JsonValueKind.Object)
            {
                return new PluginUiFormDefinition(null, [], null, null, null, "The ui data entry must be a JSON object.");
            }

            string? title = data.TryGetProperty("title", out var titleElement) &&
                            titleElement.ValueKind == JsonValueKind.String
                ? titleElement.GetString()
                : null;

            var scope = data.TryGetProperty("scope", out var declaredScope) ? declaredScope.GetString() : "session";
            if (scope is not ("session" or "workspace"))
                return new(title, [], null, null, null, "Invalid UI scope.");
            var slots = new List<string>();
            if (data.TryGetProperty("slots", out var declaredSlots))
            {
                foreach (var item in declaredSlots.EnumerateArray())
                {
                    if (item.GetString() is not ("sidebarView" or "inspectorTab" or "composerAction" or "toolbarAction") ||
                        item.GetString() is not { } slot || slots.Contains(slot))
                        return new(title, [], null, null, null, "Invalid or duplicate UI slot.");
                    slots.Add(slot);
                }
            }
            var fields = new List<PluginUiFormField>();
            if (data.TryGetProperty("fields", out var fieldsElement) && fieldsElement.ValueKind == JsonValueKind.Array)
            {
                foreach (var fieldElement in fieldsElement.EnumerateArray())
                {
                    if (fieldElement.ValueKind != JsonValueKind.Object ||
                        !fieldElement.TryGetProperty("name", out var nameElement) ||
                        nameElement.ValueKind != JsonValueKind.String ||
                        nameElement.GetString() is not { Length: > 0 } name)
                    {
                        fields.Add(new PluginUiFormField("", null, "", null, null, null));
                        continue;
                    }

                    var type = fieldElement.TryGetProperty("type", out var typeElement) &&
                               typeElement.ValueKind == JsonValueKind.String
                        ? typeElement.GetString()
                        : "text";

                    IReadOnlyList<PluginUiFormChoice>? choices = null;
                    if (fieldElement.TryGetProperty("choices", out var choicesElement) &&
                        choicesElement.ValueKind == JsonValueKind.Array)
                    {
                        var parsed = new List<PluginUiFormChoice>();
                        foreach (var choice in choicesElement.EnumerateArray())
                        {
                            var value = choice.ValueKind switch
                            {
                                JsonValueKind.String => choice.GetString(),
                                JsonValueKind.Number => choice.GetRawText(),
                                JsonValueKind.True => "true",
                                JsonValueKind.False => "false",
                                _ => null,
                            };
                            if (value is not null) parsed.Add(new PluginUiFormChoice(value, value));
                        }

                        choices = parsed;
                    }

                    fields.Add(new PluginUiFormField(
                        name,
                        fieldElement.TryGetProperty("label", out var labelElement) &&
                        labelElement.ValueKind == JsonValueKind.String
                            ? labelElement.GetString()
                            : null,
                        type ?? "text",
                        choices,
                        fieldElement.TryGetProperty("required", out var requiredElement) &&
                        requiredElement.ValueKind == JsonValueKind.True,
                        fieldElement.TryGetProperty("placeholder", out var placeholderElement) &&
                        placeholderElement.ValueKind == JsonValueKind.String
                            ? placeholderElement.GetString()
                            : null));
                }
            }
            else if (slots.Count == 0 || data.TryGetProperty("fields", out _) || data.TryGetProperty("submitTool", out _))
            {
                return new PluginUiFormDefinition(title, [], null, null, null, "The ui data entry requires a fields array.");
            }

            return new PluginUiFormDefinition(
                title,
                fields,
                data.TryGetProperty("submitLabel", out var submitElement) &&
                submitElement.ValueKind == JsonValueKind.String
                    ? submitElement.GetString()
                    : null,
                data.TryGetProperty("cancelLabel", out var cancelElement) &&
                cancelElement.ValueKind == JsonValueKind.String
                    ? cancelElement.GetString()
                    : null,
                data.TryGetProperty("submitTool", out var submitToolElement) &&
                submitToolElement.ValueKind == JsonValueKind.String
                    ? submitToolElement.GetString()
                    : null,
                null, scope, slots);
        }
        catch (Exception exception) when (exception is InvalidOperationException or JsonException)
        {
            return new PluginUiFormDefinition(null, [], null, null, null, $"Invalid ui data entry: {exception.Message}");
        }
    }
}

internal sealed record PluginWorkerDescriptor(string ExportName, string EntryUrl);

/// <summary>One declared sandboxed Vue component module under the plugin root.</summary>
internal sealed record PluginComponentDescriptor(string Name, string EntryUrl, string SourceHash);

internal sealed record PluginPermissionGrants(
    PluginPermissionGrant Env,
    PluginPermissionGrant Net,
    PluginPermissionGrant Read,
    PluginPermissionGrant Write,
    PluginPermissionGrant Run,
    PluginPermissionGrant Ffi,
    PluginPermissionGrant Sys,
    PluginPermissionGrant Import);

[JsonConverter(typeof(PluginPermissionGrantJsonConverter))]
internal sealed record PluginPermissionGrant(bool AllowAll, IReadOnlyList<string> Values)
{
    public static readonly PluginPermissionGrant None = new(false, []);
    public static readonly PluginPermissionGrant All = new(true, []);
}

internal sealed class PluginPermissionGrantJsonConverter : JsonConverter<PluginPermissionGrant>
{
    public override PluginPermissionGrant Read(
        ref Utf8JsonReader reader,
        Type typeToConvert,
        JsonSerializerOptions options)
    {
        return reader.TokenType switch
        {
            JsonTokenType.True => PluginPermissionGrant.All,
            JsonTokenType.False => PluginPermissionGrant.None,
            JsonTokenType.Null => PluginPermissionGrant.None,
            JsonTokenType.StartArray => ReadValues(ref reader),
            _ => PluginPermissionGrant.None
        };
    }

    public override void Write(Utf8JsonWriter writer, PluginPermissionGrant value, JsonSerializerOptions options)
    {
        if (value.AllowAll)
        {
            writer.WriteBooleanValue(true);
            return;
        }

        writer.WriteStartArray();
        foreach (var item in value.Values) writer.WriteStringValue(item);

        writer.WriteEndArray();
    }

    private static PluginPermissionGrant ReadValues(ref Utf8JsonReader reader)
    {
        var array = JsonElement.ParseValue(ref reader);
        var values = array.EnumerateArray()
            .Select(item => item.ValueKind == JsonValueKind.String ? item.GetString() : null)
            .OfType<string>()
            .Where(value => !string.IsNullOrEmpty(value))
            .ToArray();
        return new PluginPermissionGrant(false, values);
    }
}

/// <summary>Reads a plugin's declaration files into a runtime descriptor without executing plugin code.</summary>
/// <remarks>
///     A plugin is a directory containing a <c>maieutics.json</c> (the plugin declaration: entrypoints,
///     dependencies, isolation) and optionally a <c>deno.json</c> (package identity: name used for
///     specifiers, exports exposed to other plugins for type imports, permissions). The two are
///     separated: exports never decide worker startup — only <c>maieutics.json</c> entrypoints do.
/// </remarks>
internal static class PluginManifest
{
    /// <summary>The entrypoints key holding the worker map (worker name → script array).
    /// Sibling keys are data entry names (ADR 0033).</summary>
    private const string WorkerSectionName = "worker";
    private const string ComponentsSectionName = "components";

    public static bool TryLoad(
        string directory,
        Permissions.VariableTable? triggerVariables,
        [NotNullWhen(true)] out PluginDescriptor? descriptor,
        out string error)
    {
        return TryLoad(directory, out descriptor, out error, triggerVariables);
    }

    public static bool TryLoad(string directory, [NotNullWhen(true)] out PluginDescriptor? descriptor, out string error)
    {
        return TryLoad(directory, out descriptor, out error, null);
    }

    public static bool TryLoadBuiltIn(string directory, [NotNullWhen(true)] out PluginDescriptor? descriptor,
        out string error)
    {
        if (!TryLoad(directory, out descriptor, out error)) return false;
        var id = Path.GetFileName(Path.TrimEndingDirectorySeparator(directory));
        if (string.IsNullOrWhiteSpace(id))
        {
            error = $"Built-in plugin directory '{directory}' has no name.";
            descriptor = null;
            return false;
        }

        descriptor = descriptor with
        {
            Id = "builtin:" + id,
            IsBuiltIn = true,
            Scope = PluginScope.BuiltIn,
            RegistryModuleIdentity = null
        };
        return true;
    }

    internal static bool IsReservedPluginId(string? id) =>
        id is not null && id.StartsWith("builtin:", StringComparison.OrdinalIgnoreCase);

    private static bool TryLoad(
        string directory,
        [NotNullWhen(true)] out PluginDescriptor? descriptor,
        out string error,
        Permissions.VariableTable? variables)
    {
        descriptor = null;
        var pluginConfigPath = Path.Combine(directory, "maieutics.json");
        if (!File.Exists(pluginConfigPath))
        {
            error = $"No maieutics.json found in '{directory}' (a Maieutics plugin is declared by maieutics.json).";
            return false;
        }

        MaieuticsManifestFile pluginManifest;
        try
        {
            // Editors replace the watched file atomically while a scan can still read the old version.
            using var stream = File.Open(pluginConfigPath, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            using var reader = new StreamReader(stream);
            pluginManifest = JsonSerializer.Deserialize(
                                 reader.ReadToEnd(),
                                 PluginManifestJsonContext.Default.MaieuticsManifestFile) ??
                             throw new JsonException("The manifest is null.");
        }
        catch (JsonException exception)
        {
            error = $"Invalid maieutics.json '{pluginConfigPath}': {exception.Message}";
            return false;
        }

        var id = Path.GetFileName(Path.TrimEndingDirectorySeparator(directory));
        if (IsReservedPluginId(id))
        {
            error = $"Plugin directory '{directory}' uses the reserved builtin:* plugin id namespace.";
            return false;
        }

        var name = ReadPackageName(directory, id);
        IReadOnlyList<PluginWorkerDescriptor> workers;
        IReadOnlyList<PluginDataEntry> dataEntries;
        IReadOnlyList<PluginComponentDescriptor> components;
        IReadOnlyList<string> dataDiagnostics;
        try
        {
            (workers, dataEntries, components, dataDiagnostics) = ReadEntrypoints(pluginManifest.Entrypoints, directory, variables);
        }
        catch (JsonException exception)
        {
            error = exception.Message;
            return false;
        }
        IReadOnlyList<PluginSsrFragmentDescriptor> ssrFragments;
        try
        {
            ssrFragments = ReadSsrFragments(pluginManifest.SsrFragments, directory);
        }
        catch (JsonException exception)
        {
            error = $"Invalid 'ssrFragments' section: {exception.Message}";
            return false;
        }
        IReadOnlyList<PluginFrontendActorDescriptor> frontendActors;
        try
        {
            frontendActors = ReadFrontendActors(pluginManifest.FrontendActors, workers);
        }
        catch (JsonException exception)
        {
            error = $"Invalid 'frontendActors' section: {exception.Message}";
            return false;
        }
        var actorRequester = pluginManifest.ActorRequester;
        if (actorRequester is not null &&
            !workers.Any(worker => string.Equals(worker.ExportName, actorRequester, StringComparison.Ordinal)))
        {
            error = "Invalid 'actorRequester': expected one declared worker export name.";
            return false;
        }
        var permissions = ReadPermissions(ReadPackagePermissions(directory));
        var isolation = pluginManifest.Isolation;
        var dependencies = pluginManifest.Dependencies ?? [];
        var imports = ReadImports(directory);
        // Capabilities are deny-by-default: only names the core's catalog knows are
        // kept, so a manifest can never grant a capability the kernel has not defined.
        var capabilities = (pluginManifest.Capabilities ?? [])
            .Where(PluginCapabilityCatalog.Contains)
            .ToArray();
        IReadOnlyList<PluginExtensionEntry> extensions;
        IReadOnlyList<string> extensionDiagnostics;
        try
        {
            extensions = ReadExtensions(pluginManifest.Extensions, directory, variables, out extensionDiagnostics);
            ValidatePromptTemplateProviders(extensions, workers);
        }
        catch (JsonException exception)
        {
            error = $"Invalid 'extensions' section: {exception.Message}";
            return false;
        }

        var toolPresenters = extensions
            .Where(static entry => entry.Kind == Contributions.ToolPresenterContributionKind.ExtensionKind)
            .Select(entry => Contributions.ToolPresenterContributionKind.Parse(entry.Data))
            .ToArray();
        foreach (var presenter in toolPresenters)
        {
            if (presenter.Provider is { } provider &&
                workers.All(worker => worker.ExportName != provider))
            {
                error = $"ToolPresenter '{presenter.Name}' provider '{provider}' does not name a declared worker export.";
                return false;
            }
            if (presenter.Component is { } componentName &&
                components.All(component => component.Name != componentName))
            {
                error = $"ToolPresenter '{presenter.Name}' component '{componentName}' is not declared under entrypoints.components.";
                return false;
            }
        }
        var allArtifactPresenters = extensions
            .Where(static entry => entry.Kind == Contributions.ArtifactPresenterContributionKind.ExtensionKind)
            .Select(entry => Contributions.ArtifactPresenterContributionKind.Parse(entry.Data))
            .ToArray();
        foreach (var presenter in allArtifactPresenters)
        {
            if (presenter.Provider is { } provider &&
                workers.All(worker => worker.ExportName != provider))
            {
                error = $"ArtifactPresenter '{presenter.Name}' provider '{provider}' does not name a declared worker export.";
                return false;
            }
            if (presenter.Mode == "component" &&
                components.All(component => component.Name != presenter.Name))
            {
                error = $"Component ArtifactPresenter '{presenter.Name}' is not declared under entrypoints.components.";
                return false;
            }
        }

        if (extensions.Any(static entry =>
                entry.Kind == Contributions.ExternalHookCommandContributionKind.ExtensionKind &&
                Contributions.ExternalHookCommandContributionKind.Parse(entry.Data).Type == "prompt") &&
            !capabilities.Contains(ReplCapabilityName.ModelComplete, StringComparer.Ordinal))
        {
            error = "Prompt-based ExternalHookCommand declarations require the model.complete capability.";
            return false;
        }

        // UI interpretation of the declared data entry (ADR 0038 stage 3): a declarative
        // form template the kernel can publish on demand. Same sticky-marker shape as
        // the `mcp` entry — a broken entry never fails the plugin load. This block stays
        // in place (the ui kind is registered B 期 as a text-only catalog entry; its
        // interpretation is deliberately not migrated).
        PluginUiFormDefinition? uiForm = null;
        if (dataEntries.FirstOrDefault(entry => entry.Name == Contributions.UiContributionKind.DataEntry) is { } uiEntry)
        {
            if (uiEntry.Error is { } uiCollectionError)
            {
                uiForm = new PluginUiFormDefinition(null, [], null, null, null,
                    $"The 'ui' data entry could not be collected: {uiCollectionError}");
            }
            else if (uiEntry.Data is { } uiData)
            {
                uiForm = PluginUiFormInterpreter.InterpretUiForm(uiData);
            }
        }

        // MCP interpretation of the declared data entry (ADR 0033): owned by the MCP
        // contribution contract's ParseDeclared — the 'mcp' name is the only source,
        // and a broken entry does not fail the plugin load (the plugin-level sticky
        // error keeps it registered so its previous MCP contribution remains
        // discoverable-but-failed). The extensions entries themselves pass through
        // untouched; their per-entry validation stays in the discovery-time branch.
        IReadOnlyList<McpServerDefinition> mcpServers = [];
        var mcpDeclared = Contributions.McpDiscoverContributionKind.Instance.ParseDeclared(
            new Contributions.ContributionDeclarationContext(id, directory, extensions, dataEntries));
        if (mcpDeclared.Descriptors.Count > 0)
            mcpServers = Contributions.ContributionDescriptorUnwrap.McpServers(mcpDeclared.Descriptors);
        var mcpServersError = mcpDeclared.PluginLevelError;

        // Inspections are the content-observation declaration (ADR 0032): a plugin that
        // declares contentReadAll receives tool results in its post-invoke hooks. Absence
        // means the hooks fire without result payloads.
        var agentHooks = new List<AgentHookGrant>();
        var contentReadAll = false;
        var userInputRead = false;
        var assistantOutputRead = false;
        var toolResultTransform = false;
        var turnStopSubagents = false;
        if (pluginManifest.Inspections is { ValueKind: JsonValueKind.Object } inspections)
        {
            if (inspections.TryGetProperty("agentHooks", out var hooks))
            {
                error = "inspections.agentHooks must map declared workers to unique Agent hook names.";
                if (hooks.ValueKind != JsonValueKind.Object) return false;
                var seen = new HashSet<string>(StringComparer.Ordinal);
                foreach (var entry in hooks.EnumerateObject())
                {
                    if (!seen.Add(entry.Name) || !workers.Any(worker => worker.ExportName == entry.Name) ||
                        entry.Value.ValueKind != JsonValueKind.Array || entry.Value.GetArrayLength() == 0) return false;
                    foreach (var value in entry.Value.EnumerateArray())
                    {
                        if (value.ValueKind != JsonValueKind.String || value.GetString() is not { } point ||
                            point is not (ReplExtensionPointName.AgentToolPreInvoke or ReplExtensionPointName.AgentToolPostInvoke
                                or ReplExtensionPointName.SessionLifecycle or ReplExtensionPointName.UserPromptSubmit
                                or ReplExtensionPointName.TurnStop)) return false;
                        var grant = new AgentHookGrant(entry.Name, point);
                        if (agentHooks.Contains(grant)) return false;
                        agentHooks.Add(grant);
                    }
                }
            }
            if (inspections.TryGetProperty("contentReadAll", out var readAll))
            {
                if (readAll.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                {
                    error = "Invalid 'inspections' section: contentReadAll must be a boolean.";
                    return false;
                }

                contentReadAll = readAll.GetBoolean();
            }

            if (!ReadInspectionBoolean(inspections, "userInputRead", out userInputRead) ||
                !ReadInspectionBoolean(inspections, "assistantOutputRead", out assistantOutputRead) ||
                !ReadInspectionBoolean(inspections, "toolResultTransform", out toolResultTransform) ||
                !ReadInspectionBoolean(inspections, "turnStopSubagents", out turnStopSubagents))
            {
                error = "Invalid 'inspections' section: inspection grants must be booleans.";
                return false;
            }
        }

        var declarativeDiagnosticsPrefix = new List<string>(extensionDiagnostics);
        IReadOnlyList<Contributions.PluginArtifactPresenterDescriptor> artifactPresenters = allArtifactPresenters;
        if (!assistantOutputRead && !contentReadAll && allArtifactPresenters.Length > 0)
        {
            foreach (var presenter in allArtifactPresenters)
                declarativeDiagnosticsPrefix.Add(
                    $"ArtifactPresenter '{presenter.Name}' requires inspections.assistantOutputRead or inspections.contentReadAll.");
            artifactPresenters = [];
        }

        var failurePolicy = pluginManifest.ToolResultTransformFailurePolicy;
        if (failurePolicy is null && pluginManifest.Inspections is { ValueKind: JsonValueKind.Object } inspectionPolicy &&
            inspectionPolicy.TryGetProperty("toolResultTransformFailurePolicy", out var policyElement))
        {
            if (policyElement.ValueKind != JsonValueKind.String)
            {
                error = "Invalid 'toolResultTransformFailurePolicy': expected failOpen or failClosed.";
                return false;
            }

            failurePolicy = policyElement.GetString();
        }

        failurePolicy ??= "failOpen";
        if (failurePolicy.Equals("failOpen", StringComparison.OrdinalIgnoreCase))
            failurePolicy = "failOpen";
        else if (failurePolicy.Equals("failClosed", StringComparison.OrdinalIgnoreCase))
            failurePolicy = "failClosed";
        else
        {
            error = "Invalid 'toolResultTransformFailurePolicy': expected failOpen or failClosed.";
            return false;
        }

        PluginSettingsSchema? settingsSchema = null;
        if (pluginManifest.SettingsSchema is { ValueKind: not JsonValueKind.Null and not JsonValueKind.Undefined } schemaElement)
        {
            try
            {
                settingsSchema = PluginSettingsSchema.Parse(schemaElement);
            }
            catch (JsonException exception)
            {
                error = $"Invalid 'settingsSchema' section: {exception.Message}";
                return false;
            }
        }

        // Triggers (ADR 0036): the kernel owns the declaration plane — kinds are a
        // closed catalog and watch paths expand through the permission store's
        // variable table, so a trigger can never widen what the plugin may read.
        IReadOnlyList<PluginTrigger> triggers;
        try
        {
            triggers = PluginTriggerReader.Read(
                pluginManifest.Triggers,
                variables ?? EmptyVariables());
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or Permissions.PermissionException)
        {
            error = exception.Message;
            return false;
        }

        var declarativeDiagnostics = new List<string>(declarativeDiagnosticsPrefix);
        declarativeDiagnostics.AddRange(dataDiagnostics);

        descriptor = new PluginDescriptor(
            id,
            name,
            directory,
            workers,
            permissions,
            isolation,
            dependencies,
            imports,
            capabilities,
            extensions,
            dataEntries,
            mcpServers,
            triggers,
            declarativeDiagnostics,
            contentReadAll,
            mcpServersError,
            uiForm)
        {
            AgentHooks = agentHooks.ToArray(),
            InstructionSurfacePatterns =
                Contributions.InstructionSurfaceContributionKind.ReadPatterns(extensions),
            InspectionsUserInputRead = userInputRead,
            InspectionsAssistantOutputRead = assistantOutputRead,
            InspectionsToolResultTransform = toolResultTransform,
            ToolResultTransformFailurePolicy = failurePolicy,
            SettingsSchema = settingsSchema,
            InspectionsTurnStopSubagents = turnStopSubagents,
            SsrFragments = ssrFragments,
            FrontendActors = frontendActors,
            ActorRequester = actorRequester,
            ToolPresenters = toolPresenters,
            ArtifactPresenters = artifactPresenters,
            Components = components
        };
        error = string.Empty;
        return true;
    }

    private static bool ReadInspectionBoolean(JsonElement inspections, string name, out bool value)
    {
        value = false;
        if (!inspections.TryGetProperty(name, out var element)) return true;
        if (element.ValueKind is not (JsonValueKind.True or JsonValueKind.False)) return false;
        value = element.GetBoolean();
        return true;
    }

    private static IReadOnlyList<PluginSsrFragmentDescriptor> ReadSsrFragments(
        JsonElement? section,
        string directory)
    {
        if (section is not { ValueKind: not JsonValueKind.Null and not JsonValueKind.Undefined } value)
            return [];
        if (value.ValueKind != JsonValueKind.Object)
            throw new JsonException("expected an object mapping fragment names to module paths.");

        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var fragments = new List<PluginSsrFragmentDescriptor>();
        foreach (var fragment in value.EnumerateObject())
        {
            if (fragments.Count >= 64)
                throw new JsonException("a plugin may declare at most 64 SSR fragments.");
            if (fragment.Name.Length is 0 or > 64 || !char.IsAsciiLetterLower(fragment.Name[0]) ||
                fragment.Name.Any(character =>
                    !char.IsAsciiLetterLower(character) && !char.IsAsciiDigit(character) && character != '-'))
                throw new JsonException($"invalid SSR fragment name '{fragment.Name}'.");
            if (!seen.Add(fragment.Name))
                throw new JsonException($"duplicate SSR fragment name '{fragment.Name}'.");
            if (fragment.Value.ValueKind != JsonValueKind.String)
                throw new JsonException($"SSR fragment '{fragment.Name}' must be a module path string.");
            var modulePath = fragment.Value.GetString();
            if (string.IsNullOrWhiteSpace(modulePath) || modulePath.Length > 512)
                throw new JsonException($"SSR fragment '{fragment.Name}' has an invalid module path.");

            string fullPath;
            try
            {
                fullPath = Path.GetFullPath(Path.Combine(root, modulePath));
            }
            catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
            {
                throw new JsonException($"SSR fragment '{fragment.Name}' has an invalid module path.");
            }
            if (!IsWithinRoot(fullPath, root))
                throw new JsonException($"SSR fragment '{fragment.Name}' escapes the plugin root.");

            fragments.Add(new PluginSsrFragmentDescriptor(
                fragment.Name,
                new Uri(fullPath).AbsoluteUri));
        }
        return fragments;
    }

    private static IReadOnlyList<PluginFrontendActorDescriptor> ReadFrontendActors(
        JsonElement? section,
        IReadOnlyList<PluginWorkerDescriptor> workers)
    {
        if (section is not { ValueKind: not JsonValueKind.Null and not JsonValueKind.Undefined } value)
            return [];
        if (value.ValueKind != JsonValueKind.Object)
            throw new JsonException("expected an object mapping endpoint names to actor descriptors.");

        var seen = new HashSet<string>(StringComparer.Ordinal);
        var endpoints = new List<PluginFrontendActorDescriptor>();
        foreach (var entry in value.EnumerateObject())
        {
            if (endpoints.Count >= 16)
                throw new JsonException("a plugin may declare at most 16 frontend actor endpoints.");
            if (entry.Name.Length is 0 or > 64 || !char.IsAsciiLetterLower(entry.Name[0]) ||
                entry.Name.Any(character =>
                    !char.IsAsciiLetterLower(character) && !char.IsAsciiDigit(character) && character != '-'))
                throw new JsonException($"invalid frontend actor endpoint name '{entry.Name}'.");
            if (!seen.Add(entry.Name))
                throw new JsonException($"duplicate frontend actor endpoint name '{entry.Name}'.");
            if (entry.Value.ValueKind != JsonValueKind.Object)
                throw new JsonException($"frontend actor '{entry.Name}' must be an object.");

            if (!entry.Value.TryGetProperty("actor", out var actorElement) ||
                actorElement.ValueKind != JsonValueKind.String ||
                actorElement.GetString() is not { Length: > 0 and <= 128 } actorName ||
                (!char.IsAsciiLetter(actorName[0]) && actorName[0] is not ('_' or '$')) ||
                actorName.Any(character =>
                    !char.IsAsciiLetterOrDigit(character) && character is not ('_' or '$')))
                throw new JsonException($"frontend actor '{entry.Name}' requires a valid JS export name in 'actor'.");

            string workerName;
            if (entry.Value.TryGetProperty("worker", out var workerElement) &&
                workerElement.ValueKind is not JsonValueKind.Null and not JsonValueKind.Undefined)
            {
                if (workerElement.ValueKind != JsonValueKind.String ||
                    workerElement.GetString() is not { Length: > 0 and <= 512 } explicitWorker)
                    throw new JsonException($"frontend actor '{entry.Name}' has an invalid 'worker' export name.");
                workerName = explicitWorker;
            }
            else if (workers.Count == 1)
            {
                workerName = workers[0].ExportName;
            }
            else
            {
                throw new JsonException(
                    $"frontend actor '{entry.Name}' must specify 'worker' unless the plugin declares exactly one worker.");
            }

            if (workers.All(worker => !string.Equals(worker.ExportName, workerName, StringComparison.Ordinal)))
                throw new JsonException(
                    $"frontend actor '{entry.Name}' worker '{workerName}' does not name a declared worker export.");

            endpoints.Add(new PluginFrontendActorDescriptor(entry.Name, workerName, actorName));
        }

        return endpoints;
    }

    /// <summary>Reads the manifest's `entrypoints` section. The top-level key is the
    /// entry KIND, never a name: `worker` holds the worker map (worker name → script
    /// array, the first script starting one worker, the rest same-worker helpers);
    /// catalogued data names (the contribution kind catalog's data-entry names) hold a
    /// string path to a file the kernel collects and interprets instead of launching
    /// (ADR 0033);
    /// unknown names holding a string are collected but inert with a visible diagnostic
    /// (forward compatibility, same rule as unknown extension kinds). Structural
    /// violations fail the manifest — including an array under an unknown name, which
    /// is almost certainly a pre-hierarchy worker declaration missing its `worker`
    /// wrapper. A data file that cannot be collected only marks its entry.</summary>
    private static (
        IReadOnlyList<PluginWorkerDescriptor> Workers,
        IReadOnlyList<PluginDataEntry> DataEntries,
        IReadOnlyList<PluginComponentDescriptor> Components,
        IReadOnlyList<string> Diagnostics)
        ReadEntrypoints(JsonElement? entrypoints, string directory, Permissions.VariableTable? variables)
    {
        var workers = new List<PluginWorkerDescriptor>();
        var dataEntries = new List<PluginDataEntry>();
        var components = new List<PluginComponentDescriptor>();
        var diagnostics = new List<string>();
        if (entrypoints is not { ValueKind: JsonValueKind.Object } section)
        {
            if (entrypoints is { ValueKind: not JsonValueKind.Null and not JsonValueKind.Undefined })
                throw new JsonException("The 'entrypoints' section must be an object.");
            return (workers, dataEntries, components, diagnostics);
        }

        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
        foreach (var entry in section.EnumerateObject())
        {
            if (string.Equals(entry.Name, WorkerSectionName, StringComparison.Ordinal))
            {
                if (entry.Value.ValueKind is not JsonValueKind.Object)
                    throw new JsonException(
                        "The 'worker' entrypoints section must be an object of worker name → script array.");
                foreach (var worker in entry.Value.EnumerateObject())
                    if (TryReadWorker(root, worker) is { } descriptor)
                        workers.Add(descriptor);
                continue;
            }

            if (string.Equals(entry.Name, ComponentsSectionName, StringComparison.Ordinal))
            {
                components.AddRange(ReadComponents(root, entry.Value));
                continue;
            }

            switch (entry.Value.ValueKind)
            {
                case JsonValueKind.String:
                    var dataPath = entry.Value.GetString();
                    if (string.IsNullOrWhiteSpace(dataPath))
                    {
                        dataEntries.Add(new PluginDataEntry(entry.Name, null, "The data entry path is empty."));
                        break;
                    }

                    // The catalog owns the data-entry grammar (exact-match routing —
                    // the declared spelling is recorded verbatim so existing
                    // fingerprints stay byte-stable, ADR 0040 decision 7); unknown
                    // names are collected but inert, with the catalog-generated
                    // diagnostic.
                    if (Contributions.ContributionKindCatalog.ByDataEntryName(entry.Name) is null)
                        diagnostics.Add(Contributions.ContributionKindCatalog.UnknownDataEntryDiagnostic(entry.Name));
                    dataEntries.Add(CollectDataEntry(root, entry.Name, dataPath, variables));
                    break;

                case JsonValueKind.Array when
                    Contributions.ContributionKindCatalog.ByDataEntryName(entry.Name) is not null:
                    throw new JsonException(
                        $"The entrypoint '{entry.Name}' is a catalogued data entry and requires a string path, not a script array.");

                default:
                    throw new JsonException(
                        Contributions.ContributionKindCatalog.UnknownEntrypointSectionDiagnostic(entry.Name));
            }
        }

        return (workers, dataEntries, components, diagnostics);
    }

    private static IReadOnlyList<PluginComponentDescriptor> ReadComponents(string root, JsonElement section)
    {
        if (section.ValueKind != JsonValueKind.Object)
            throw new JsonException("The 'components' entrypoints section must be an object of name → module path.");
        var components = new List<PluginComponentDescriptor>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var component in section.EnumerateObject())
        {
            if (components.Count >= 32)
                throw new JsonException("a plugin may declare at most 32 components.");
            if (component.Name.Length is 0 or > 64 || !char.IsAsciiLetterLower(component.Name[0]) ||
                component.Name.Any(character =>
                    !char.IsAsciiLetterLower(character) && !char.IsAsciiDigit(character) && character != '-'))
                throw new JsonException($"invalid component name '{component.Name}'.");
            if (!seen.Add(component.Name))
                throw new JsonException($"duplicate component name '{component.Name}'.");
            if (component.Value.ValueKind != JsonValueKind.String ||
                component.Value.GetString() is not { } modulePath ||
                modulePath.Length is 0 or > 512)
                throw new JsonException($"component '{component.Name}' must be a module path string.");
            string fullPath;
            try
            {
                fullPath = Path.GetFullPath(Path.Combine(root, modulePath));
            }
            catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
            {
                throw new JsonException($"component '{component.Name}' has an invalid module path.");
            }
            if (!IsWithinRoot(fullPath, root))
                throw new JsonException($"component '{component.Name}' escapes the plugin root.");
            if (!File.Exists(fullPath))
                throw new JsonException($"component '{component.Name}' module '{modulePath}' does not exist.");
            byte[] bytes;
            try
            {
                bytes = File.ReadAllBytes(fullPath);
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
            {
                throw new JsonException($"component '{component.Name}' module '{modulePath}' cannot be read.");
            }
            if (bytes.Length is 0 or > 200_000)
                throw new JsonException($"component '{component.Name}' module exceeds the 200 KB source limit.");
            components.Add(new PluginComponentDescriptor(
                component.Name,
                new Uri(fullPath).AbsoluteUri,
                Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes))));
        }
        return components;
    }

    /// <summary>Reads one code entrypoint's script array. The first non-empty script is
    /// the worker's entry module and must resolve inside the plugin root; anything else
    /// is a tolerant skip, matching the historical behavior for malformed arrays.</summary>
    private static PluginWorkerDescriptor? TryReadWorker(string root, JsonProperty entry)
    {
        if (string.IsNullOrWhiteSpace(entry.Name)) return null;
        // The manifest export name is reserved for declarative entries: a worker
        // export with this name would be shadowed by the manifest discovery branch.
        if (string.Equals(entry.Name, PluginHostManager.ManifestExportName, StringComparison.Ordinal))
            throw new JsonException(
                $"The entrypoint name '{PluginHostManager.ManifestExportName}' is reserved.");
        if (entry.Value.ValueKind is not JsonValueKind.Array)
            throw new JsonException(
                $"The worker '{entry.Name}' must be declared as a script array.");

        var entryScript = entry.Value.EnumerateArray()
            .Where(static item => item.ValueKind == JsonValueKind.String)
            .Select(static item => item.GetString())
            .FirstOrDefault(static value => !string.IsNullOrWhiteSpace(value));
        if (entryScript is null) return null;

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(Path.Combine(root, entryScript));
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }

        // Directory traversal protection: the resolved path must stay inside the plugin root.
        if (!IsWithinRoot(fullPath, root)) return null;

        return new PluginWorkerDescriptor(entry.Name, new Uri(fullPath).AbsoluteUri);
    }

    private static Permissions.VariableTable EmptyVariables()
    {
        return new Permissions.VariableTable(
            new EmptyTriggerVariableSource());
    }

    private sealed class EmptyTriggerVariableSource : Execution.IPermissionVariableSource
    {
        public string? GetVariable(string name) => null;
    }

    /// <summary>Collects one string-valued data entry: expands <c>${env.*}</c>/
    /// <c>${var.*}</c> tokens through the manifest variable table (framework §5 — the
    /// mcp.json data path joins the skills roots' interpolation parity; a path without
    /// tokens is returned unchanged, so every existing declaration collects
    /// identically), resolves the path inside the plugin root, and parses the file as
    /// JSON. Any failure — an unresolvable variable, an escaping path, a missing or
    /// invalid file — rides the entry as an error marker: the plugin stays loaded, and
    /// the entry's interpreter treats a failed collection as no data (for 'mcp', the
    /// sticky-last-good marker).</summary>
    private static PluginDataEntry CollectDataEntry(
        string root,
        string name,
        string relativePath,
        Permissions.VariableTable? variables)
    {
        string expandedPath;
        try
        {
            expandedPath = variables is { } table ? table.Expand(relativePath) : relativePath;
        }
        catch (Permissions.PermissionException exception)
        {
            return new PluginDataEntry(
                name,
                null,
                $"The data entry path '{relativePath}' cannot be expanded: {exception.Message}");
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(Path.Combine(root, expandedPath));
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return new PluginDataEntry(name, null, $"The data entry path '{expandedPath}' is not a valid path.");
        }

        if (!IsWithinRoot(fullPath, root))
            return new PluginDataEntry(name, null, $"The data entry path '{expandedPath}' resolves outside the plugin root.");

        if (!File.Exists(fullPath))
            return new PluginDataEntry(name, null, $"The data entry file '{expandedPath}' does not exist.");

        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(fullPath));
            return new PluginDataEntry(name, document.RootElement.Clone(), null);
        }
        catch (JsonException exception)
        {
            return new PluginDataEntry(name, null, $"Invalid JSON in '{expandedPath}': {exception.Message}");
        }
    }

    /// <summary>Parses the manifest's declarative `extensions` section. The section must
    /// be an object of kind → entry arrays (structural failures fail the plugin, matching
    /// maieutics.json strictness); entry data is carried raw for the kind's kernel
    /// interpreter. Unknown kinds are dropped with a diagnostic, never honored.</summary>
    private static IReadOnlyList<PluginExtensionEntry> ReadExtensions(
        JsonElement? section,
        string root,
        Permissions.VariableTable? variables,
        out IReadOnlyList<string> diagnostics)
    {
        var found = new List<string>();
        var entries = new List<PluginExtensionEntry>();
        if (section is not { ValueKind: JsonValueKind.Object } objectSection)
        {
            if (section is { ValueKind: not JsonValueKind.Null and not JsonValueKind.Undefined })
                throw new JsonException("The 'extensions' section must be an object.");
            diagnostics = found.AsReadOnly();
            return entries;
        }

        foreach (var kind in objectSection.EnumerateObject())
        {
            // The catalog owns the extensions grammar (case-insensitive routing
            // recording the canonical spelling); unknown kinds are dropped with the
            // catalog-generated diagnostic, never honored.
            var extensionContract = Contributions.ContributionKindCatalog.ByExtensionKind(kind.Name);
            if (extensionContract is Contributions.SandboxProfileContributionKind)
            {
                ReadSandboxProfileExtension(kind.Name, kind.Value, root, variables, entries);
                continue;
            }

            if (kind.Value.ValueKind != JsonValueKind.Array)
                throw new JsonException($"The 'extensions.{kind.Name}' section must be an array of entries.");

            if (extensionContract is null)
            {
                found.Add(Contributions.ContributionKindCatalog.UnknownExtensionKindDiagnostic(kind.Name));
                continue;
            }

            var subagentProfileNames = new HashSet<string>(StringComparer.Ordinal);
            var compactionPromptNames = new HashSet<string>(StringComparer.Ordinal);
            foreach (var entry in kind.Value.EnumerateArray())
            {
                if (entry.ValueKind != JsonValueKind.Object)
                    throw new JsonException(
                        $"The 'extensions.{kind.Name}' entries must be objects.");

                if (extensionContract is Contributions.InstructionSurfaceContributionKind)
                {
                    if (entries.Count(item => item.Kind == extensionContract.KindName) >=
                        Contributions.InstructionSurfaceContributionKind.MaximumPatterns)
                        throw new JsonException(
                            $"A plugin can declare up to {Contributions.InstructionSurfaceContributionKind.MaximumPatterns} instruction-surface patterns.");
                    _ = Contributions.InstructionSurfaceContributionKind.ParsePattern(entry);
                }

                if (extensionContract is Contributions.ExternalHookCommandContributionKind)
                {
                    if (entries.Count(item => item.Kind == extensionContract.KindName) >=
                        Contributions.ExternalHookCommandContributionKind.MaximumHooks)
                        throw new JsonException(
                            $"A plugin can declare at most {Contributions.ExternalHookCommandContributionKind.MaximumHooks} external hooks.");
                    _ = Contributions.ExternalHookCommandContributionKind.Parse(entry);
                }

                if (extensionContract is Contributions.SubagentProfileContributionKind)
                {
                    if (entries.Count(item => item.Kind == extensionContract.KindName) >=
                        Contributions.SubagentProfileContributionKind.MaximumProfiles)
                        throw new JsonException(
                            $"A plugin can declare up to {Contributions.SubagentProfileContributionKind.MaximumProfiles} subagent profiles.");
                    var profile = Contributions.SubagentProfileContributionKind.Parse(entry);
                    if (!subagentProfileNames.Add(profile.Name))
                        throw new JsonException(
                            $"The 'extensions.{kind.Name}' section contains duplicate profile name '{profile.Name}'.");
                }

                if (extensionContract is Contributions.CompactionPromptContributionKind)
                {
                    if (entries.Count(item => item.Kind == extensionContract.KindName) >=
                        Contributions.CompactionPromptContributionKind.MaximumEntries)
                        throw new JsonException(
                            $"A plugin can declare up to {Contributions.CompactionPromptContributionKind.MaximumEntries} compaction prompts.");
                    if (entry.TryGetProperty("provider", out _))
                        _ = Contributions.CompactionPromptContributionKind.ParseProvider(entry);
                    else
                    {
                        var prompt = Contributions.CompactionPromptContributionKind.ParseStatic(entry, "manifest");
                        if (!compactionPromptNames.Add(prompt.Name))
                            throw new JsonException(
                                $"The 'extensions.{kind.Name}' section contains duplicate directive name '{prompt.Name}'.");
                    }
                }

                if (extensionContract is Contributions.PromptTemplateContributionKind)
                {
                    if (entries.Count(item => item.Kind == extensionContract.KindName) >=
                        Contributions.PromptTemplateContributionKind.MaximumTemplates)
                        throw new JsonException(
                            $"A plugin can declare up to {Contributions.PromptTemplateContributionKind.MaximumTemplates} prompt templates.");
                    if (entry.TryGetProperty("provider", out _))
                    {
                        var provider = Contributions.PromptTemplateContributionKind.ParseProvider(entry);
                        if (compactionPromptNames.Contains("template:" + provider.Name))
                            throw new JsonException(
                                $"The 'extensions.{kind.Name}' section contains duplicate template name '{provider.Name}'.");
                        compactionPromptNames.Add("template:" + provider.Name);
                    }
                    else
                    {
                        var template = Contributions.PromptTemplateContributionKind.ParseStatic(entry, "manifest");
                        if (compactionPromptNames.Contains("template:" + template.Name) ||
                            entries.Any(item => item.Kind == extensionContract.KindName &&
                                !item.Data.TryGetProperty("provider", out _) &&
                                item.Data.TryGetProperty("name", out var existingName) &&
                                existingName.ValueKind == JsonValueKind.String &&
                                existingName.GetString() == template.Name))
                            throw new JsonException(
                                $"The 'extensions.{kind.Name}' section contains duplicate template name '{template.Name}'.");
                        compactionPromptNames.Add("template:" + template.Name);
                    }
                }

                if (extensionContract is Contributions.SessionTitleContributionKind)
                {
                    if (entries.Count(item => item.Kind == extensionContract.KindName) >=
                        Contributions.SessionTitleContributionKind.MaximumProviders)
                        throw new JsonException("A plugin can declare at most 4 session-title providers.");
                    _ = Contributions.SessionTitleContributionKind.ParseProvider(entry);
                }
                if (extensionContract is Contributions.ToolPresenterContributionKind)
                {
                    if (entries.Count(item => item.Kind == extensionContract.KindName) >=
                        Contributions.ToolPresenterContributionKind.MaximumPresenters)
                        throw new JsonException(
                            $"A plugin can declare up to {Contributions.ToolPresenterContributionKind.MaximumPresenters} tool presenters.");
                    _ = Contributions.ToolPresenterContributionKind.Parse(entry);
                }
                if (extensionContract is Contributions.ArtifactPresenterContributionKind)
                {
                    if (entries.Count(item => item.Kind == extensionContract.KindName) >=
                        Contributions.ArtifactPresenterContributionKind.MaximumPresenters)
                        throw new JsonException(
                            $"A plugin can declare up to {Contributions.ArtifactPresenterContributionKind.MaximumPresenters} artifact presenters.");
                    _ = Contributions.ArtifactPresenterContributionKind.Parse(entry);
                }
                entries.Add(new PluginExtensionEntry(extensionContract.KindName, entry.Clone()));
            }
        }

        diagnostics = found.AsReadOnly();
        return entries;
    }

    private const int MaxSandboxProfiles = 16;
    private const int MaxSandboxProfileFileBytes = 256 * 1024;

    private static void ReadSandboxProfileExtension(
        string declaredKindName,
        JsonElement value,
        string root,
        Permissions.VariableTable? variables,
        List<PluginExtensionEntry> entries)
    {
        var canonicalKind = Contributions.SandboxProfileContributionKind.Instance.KindName;
        var remaining = MaxSandboxProfiles - entries.Count(entry => entry.Kind == canonicalKind);

        void CheckCapacity()
        {
            if (remaining <= 0)
                throw new JsonException($"A plugin can declare up to {MaxSandboxProfiles} sandbox profiles.");
        }

        void AddProfile(JsonElement profileElement)
        {
            CheckCapacity();
            if (profileElement.ValueKind != JsonValueKind.Object)
                throw new JsonException($"The 'extensions.{declaredKindName}' entries must be objects or relative JSON file paths.");
            var declaration = Contributions.SandboxProfileContributionKind.ParseDeclaration(profileElement);
            entries.Add(new PluginExtensionEntry(canonicalKind, profileElement.Clone()) { SandboxProfile = declaration });
            remaining--;
        }

        void AddEntry(JsonElement item)
        {
            if (item.ValueKind == JsonValueKind.String)
            {
                CheckCapacity();
                LoadSandboxProfileEntriesFromFile(root, item.GetString(), variables, AddProfile);
            }
            else AddProfile(item);
        }

        switch (value.ValueKind)
        {
            case JsonValueKind.String:
            case JsonValueKind.Object:
                AddEntry(value);
                break;

            case JsonValueKind.Array:
                foreach (var item in value.EnumerateArray()) AddEntry(item);
                break;

            default:
                throw new JsonException(
                    $"The 'extensions.{declaredKindName}' section must be a relative JSON file path, a profile object, or an array of entries.");
        }
    }

    private static void LoadSandboxProfileEntriesFromFile(
        string root,
        string? relativePath,
        Permissions.VariableTable? variables,
        Action<JsonElement> addProfile)
    {
        if (string.IsNullOrWhiteSpace(relativePath) || relativePath.Any(char.IsControl))
            throw new JsonException("SandboxProfile file path must be a non-empty relative path.");

        string expandedPath;
        try
        {
            expandedPath = variables is { } table ? table.Expand(relativePath) : relativePath;
        }
        catch (Permissions.PermissionException exception)
        {
            throw new JsonException($"The SandboxProfile file path '{relativePath}' cannot be expanded: {exception.Message}", exception);
        }

        if (string.IsNullOrWhiteSpace(expandedPath) || expandedPath.Any(char.IsControl) || Path.IsPathRooted(expandedPath))
            throw new JsonException($"The SandboxProfile file path '{relativePath}' must be a relative path inside the plugin root.");

        var normalizedRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(Path.Combine(normalizedRoot, expandedPath));
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            throw new JsonException($"The SandboxProfile file path '{expandedPath}' is not a valid path.", exception);
        }

        if (!IsWithinRoot(fullPath, normalizedRoot))
            throw new JsonException($"The SandboxProfile file path '{expandedPath}' resolves outside the plugin root.");

        if (!File.Exists(fullPath))
            throw new JsonException($"The SandboxProfile file '{expandedPath}' does not exist.");

        ValidatePathLinksWithinRoot(fullPath, normalizedRoot, expandedPath);

        byte[] content;
        try
        {
            using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read);
            using var buffer = new MemoryStream();
            var chunk = new byte[8192];
            int read;
            while ((read = stream.Read(chunk, 0, chunk.Length)) > 0)
            {
                if (buffer.Length + read > MaxSandboxProfileFileBytes)
                    throw new JsonException($"The SandboxProfile file '{expandedPath}' exceeds the {MaxSandboxProfileFileBytes}-byte limit.");
                buffer.Write(chunk, 0, read);
            }
            content = buffer.ToArray();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            throw new JsonException($"The SandboxProfile file '{expandedPath}' could not be read.", exception);
        }

        using var document = JsonDocument.Parse(content);
        if (document.RootElement.ValueKind == JsonValueKind.Object)
        {
            addProfile(document.RootElement);
            return;
        }

        if (document.RootElement.ValueKind == JsonValueKind.Array)
        {
            var count = document.RootElement.GetArrayLength();
            if (count == 0)
                throw new JsonException($"The SandboxProfile file '{expandedPath}' must contain at least one profile object.");
            foreach (var item in document.RootElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                    throw new JsonException($"The SandboxProfile file '{expandedPath}' entries must be JSON objects.");
                addProfile(item);
            }
            return;
        }

        throw new JsonException($"The SandboxProfile file '{expandedPath}' must contain a JSON object or an array of profile objects.");
    }

    private static void ValidatePathLinksWithinRoot(string fullPath, string normalizedRoot, string displayPath)
    {
        var physicalRoot = new DirectoryInfo(normalizedRoot).ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? normalizedRoot;
        physicalRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(physicalRoot));

        var current = fullPath;
        while (!string.Equals(current, normalizedRoot, StringComparison.Ordinal) &&
               current.Length > normalizedRoot.Length)
        {
            FileSystemInfo info = File.Exists(current) ? new FileInfo(current) : new DirectoryInfo(current);
            if (info.ResolveLinkTarget(returnFinalTarget: true) is { } target)
            {
                var physicalTarget = Path.TrimEndingDirectorySeparator(Path.GetFullPath(target.FullName));
                if (!IsWithinRoot(physicalTarget, physicalRoot))
                    throw new JsonException($"The SandboxProfile file path '{displayPath}' follows a symbolic link outside the plugin root.");
            }
            var parent = Path.GetDirectoryName(current);
            if (string.IsNullOrEmpty(parent) || string.Equals(parent, current, StringComparison.Ordinal)) break;
            current = parent;
        }
    }

    /// <summary>Validates that each prompt template provider names a declared worker export.</summary>
    private static void ValidatePromptTemplateProviders(
        IReadOnlyList<PluginExtensionEntry> extensions,
        IReadOnlyList<PluginWorkerDescriptor> workers)
    {
        foreach (var entry in extensions)
        {
            if (entry.Kind != Contributions.PromptTemplateContributionKind.ExtensionKind ||
                !entry.Data.TryGetProperty("provider", out _)) continue;
            var provider = Contributions.PromptTemplateContributionKind.ParseProvider(entry.Data);
            if (workers.All(worker => !string.Equals(worker.ExportName, provider.Export, StringComparison.Ordinal)))
                throw new JsonException(
                    $"PromptTemplate provider '{provider.Export}' does not name a declared worker export.");
        }
    }

    /// <summary>Reads the package name from deno.json (falling back to the directory name).</summary>
    private static string ReadPackageName(string directory, string fallback)
    {
        var denoJson = Path.Combine(directory, "deno.json");
        if (!File.Exists(denoJson)) return fallback;
        try
        {
            var manifest = JsonSerializer.Deserialize(
                               File.ReadAllText(denoJson),
                               PluginManifestJsonContext.Default.PluginManifestFile) ??
                           throw new JsonException("The manifest is null.");
            return manifest.Name ?? fallback;
        }
        catch (JsonException)
        {
            return fallback;
        }
    }

    private static PluginManifestPermissionSet? ReadPackagePermissions(string directory)
    {
        var denoJson = Path.Combine(directory, "deno.json");
        if (!File.Exists(denoJson)) return null;
        try
        {
            var manifest = JsonSerializer.Deserialize(
                               File.ReadAllText(denoJson),
                               PluginManifestJsonContext.Default.PluginManifestFile) ??
                           throw new JsonException("The manifest is null.");
            return manifest.Permissions?.Default;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>Reads the plugin's declared <c>deno.json</c> <c>imports</c> for the
    /// runtime import-map merge. Malformed or missing declarations yield no entries.</summary>
    internal static IReadOnlyList<PluginImportEntry> ReadImports(string directory)
    {
        var denoJson = Path.Combine(directory, "deno.json");
        if (!File.Exists(denoJson)) return [];
        try
        {
            var manifest = JsonSerializer.Deserialize(
                File.ReadAllText(denoJson),
                PluginManifestJsonContext.Default.PluginManifestFile);
            return PluginImportReader.Read(manifest?.Imports);
        }
        catch (JsonException)
        {
            return [];
        }
    }

    /// <summary>Whether <paramref name="fullPath"/> stays inside <paramref name="root"/> (no `..` escape).</summary>
    private static bool IsWithinRoot(string fullPath, string root)
    {
        var relative = Path.GetRelativePath(root, fullPath);
        return !Path.IsPathRooted(relative) &&
               relative != ".." &&
               !relative.StartsWith($"..{Path.DirectorySeparatorChar}", StringComparison.Ordinal);
    }

    /// <summary>
    ///     Resolves the local (file/relative) targets of a project's deno.json imports to their
    ///     package directories. Remote (jsr:/npm:/http) imports are skipped: they are resolved by the
    ///     Deno toolchain during install, not by the kernel.
    /// </summary>
    internal static IEnumerable<string> ReadLocalImportTargets(string projectDirectory)
    {
        var denoJson = Path.Combine(projectDirectory, "deno.json");
        if (!File.Exists(denoJson)) yield break;

        JsonElement imports;
        try
        {
            using var document = JsonDocument.Parse(File.ReadAllText(denoJson));
            imports = document.RootElement.TryGetProperty("imports", out var value)
                ? value.Clone()
                : default;
        }
        catch (JsonException)
        {
            yield break;
        }
        if (imports.ValueKind != JsonValueKind.Object) yield break;

        foreach (var property in imports.EnumerateObject())
        {
            if (property.Value.ValueKind != JsonValueKind.String) continue;
            var target = property.Value.GetString();
            if (string.IsNullOrWhiteSpace(target)) continue;
            if (target.StartsWith("jsr:", StringComparison.Ordinal) ||
                target.StartsWith("npm:", StringComparison.Ordinal) ||
                target.StartsWith("http", StringComparison.Ordinal))
                continue;

            string fullPath;
            try
            {
                fullPath = Path.GetFullPath(target, projectDirectory);
            }
            catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
            {
                continue;
            }
            yield return fullPath;
        }
    }

    internal static PluginPermissionGrants ReadPermissions(PluginManifestPermissionSet? set)
    {
        return new PluginPermissionGrants(
            set?.Env ?? PluginPermissionGrant.None,
            set?.Net ?? PluginPermissionGrant.None,
            set?.Read ?? PluginPermissionGrant.None,
            set?.Write ?? PluginPermissionGrant.None,
            set?.Run ?? PluginPermissionGrant.None,
            set?.Ffi ?? PluginPermissionGrant.None,
            set?.Sys ?? PluginPermissionGrant.None,
            set?.Import ?? PluginPermissionGrant.None);
    }
}

[JsonSourceGenerationOptions(
    PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase,
    AllowOutOfOrderMetadataProperties = true,
    UnmappedMemberHandling = JsonUnmappedMemberHandling.Skip)]
[JsonSerializable(typeof(MaieuticsManifestFile))]
[JsonSerializable(typeof(PluginManifestFile))]
[JsonSerializable(typeof(PluginManifestPermissions))]
[JsonSerializable(typeof(PluginManifestPermissionSet))]
[JsonSerializable(typeof(PluginPermissionGrant))]
[JsonSerializable(typeof(PluginManifestMaieutics))]
internal sealed partial class PluginManifestJsonContext : JsonSerializerContext;

/// <summary>The plugin declaration file (maieutics.json): entrypoints (code arrays and
/// data paths), dependencies, isolation.</summary>
internal sealed record MaieuticsManifestFile(
    JsonElement? Entrypoints = null,
    JsonElement? SsrFragments = null,
    JsonElement? FrontendActors = null,
    IReadOnlyList<string>? Dependencies = null,
    string? Isolation = null,
    IReadOnlyList<string>? Capabilities = null,
    JsonElement? Extensions = null,
    JsonElement? Inspections = null,
    JsonElement? Triggers = null,
    JsonElement? SettingsSchema = null,
    string? ToolResultTransformFailurePolicy = null,
    string? ActorRequester = null);

/// <summary>The package identity file (deno.json), read for name and permissions only.</summary>
internal sealed record PluginManifestFile(
    string? Name = null,
    JsonElement? Exports = null,
    PluginManifestPermissions? Permissions = null,
    PluginManifestMaieutics? Maieutics = null,
    JsonElement? Imports = null);

internal sealed record PluginManifestPermissions(PluginManifestPermissionSet? Default = null);

internal sealed record PluginManifestPermissionSet(
    PluginPermissionGrant? Env = null,
    PluginPermissionGrant? Net = null,
    PluginPermissionGrant? Read = null,
    PluginPermissionGrant? Write = null,
    PluginPermissionGrant? Run = null,
    PluginPermissionGrant? Ffi = null,
    PluginPermissionGrant? Sys = null,
    PluginPermissionGrant? Import = null);

/// <summary>Legacy deno.json <c>maieutics</c> field; retained for tolerant parsing, no longer authoritative.</summary>
internal sealed record PluginManifestMaieutics(
    string? Isolation = null,
    IReadOnlyList<string>? Dependencies = null);
