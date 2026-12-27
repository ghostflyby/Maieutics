using System.Text.Json;
using Maieutics.Control;
using Maieutics.Mcp;
using Maieutics.Permissions;
using Maieutics.Plugins;
using Maieutics.Plugins.Contributions;

namespace Maieutics.Compatibility;

internal enum PluginManifestFormat
{
    Native,
    ClaudePlugin,
    DeclarativeAssets
}

/// <summary>Compiles foreign plugin packages and standalone Markdown asset directories
/// into ordinary <see cref="PluginDescriptor" /> records. The adapter never executes
/// plugin code and never grants approval exemptions.</summary>
internal static class CompatibilityPluginAdapters
{
    internal static bool TryLoad(
        string directory,
        VariableTable? variables,
        MaieuticsCompatibilityOptions options,
        bool allowStandalone,
        out PluginManifestFormat format,
        out PluginDescriptor? descriptor,
        out string error,
        string? identityHint = null)
    {
        descriptor = null;
        error = string.Empty;
        if (File.Exists(Path.Combine(directory, "maieutics.json")))
        {
            format = PluginManifestFormat.Native;
            if (!PluginManifest.TryLoad(directory, variables, out var native, out error)) return false;
            if (!string.IsNullOrWhiteSpace(identityHint))
            {
                var hinted = SanitizePluginId(identityHint, directory);
                if (!string.Equals(hinted, native.Id, StringComparison.Ordinal))
                    native = native with { Id = hinted };
            }

            descriptor = AugmentNativeDescriptor(native, directory, options);
            return true;
        }

        if (options.ExternalPluginAdapters &&
            File.Exists(Path.Combine(directory, ".claude-plugin", "plugin.json")))
        {
            format = PluginManifestFormat.ClaudePlugin;
            return TryLoadAdapted(
                directory, "claude-plugin", claudePlugin: true, variables, options, identityHint,
                out descriptor, out error);
        }

        if (options.ExternalPluginAdapters && allowStandalone && HasStandaloneAssets(directory))
        {
            format = PluginManifestFormat.DeclarativeAssets;
            return TryLoadAdapted(
                directory, "declarative-assets", claudePlugin: false, variables, options, identityHint,
                out descriptor, out error);
        }

        format = PluginManifestFormat.Native;
        error = $"No maieutics.json, .claude-plugin/plugin.json, or recognized standalone Markdown asset folders exist in '{directory}'.";
        return false;
    }

    private static PluginDescriptor AugmentNativeDescriptor(
        PluginDescriptor descriptor,
        string directory,
        MaieuticsCompatibilityOptions options)
    {
        if (!options.MarkdownAssets &&
            !Directory.Exists(Path.Combine(directory, "skills")) &&
            !Directory.Exists(Path.Combine(directory, ".claude", "skills")))
            return descriptor;
        var extensions = descriptor.Extensions.ToList();
        var diagnostics = descriptor.CompatibilityDiagnostics.ToList();
        if (options.MarkdownAssets)
        {
            var compilation = MarkdownAssetCompiler.Compile(
                directory,
                "native-markdown",
                "commands",
                "agents",
                [("rules", "*.md")]);
            extensions.AddRange(compilation.Extensions);
            diagnostics.AddRange(compilation.Diagnostics);
            descriptor = descriptor with { ExtensionDiagnostics = [.. descriptor.ExtensionDiagnostics, .. compilation.Diagnostics] };
        }

        var skillRoots = new List<string>();
        var hasDeclaredSkills = extensions.Any(static entry => entry.Kind == SkillsContributionKind.Instance.KindName);
        if (!hasDeclaredSkills)
        {
            if (Directory.Exists(Path.Combine(directory, "skills"))) skillRoots.Add("./skills");
            if (Directory.Exists(Path.Combine(directory, ".claude", "skills")))
                skillRoots.Add("./.claude/skills");
            if (skillRoots.Count > 0)
            {
                var skills = new CompatibilitySkillsRoots([.. skillRoots]);
                extensions.Add(new PluginExtensionEntry(
                    SkillsContributionKind.Instance.KindName,
                    CompatibilityJson.Serialize(skills, CompatibilityJsonContext.Default.CompatibilitySkillsRoots)));
                foreach (var root in skillRoots)
                    diagnostics.Add($"native-markdown: '{root.TrimStart('.', '/')}' -> Skills root '{root}'.");
            }
        }

        return descriptor with
        {
            Extensions = extensions,
            CompatibilityDiagnostics = diagnostics
        };
    }

