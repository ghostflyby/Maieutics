using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Maieutics.Plugins;

internal sealed record PluginDeclarationReviewItem(string Kind, string Name, string? Value = null);

/// <summary>
///     Canonical fingerprint of a plugin's security-relevant declaration surface (ADR 0037).
///     Approval records persist this fingerprint; a descriptor whose fingerprint no longer
///     matches the recorded one is unapproved until the user re-approves it.
/// </summary>
/// <remarks>
///     The fingerprint covers declarations only — never module code — so editing an approved
///     plugin's source keeps its approval, while any change to entrypoints, permissions,
///     dependencies, isolation, SSR fragments, actor requester, capabilities, extensions, data
///     entries, MCP servers, triggers, settings schema, or content observation revokes it.
///     Canonicalization follows the
///     <see cref="Mcp.McpServerDefinition.CreateGenerationKey" /> style (fixed field order,
///     Ordinal-sorted lists, length-prefixed UTF-8 into SHA-256), and embedded JSON data is
///     canonicalized recursively so formatting-only manifest edits do not revoke approval.
/// </remarks>
internal static class PluginDeclarationFingerprint
{
    internal static PluginDeclarationReviewItem[] Describe(PluginDescriptor descriptor)
    {
        List<PluginDeclarationReviewItem> items = [.. DescribeGrants(descriptor.Permissions)];
        items.Add(new("isolation", descriptor.Isolation ?? "default"));
        items.AddRange(descriptor.Workers.Select(worker => new PluginDeclarationReviewItem(
            "entrypoint", worker.ExportName, SafeAddress(worker.EntryUrl))));
        if (descriptor.ActorRequester is { } actorRequester)
            items.Add(new("actorRequester", "worker", actorRequester));
        if (descriptor.CompatibilityFormat is { Length: > 0 } format)
            items.Add(new("compatibility", "format", format));
        foreach (var hookEntry in descriptor.Extensions.Where(static entry =>
                     entry.Kind == Contributions.ExternalHookCommandContributionKind.ExtensionKind))
        {
            var hook = Contributions.ExternalHookCommandContributionKind.Parse(hookEntry.Data);
            var detail = hook.Type == "command"
                ? $"{hook.Event} matcher={hook.Matcher ?? "*"} timeoutMs={hook.TimeoutMs} sandbox=require command={hook.Command}"
                : $"{hook.Event} matcher={hook.Matcher ?? "*"} timeoutMs={hook.TimeoutMs} type=prompt";
            items.Add(new("externalHookCommand", hook.Name, detail));
        }
        foreach (var diagnostic in descriptor.CompatibilityDiagnostics)
            items.Add(new("compatibilityDiagnostic", descriptor.CompatibilityFormat ?? "compatibility", diagnostic));
        items.AddRange(descriptor.Dependencies.Select(name => new PluginDeclarationReviewItem("dependency", name)));
        items.AddRange(descriptor.SsrFragments
            .OrderBy(fragment => fragment.Name, StringComparer.Ordinal)
            .Select(fragment => new PluginDeclarationReviewItem(
                "ssrFragment", fragment.Name, SafeAddress(fragment.EntryUrl))));
        items.AddRange(descriptor.FrontendActors
            .OrderBy(endpoint => endpoint.Name, StringComparer.Ordinal)
            .Select(endpoint => new PluginDeclarationReviewItem(
                "frontendActor", endpoint.Name, $"{endpoint.Worker} → {endpoint.Actor}")));
        items.AddRange(descriptor.Components
            .OrderBy(component => component.Name, StringComparer.Ordinal)
            .Select(component => new PluginDeclarationReviewItem(
                "component", component.Name, $"{SafeAddress(component.EntryUrl)} #{component.SourceHash}")));
        items.AddRange(descriptor.Capabilities.Select(name => new PluginDeclarationReviewItem("capability", name)));
        items.AddRange(descriptor.Extensions.Select(entry => new PluginDeclarationReviewItem(
            "extension", entry.Kind, Digest(CanonicalJson(entry.Data)))));
        foreach (var entry in descriptor.Extensions)
        {
            if (entry.PermissionProfile is not { } profile) continue;
            items.Add(new("permissions.scopes", profile.Name, profile.Layer.Scopes.ToString()));
            if (profile.Dynamic) items.Add(new("permissions.dynamic", profile.Name, "true"));
            if (profile.Data.TryGetProperty("platforms", out var platforms))
                items.Add(new("permissions.platforms", profile.Name, CanonicalJson(platforms)));
            foreach (var (kind, rules) in profile.Layer.Kinds)
            {
                var label = $"permissions.{Permissions.PermissionKinds.GetName(kind)}";
                var redact = kind is Permissions.PermissionKind.Net or Permissions.PermissionKind.Import;
                if (rules.AllowAll) items.Add(new(label, profile.Name, "*"));
                if (rules.DenyAll) items.Add(new(label + ".deny", profile.Name, "*"));
                foreach (var path in rules.Allow) items.Add(new(label, profile.Name, redact ? SafeAddress(path) : path));
                foreach (var path in rules.Deny) items.Add(new(label + ".deny", profile.Name, redact ? SafeAddress(path) : path));
            }
            items.AddRange(profile.Layer.EnvironmentDefaults
                .OrderBy(static pair => pair.Key, StringComparer.Ordinal)
                .Select(pair => new PluginDeclarationReviewItem("permissions.environment", profile.Name, $"{pair.Key}={pair.Value}")));
        }
        items.AddRange(descriptor.DataEntries.Select(entry => new PluginDeclarationReviewItem(
            "data", entry.Name, entry.Error is null ? Digest(CanonicalJson(entry.Data)) : "unavailable")));
        items.AddRange(descriptor.McpServers.Select(server => new PluginDeclarationReviewItem(
            "mcp", server.Id, Digest(server.GenerationKey))));
        items.AddRange(descriptor.Triggers.Select(trigger => new PluginDeclarationReviewItem(
            "trigger", trigger.Name, $"{trigger.Kind} → {PluginTrigger.ActionName(trigger.Action)} " +
                $"({Digest(string.Join("\n", trigger.WatchPaths.Order(StringComparer.Ordinal)) + "|" +
                    trigger.Depth?.ToString(System.Globalization.CultureInfo.InvariantCulture) + "|" +
                    trigger.CronExpression + "|" +
                    trigger.IntervalSeconds?.ToString(System.Globalization.CultureInfo.InvariantCulture))})")));
        foreach (var hook in descriptor.AgentHooks) items.Add(new("agentHook", hook.ExportName, hook.Point));
        if (descriptor.InspectionsContentReadAll) items.Add(new("observation", "contentReadAll"));
        if (descriptor.InspectionsUserInputRead) items.Add(new("observation", "userInputRead"));
        if (descriptor.InspectionsAssistantOutputRead) items.Add(new("observation", "assistantOutputRead"));
        if (descriptor.InspectionsToolResultTransform) items.Add(new("observation", "toolResultTransform"));
        if (descriptor.InspectionsTurnStopSubagents) items.Add(new("observation", "turnStopSubagents"));
        if (descriptor.SettingsSchema is { } settingsSchema)
            items.Add(new("settingsSchema", "schema", Digest(CanonicalJson(settingsSchema.Source))));
        if (descriptor.ToolResultTransformFailurePolicy != "failOpen")
            items.Add(new("toolResultTransformFailurePolicy", descriptor.ToolResultTransformFailurePolicy));
        return items.OrderBy(item => item.Kind, StringComparer.Ordinal)
            .ThenBy(item => item.Name, StringComparer.Ordinal)
            .ThenBy(item => item.Value, StringComparer.Ordinal).ToArray();
    }