    internal static bool HasStandaloneAssets(string directory) =>
        Directory.Exists(Path.Combine(directory, "commands")) ||
        Directory.Exists(Path.Combine(directory, "agents")) ||
        Directory.Exists(Path.Combine(directory, "skills")) ||
        File.Exists(Path.Combine(directory, ".mcp.json"));

    private static bool TryLoadAdapted(
        string directory,
        string format,
        bool claudePlugin,
        VariableTable? variables,
        MaieuticsCompatibilityOptions options,
        string? identityHint,
        out PluginDescriptor? descriptor,
        out string error)
    {
        descriptor = null;
        error = string.Empty;
        var diagnostics = new List<string>();
        var extensions = new List<PluginExtensionEntry>();
        var capabilities = new List<string>();
        var imports = new List<PluginImportEntry>();
        string? pluginName = null;
        string? description = null;
        var mcpServers = new List<McpServerDefinition>();
        string? mcpError = null;
        JsonElement? inlineMcpServers = null;

        if (claudePlugin)
        {
            var manifestPath = Path.Combine(directory, ".claude-plugin", "plugin.json");
            try
            {
                var info = new FileInfo(manifestPath);
                if (info.Length > 256 * 1024)
                {
                    error = "The Claude plugin manifest exceeds 256 KiB.";
                    return false;
                }

                using var document = JsonDocument.Parse(File.ReadAllText(manifestPath));
                if (document.RootElement.ValueKind != JsonValueKind.Object)
                {
                    error = "The Claude plugin manifest must be a JSON object.";
                    return false;
                }

                var root = document.RootElement;
                pluginName = ReadOptionalString(root, "name");
                description = ReadOptionalString(root, "description");
                if (root.TryGetProperty("mcpServers", out var inlineElement) &&
                    inlineElement.ValueKind == JsonValueKind.Object)
                    inlineMcpServers = inlineElement.Clone();
            }
            catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
            {
                error = $"Invalid .claude-plugin/plugin.json: {exception.Message}";
                return false;
            }
        }

        var id = !string.IsNullOrWhiteSpace(pluginName)
            ? SanitizePluginId(pluginName, directory)
            : SanitizePluginId(
                !string.IsNullOrWhiteSpace(identityHint)
                    ? identityHint
                    : Path.GetFileName(Path.TrimEndingDirectorySeparator(directory)),
                directory);
        if (PluginManifest.IsReservedPluginId(id))
        {
            error = "Adapted foreign plugins cannot use the reserved builtin:* plugin id namespace.";
            return false;
        }

        var name = string.IsNullOrWhiteSpace(pluginName)
            ? !string.IsNullOrWhiteSpace(identityHint) ? SanitizePluginId(identityHint, directory) : id
            : pluginName.Trim();
        if (!claudePlugin)
        {
            var denoJson = Path.Combine(directory, "deno.json");
            if (File.Exists(denoJson))
            {
                try
                {
                    var package = JsonSerializer.Deserialize(
                        File.ReadAllText(denoJson),
                        PluginManifestJsonContext.Default.PluginManifestFile);
                    imports.AddRange(PluginImportReader.Read(package?.Imports));
                }
                catch (JsonException)
                {
                }
            }
        }

        if (options.MarkdownAssets)
        {
            var compilation = MarkdownAssetCompiler.Compile(
                directory,
                format,
                "commands",
                "agents",
                [("rules", "*.md")]);
            extensions.AddRange(compilation.Extensions);
            diagnostics.AddRange(compilation.Diagnostics);
        }

        var skillRoots = new List<string>();
        if (Directory.Exists(Path.Combine(directory, "skills"))) skillRoots.Add("./skills");
        if (Directory.Exists(Path.Combine(directory, ".claude", "skills")))
            skillRoots.Add("./.claude/skills");
        if (skillRoots.Count > 0)
        {
            var skills = new CompatibilitySkillsRoots([.. skillRoots]);
            extensions.Add(new PluginExtensionEntry(
                SkillsContributionKind.Instance.KindName,
                CompatibilityJson.Serialize(skills, CompatibilityJsonContext.Default.CompatibilitySkillsRoots)));
            foreach (var root in skillRoots)
                diagnostics.Add($"{format}: '{root.TrimStart('.', '/')}' -> Skills root '{root}'.");
        }

        if (inlineMcpServers is { } inlineServers)
            ParseInlineMcpServers(
                directory, id, inlineServers, variables, diagnostics, format, ref mcpError, mcpServers);

        if (File.Exists(Path.Combine(directory, ".mcp.json")))
        {
            try
            {
                using var document = JsonDocument.Parse(
                    File.ReadAllText(Path.Combine(directory, ".mcp.json")));
                if (!TryInterpolateJson(document.RootElement, variables, out var expanded, out var expansionError))
                    throw new InvalidDataException(expansionError);
                mcpServers.AddRange(McpServerFile.ReadJson(
                    expanded,
                    directory,
                    $"plugin:{id}::"));
                diagnostics.Add($"{format}: '.mcp.json' -> {mcpServers.Count} MCP server(s).");
            }
            catch (Exception exception) when (exception is JsonException or InvalidOperationException or InvalidDataException or IOException)
            {
                mcpError = $"Invalid .mcp.json: {exception.Message}";
                diagnostics.Add($"{format}: '.mcp.json' rejected: {mcpError}");
            }
        }

        var hooks = new List<ExternalHookDeclaration>();
        var hooksRelative = Directory.Exists(Path.Combine(directory, "hooks"))
            ? "hooks/hooks.json"
            : "hooks.json";
        var hooksPath = Path.Combine(directory, hooksRelative.Replace('/', Path.DirectorySeparatorChar));
        if (File.Exists(hooksPath))
        {
            CompileHooks(
                directory,
                hooksPath,
                hooksRelative,
                format,
                diagnostic => diagnostics.Add(diagnostic),
                hooks,
                capabilities);
        }

        foreach (var hook in hooks)
        {
            var dto = new CompatibilityExternalHook(
                hook.Name, hook.Event, hook.Type, hook.Matcher, hook.Command, hook.Prompt, hook.TimeoutMs);
            extensions.Add(new PluginExtensionEntry(
                ExternalHookCommandContributionKind.Instance.KindName,
                CompatibilityJson.Serialize(dto, CompatibilityJsonContext.Default.CompatibilityExternalHook)));
        }

        if (hooks.Any(static hook => hook.Type == "prompt") &&
            !capabilities.Contains(ReplCapabilityName.ModelComplete, StringComparer.Ordinal))
        {
            capabilities.Add(ReplCapabilityName.ModelComplete);
        }

        var contentReadAll = hooks.Any(static hook =>
            hook.Event is "PreToolUse" or "PostToolUse");
        var userInputRead = hooks.Any(static hook => hook.Event is "UserPromptSubmit");
        var assistantOutputRead = hooks.Any(static hook => hook.Event == "Stop");

        descriptor = new PluginDescriptor(
            id,
            name,
            directory,
            [],
            WorkspaceCompatibilityAssets.EmptyPermissions,
            Isolation: null,
            Dependencies: [],
            Imports: imports,
            Capabilities: capabilities,
            Extensions: extensions,
            DataEntries: [],
            McpServers: mcpServers,
            Triggers: [],
            ExtensionDiagnostics: diagnostics,
            InspectionsContentReadAll: contentReadAll,
            McpServersError: mcpError)
        {
            CompatibilityFormat = format,
            CompatibilityDiagnostics = diagnostics,
            InspectionsUserInputRead = userInputRead && !contentReadAll,
            InspectionsAssistantOutputRead = assistantOutputRead && !contentReadAll
        };
        if (description is not null) _ = description;
        return true;
    }

    private static void ParseInlineMcpServers(
        string directory,
        string pluginId,
        JsonElement inlineServers,
        VariableTable? variables,
        List<string> diagnostics,
        string format,
        ref string? mcpError,
        List<McpServerDefinition> mcpServers)
    {
        try
        {
            if (!TryInterpolateJson(inlineServers, variables, out var expanded, out var expansionError))
                throw new InvalidDataException(expansionError);
            using var stream = new MemoryStream();
            using (var writer = new Utf8JsonWriter(stream))
            {
                writer.WriteStartObject();
                writer.WritePropertyName("mcpServers");
                expanded.WriteTo(writer);
                writer.WriteEndObject();
            }

            using var wrapper = JsonDocument.Parse(stream.ToArray());
            var servers = McpServerFile.ReadJson(
                wrapper.RootElement.Clone(),
                directory,
                $"plugin:{pluginId}::");
            mcpServers.AddRange(servers);
            diagnostics.Add($"{format}: plugin.json mcpServers -> {servers.Count} MCP server(s).");
        }
        catch (Exception exception) when (exception is JsonException or InvalidOperationException or InvalidDataException)
        {
            mcpError = $"Invalid mcpServers in plugin.json: {exception.Message}";
            diagnostics.Add($"{format}: plugin.json mcpServers rejected: {mcpError}");
        }
    }