    internal static PluginDeclarationReviewItem[] DescribeGrants(PluginPermissionGrants permissions)
    {
        List<PluginDeclarationReviewItem> items = [];
        void Grant(string name, PluginPermissionGrant grant)
        {
            if (grant.AllowAll) items.Add(new("permission", name, "*"));
            foreach (var value in grant.Values)
                items.Add(new("permission", name, name is "import" or "net" ? SafeAddress(value) : value));
        }
        Grant("env", permissions.Env);
        Grant("ffi", permissions.Ffi);
        Grant("import", permissions.Import);
        Grant("net", permissions.Net);
        Grant("read", permissions.Read);
        Grant("run", permissions.Run);
        Grant("sys", permissions.Sys);
        Grant("write", permissions.Write);
        return items.ToArray();
    }

    private static string Digest(string value) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)));

    internal static PluginPermissionGrants RedactAddressGrants(PluginPermissionGrants grants) => grants with
    {
        Net = grants.Net with { Values = grants.Net.Values.Select(SafeAddress).ToArray() },
        Import = grants.Import with { Values = grants.Import.Values.Select(SafeAddress).ToArray() }
    };

    internal static PluginDeclarationReviewItem RedactReviewItem(PluginDeclarationReviewItem item) =>
        item.Value is { } value && IsAddressReviewItem(item.Kind, item.Name)
            ? item with { Value = SafeAddress(value) }
            : item;

    internal static bool IsAddressReviewItem(string? kind, string? name) =>
        kind == "entrypoint" ||
        (kind == "permission" && name is "net" or "import") ||
        kind is "permissions.net" or "permissions.net.deny" or "permissions.import" or "permissions.import.deny";

    internal static string SafeAddress(string value)
    {
        var delimiter = value.IndexOf("://", StringComparison.Ordinal);
        if (delimiter <= 0 || !Uri.CheckSchemeName(value[..delimiter])) return value;

        var address = value.AsSpan(delimiter + 3);
        if (!address.ContainsAny('@', '?', '#')) return value;
        if (Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Host.Length != 0)
            return uri.UserInfo.Length == 0 && uri.Query.Length == 0 && uri.Fragment.Length == 0
                ? value
                : uri.GetComponents(UriComponents.SchemeAndServer | UriComponents.Path, UriFormat.UriEscaped);

        // An invalid URL with an apparent userinfo section is still sensitive.
        var end = address.IndexOfAny('/', '?', '#');
        var authority = end < 0 ? address : address[..end];
        if (authority.Contains('@')) return $"sha256 {Digest(value)}";
        var suffix = value.IndexOfAny(['?', '#'], delimiter + 3);
        return suffix < 0 ? value : value[..suffix];
    }

    /// <summary>Computes the SHA-256 fingerprint (uppercase hex) of the descriptor's
    /// declaration surface.</summary>
    public static string Compute(PluginDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);

        void Add(string? value)
        {
            var bytes = Encoding.UTF8.GetBytes(value ?? string.Empty);
            Span<byte> length = stackalloc byte[sizeof(int)];
            BitConverter.TryWriteBytes(length, bytes.Length);
            hash.AppendData(length);
            hash.AppendData(bytes);
        }

        void AddList(string tag, IEnumerable<string> values)
        {
            Add(tag);
            foreach (var value in values.Order(StringComparer.Ordinal)) Add(value);

            Add(";");
        }

        void AddGrant(string kind, PluginPermissionGrant grant)
        {
            Add(kind);
            Add(grant.AllowAll ? "*" : string.Empty);
            AddList("v", grant.Values);
        }

        AddGrant("perm.env", descriptor.Permissions.Env);
        AddGrant("perm.net", descriptor.Permissions.Net);
        AddGrant("perm.read", descriptor.Permissions.Read);
        AddGrant("perm.write", descriptor.Permissions.Write);
        AddGrant("perm.run", descriptor.Permissions.Run);
        AddGrant("perm.ffi", descriptor.Permissions.Ffi);
        AddGrant("perm.sys", descriptor.Permissions.Sys);
        AddGrant("perm.import", descriptor.Permissions.Import);

        Add("workers");
        foreach (var worker in descriptor.Workers
                     .OrderBy(static worker => worker.ExportName, StringComparer.Ordinal)
                     .ThenBy(static worker => worker.EntryUrl, StringComparer.Ordinal))
        {
            Add(worker.ExportName);
            Add(worker.EntryUrl);
        }

        if (descriptor.ActorRequester is { } actorRequester)
        {
            Add("actorRequester");
            Add(actorRequester);
        }

        if (descriptor.CompatibilityFormat is { Length: > 0 } compatibilityFormat)
        {
            Add("compatibilityFormat");
            Add(compatibilityFormat);
        }

        if (descriptor.SsrFragments.Count > 0)
        {
            Add("ssrFragments");
            foreach (var fragment in descriptor.SsrFragments
                         .OrderBy(fragment => fragment.Name, StringComparer.Ordinal)
                         .ThenBy(fragment => fragment.EntryUrl, StringComparer.Ordinal))
            {
                Add(fragment.Name);
                Add(fragment.EntryUrl);
            }
        }

        if (descriptor.FrontendActors.Count > 0)
        {
            Add("frontendActors");
            foreach (var endpoint in descriptor.FrontendActors
                         .OrderBy(endpoint => endpoint.Name, StringComparer.Ordinal)
                         .ThenBy(endpoint => endpoint.Worker, StringComparer.Ordinal)
                         .ThenBy(endpoint => endpoint.Actor, StringComparer.Ordinal))
            {
                Add(endpoint.Name);
                Add(endpoint.Worker);
                Add(endpoint.Actor);
            }
        }

        if (descriptor.Components.Count > 0)
        {
            Add("components");
            foreach (var component in descriptor.Components
                         .OrderBy(component => component.Name, StringComparer.Ordinal)
                         .ThenBy(component => component.EntryUrl, StringComparer.Ordinal))
            {
                Add(component.Name);
                Add(component.EntryUrl);
                Add(component.SourceHash);
            }
        }

        Add(";");
        AddList("deps", descriptor.Dependencies);
        Add("isolation");
        Add(descriptor.Isolation);
        AddList("caps", descriptor.Capabilities);

        Add("extensions");
        foreach (var extension in descriptor.Extensions
                     .Select(static extension => (extension.Kind, Data: CanonicalJson(extension.Data)))
                     .OrderBy(static extension => extension.Kind, StringComparer.Ordinal)
                     .ThenBy(static extension => extension.Data, StringComparer.Ordinal))
        {
            Add(extension.Kind);
            Add(extension.Data);
        }

        Add(";");

        Add("data");
        foreach (var entry in descriptor.DataEntries
                     .OrderBy(static entry => entry.Name, StringComparer.Ordinal))
        {
            Add(entry.Name);
            Add(entry.Error is { } error ? $"error:{error}" : CanonicalJson(entry.Data));
        }

        Add(";");

        Add("mcp");
        foreach (var server in descriptor.McpServers
                     .OrderBy(static server => server.Id, StringComparer.Ordinal))
        {
            Add(server.Id);
            Add(server.GenerationKey);
        }

        Add(";");

        Add("triggers");
        foreach (var trigger in descriptor.Triggers
                     .OrderBy(static trigger => trigger.Name, StringComparer.Ordinal))
        {
            Add(trigger.Name);
            Add(trigger.Kind);
            Add(PluginTrigger.ActionName(trigger.Action));
            AddList("paths", trigger.WatchPaths);
            Add(trigger.Depth?.ToString(System.Globalization.CultureInfo.InvariantCulture));
            Add(trigger.CronExpression);
            Add(trigger.IntervalSeconds?.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }

        Add(";");
        Add(descriptor.InspectionsContentReadAll ? "inspections.contentReadAll" : string.Empty);
        foreach (var hook in descriptor.AgentHooks.OrderBy(item => item.ExportName, StringComparer.Ordinal)
                     .ThenBy(item => item.Point, StringComparer.Ordinal))
        {
            Add("inspections.agentHooks");
            Add(hook.ExportName);
            Add(hook.Point);
        }

        if (descriptor.InspectionsUserInputRead)
            Add("inspections.userInputRead");
        if (descriptor.InspectionsAssistantOutputRead)
            Add("inspections.assistantOutputRead");
        if (descriptor.InspectionsToolResultTransform)
            Add("inspections.toolResultTransform");
        if (descriptor.InspectionsTurnStopSubagents)
            Add("inspections.turnStopSubagents");
        if (descriptor.ToolResultTransformFailurePolicy != "failOpen")
        {
            Add("toolResultTransformFailurePolicy");
            Add(descriptor.ToolResultTransformFailurePolicy);
        }

        if (descriptor.SettingsSchema is { } settingsSchema)
        {
            Add("settingsSchema");
            Add(CanonicalJson(settingsSchema.Source));
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    /// <summary>Whether the descriptor declares nothing that needs approval: no workers,
    /// no SSR fragments, no data entries, no capabilities, no extensions, no MCP servers,
    /// no triggers, no permission grants, and no content observation (ADR 0037 decision 2
    /// — the first-boot plugins-root skeleton never blocks).</summary>
    public static bool IsApprovalExempt(PluginDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        return descriptor.CompatibilityFormat is null &&
               descriptor.Workers.Count == 0 &&
               descriptor.SsrFragments.Count == 0 &&
               descriptor.FrontendActors.Count == 0 &&
               descriptor.Components.Count == 0 &&
               descriptor.DataEntries.Count == 0 &&
               descriptor.Capabilities.Count == 0 &&
               descriptor.Extensions.Count == 0 &&
               descriptor.McpServers.Count == 0 &&
               descriptor.Triggers.Count == 0 &&
               descriptor.AgentHooks.Count == 0 && descriptor is { InspectionsContentReadAll: false, InspectionsUserInputRead: false, InspectionsAssistantOutputRead: false, InspectionsToolResultTransform: false, InspectionsTurnStopSubagents: false, ToolResultTransformFailurePolicy: "failOpen", SettingsSchema: null, ActorRequester: null } &&
               HasNoGrants(descriptor.Permissions);
    }

    private static bool HasNoGrants(PluginPermissionGrants permissions)
    {
        return IsEmpty(permissions.Env) && IsEmpty(permissions.Net) && IsEmpty(permissions.Read) &&
               IsEmpty(permissions.Write) && IsEmpty(permissions.Run) && IsEmpty(permissions.Ffi) &&
               IsEmpty(permissions.Sys) && IsEmpty(permissions.Import);

        static bool IsEmpty(PluginPermissionGrant grant)
        {
            return grant is { AllowAll: false, Values.Count: 0 };
        }
    }

    /// <summary>Canonical JSON text of one embedded manifest value: object members sorted
    /// Ordinal, arrays in order, primitives in their source form. Two documents that differ
    /// only in member order or whitespace canonicalize identically, so reformatting a
    /// manifest does not revoke its approval.</summary>
    private static string CanonicalJson(JsonElement? element)
    {
        if (element is not { } value) return string.Empty;
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            WriteCanonical(writer, value);
        }

        return Encoding.UTF8.GetString(stream.ToArray());
    }

    internal static void WriteCanonical(Utf8JsonWriter writer, JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var property in element.EnumerateObject()
                             .OrderBy(static property => property.Name, StringComparer.Ordinal))
                {
                    writer.WritePropertyName(property.Name);
                    WriteCanonical(writer, property.Value);
                }

                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in element.EnumerateArray()) WriteCanonical(writer, item);

                writer.WriteEndArray();
                break;
            case JsonValueKind.String:
                writer.WriteStringValue(element.GetString());
                break;
            case JsonValueKind.Number:
                // Canonicalize through an invariant round-trip so equal values written in
                // different spellings (1, 1.0, 1e2) hash identically.
                if (element.TryGetInt64(out var integer)) writer.WriteNumberValue(integer);
                else if (element.TryGetDouble(out var real)) writer.WriteNumberValue(real);
                else writer.WriteRawValue(element.GetRawText(), skipInputValidation: true);
                break;
            case JsonValueKind.True:
                writer.WriteBooleanValue(true);
                break;
            case JsonValueKind.False:
                writer.WriteBooleanValue(false);
                break;
            default:
                writer.WriteNullValue();
                break;
        }
    }
}