    private static bool TryInterpolateJson(
        JsonElement element,
        VariableTable? variables,
        out JsonElement result,
        out string error)
    {
        result = default;
        error = string.Empty;
        try
        {
            using var stream = new MemoryStream();
            using (var writer = new Utf8JsonWriter(stream))
                WriteInterpolated(writer, element, variables);
            using var document = JsonDocument.Parse(stream.ToArray());
            result = document.RootElement.Clone();
            return true;
        }
        catch (Exception exception) when (exception is JsonException or PermissionException)
        {
            error = exception.Message;
            return false;
        }
    }

    private static void WriteInterpolated(Utf8JsonWriter writer, JsonElement element, VariableTable? variables)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.Object:
                writer.WriteStartObject();
                foreach (var property in element.EnumerateObject())
                {
                    writer.WritePropertyName(property.Name);
                    WriteInterpolated(writer, property.Value, variables);
                }

                writer.WriteEndObject();
                break;
            case JsonValueKind.Array:
                writer.WriteStartArray();
                foreach (var item in element.EnumerateArray())
                    WriteInterpolated(writer, item, variables);
                writer.WriteEndArray();
                break;
            case JsonValueKind.String:
                var value = element.GetString() ?? string.Empty;
                writer.WriteStringValue(variables is null ? value : variables.Expand(value));
                break;
            default:
                element.WriteTo(writer);
                break;
        }
    }

    internal static void CompileHooks(
        string directory,
        string hooksPath,
        string hooksRelative,
        string format,
        Action<string> diagnostic,
        List<ExternalHookDeclaration> hooks,
        List<string> capabilities)
    {
        try
        {
            var info = new FileInfo(hooksPath);
            if (info.Length > 256 * 1024)
            {
                diagnostic($"{format}: '{hooksRelative}' exceeds 256 KiB and was skipped.");
                return;
            }

            using var document = JsonDocument.Parse(File.ReadAllText(hooksPath));
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                diagnostic($"{format}: '{hooksRelative}' must be a JSON object and was skipped.");
                return;
            }

            var eventMap = document.RootElement.TryGetProperty("hooks", out var nested)
                ? nested
                : document.RootElement;
            if (eventMap.ValueKind != JsonValueKind.Object)
            {
                diagnostic($"{format}: '{hooksRelative}' hooks must be an object and were skipped.");
                return;
            }

            var groupIndex = 0;
            foreach (var eventProperty in eventMap.EnumerateObject())
            {
                var hookEvent = eventProperty.Name;
                if (!ExternalHookCommandContributionKind.IsSupportedEvent(hookEvent))
                {
                    diagnostic(
                        $"{format}: '{hooksRelative}' event '{hookEvent}' is not mapped by Maieutics and was skipped.");
                    continue;
                }

                if (eventProperty.Value.ValueKind != JsonValueKind.Array)
                {
                    diagnostic($"{format}: '{hooksRelative}' event '{hookEvent}' must be an array and was skipped.");
                    continue;
                }

                foreach (var groupElement in eventProperty.Value.EnumerateArray())
                {
                    CompatibilityHookMatcherGroup? group;
                    try
                    {
                        group = groupElement.Deserialize(
                            CompatibilityJsonContext.Default.CompatibilityHookMatcherGroup);
                    }
                    catch (JsonException)
                    {
                        diagnostic($"{format}: '{hooksRelative}' {hookEvent} matcher group is malformed and was skipped.");
                        groupIndex++;
                        continue;
                    }

                    if (group is null || group.Hooks is not { Length: > 0 } groupHandlers)
                    {
                        groupIndex++;
                        continue;
                    }

                    var matcher = string.IsNullOrWhiteSpace(group.Matcher) ? null : group.Matcher.Trim();
                    if (matcher is not null)
                    {
                        var matcherDiagnostics = new List<string>();
                        if (!ToolAliasCatalog.TryCompileMatcher(
                                matcher,
                                $"hook matcher for {hookEvent}",
                                matcherDiagnostics,
                                out _))
                        {
                            foreach (var item in matcherDiagnostics) diagnostic($"{format}: '{hooksRelative}' {item}");
                            groupIndex++;
                            continue;
                        }
                    }

                    var handlerIndex = 0;
                    foreach (var handler in groupHandlers)
                    {
                        if (hooks.Count >= ExternalHookCommandContributionKind.MaximumHooks)
                        {
                            diagnostic(
                                $"{format}: '{hooksRelative}' declares more than {ExternalHookCommandContributionKind.MaximumHooks} hooks; the excess was skipped.");
                            return;
                        }

                        var type = string.IsNullOrWhiteSpace(handler.Type)
                            ? handler.Command is not null ? "command" : handler.Prompt is not null ? "prompt" : null
                            : handler.Type.Trim().ToLowerInvariant();
                        if (type is not ("command" or "prompt"))
                        {
                            diagnostic(
                                $"{format}: '{hooksRelative}' {hookEvent} hook type '{handler.Type ?? "(missing)"}' is unsupported and was skipped.");
                            handlerIndex++;
                            continue;
                        }

                        var timeoutMs = hookEvent == "Stop" ? 10_000 : 5_000;
                        if (handler.Timeout is { } seconds && seconds > 0)
                            timeoutMs = Math.Clamp(seconds * 1000, 1, 60_000);

                        var hookName = $"{hookEvent}:{groupIndex}:{handlerIndex}";
                        if (type == "command")
                        {
                            if (string.IsNullOrWhiteSpace(handler.Command) ||
                                handler.Command.Length > ExternalHookCommandContributionKind.MaximumCommandCharacters ||
                                handler.Command.Contains('\0'))
                            {
                                diagnostic(
                                    $"{format}: '{hooksRelative}' {hookEvent} command hook is missing a valid command and was skipped.");
                                handlerIndex++;
                                continue;
                            }

                            hooks.Add(new ExternalHookDeclaration(
                                hookName,
                                hookEvent,
                                "command",
                                matcher,
                                handler.Command,
                                null,
                                timeoutMs));
                        }
                        else
                        {
                            if (string.IsNullOrWhiteSpace(handler.Prompt) ||
                                handler.Prompt.Length > ExternalHookCommandContributionKind.MaximumPromptCharacters ||
                                handler.Prompt.Contains('\0'))
                            {
                                diagnostic(
                                    $"{format}: '{hooksRelative}' {hookEvent} prompt hook is missing a valid prompt and was skipped.");
                                handlerIndex++;
                                continue;
                            }

                            hooks.Add(new ExternalHookDeclaration(
                                hookName,
                                hookEvent,
                                "prompt",
                                matcher,
                                null,
                                handler.Prompt,
                                timeoutMs));
                            if (!capabilities.Contains(ReplCapabilityName.ModelComplete, StringComparer.Ordinal))
                                capabilities.Add(ReplCapabilityName.ModelComplete);
                        }

                        handlerIndex++;
                    }

                    groupIndex++;
                }
            }

            if (hooks.Count > 0)
                diagnostic($"{format}: '{hooksRelative}' -> {hooks.Count} ExternalHookCommand declaration(s).");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        {
            diagnostic($"{format}: '{hooksRelative}' could not be compiled: {exception.Message}");
        }
    }

    private static string? ReadOptionalString(JsonElement root, string name) =>
        root.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()?.Trim()
            : null;

    private static string SanitizePluginId(string raw, string directory)
    {
        var source = string.IsNullOrWhiteSpace(raw)
            ? Path.GetFileName(Path.TrimEndingDirectorySeparator(directory))
            : raw.Trim();
        var builder = new System.Text.StringBuilder(source.Length);
        foreach (var character in source)
        {
            if (char.IsAsciiLetterOrDigit(character) || character is '-' or '_' or '.')
                builder.Append(character);
            else if (builder.Length > 0 && builder[^1] != '-')
                builder.Append('-');
        }

        var result = builder.ToString().Trim('-', '.');
        if (result.Length == 0) result = "foreign-plugin";
        if (result.Length > 64) result = result[..64].TrimEnd('-', '.');
        return result;
    }
}
