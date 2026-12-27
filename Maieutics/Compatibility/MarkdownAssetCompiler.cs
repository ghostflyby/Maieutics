using System.Text;
using System.Text.RegularExpressions;
using Maieutics.Plugins;
using Maieutics.Plugins.Contributions;

namespace Maieutics.Compatibility;

internal sealed record CompatibilityMarkdownCompilation(
    IReadOnlyList<PluginExtensionEntry> Extensions,
    IReadOnlyList<string> Diagnostics)
{
    internal static CompatibilityMarkdownCompilation Empty { get; } = new([], []);
}

/// <summary>Compiles foreign declarative Markdown assets (commands, subagent roles, and
/// workspace rules) into native Maieutics extension entries with deterministic provenance
/// diagnostics and fail-closed handling of unsupported fields.</summary>
internal static class MarkdownAssetCompiler
{
    private const int MaximumFilesPerDirectory = 128;
    private const int MaximumFileBytes = 256 * 1024;
    private static readonly Regex PlaceholderPattern = new(
        @"(?<!\\)\$(ARGUMENTS|[1-9])", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    internal static CompatibilityMarkdownCompilation Compile(
        string rootDirectory,
        string originFormat,
        string? commandsRelative,
        string? agentsRelative,
        IReadOnlyList<(string Relative, string Extension)>? rulesDirectories = null,
        string? rootRuleFile = null)
    {
        var extensions = new List<PluginExtensionEntry>();
        var diagnostics = new List<string>();
        var usedTemplates = new HashSet<string>(StringComparer.Ordinal);
        var usedProfiles = new HashSet<string>(StringComparer.Ordinal);
        var usedRules = new HashSet<string>(StringComparer.Ordinal);

        if (!string.IsNullOrWhiteSpace(commandsRelative))
            CompileCommands(
                rootDirectory,
                commandsRelative,
                originFormat,
                extensions,
                diagnostics,
                usedTemplates);

        if (!string.IsNullOrWhiteSpace(agentsRelative))
            CompileAgents(
                rootDirectory,
                agentsRelative,
                originFormat,
                extensions,
                diagnostics,
                usedProfiles);

        foreach (var (relative, extension) in rulesDirectories ?? [])
        {
            if (string.IsNullOrWhiteSpace(relative)) continue;
            CompileRules(
                rootDirectory,
                relative,
                extension,
                originFormat,
                extensions,
                diagnostics,
                usedRules);
        }

        if (!string.IsNullOrWhiteSpace(rootRuleFile) &&
            ResolveInside(rootDirectory, rootRuleFile) is { } rulePath &&
            File.Exists(rulePath))
        {
            if (ReadBounded(rulePath, out var text, out var readError))
            {
                var fileName = Path.GetFileName(rootRuleFile);
                var name = EnsureUnique(
                    NormalizeName(Path.GetFileNameWithoutExtension(fileName), true, 64) ?? "claude",
                    usedRules);
                if (text.Trim().Length == 0)
                {
                    diagnostics.Add($"{originFormat}: '{rootRuleFile}' is empty and was skipped.");
                }
                else if (text.Length <= SystemPromptContributionKind.MaximumEntryCharacters)
                {
                    var entry = new CompatibilitySystemPrompt(name, text.Trim());
                    extensions.Add(new PluginExtensionEntry(
                        SystemPromptContributionKind.Instance.KindName,
                        CompatibilityJson.Serialize(entry, CompatibilityJsonContext.Default.CompatibilitySystemPrompt)));
                    diagnostics.Add($"{originFormat}: '{rootRuleFile}' -> SystemPrompt '{name}'.");
                }
                else
                {
                    diagnostics.Add(
                        $"{originFormat}: '{rootRuleFile}' exceeds {SystemPromptContributionKind.MaximumEntryCharacters} characters and was skipped.");
                }
            }
            else
            {
                diagnostics.Add($"{originFormat}: '{rootRuleFile}' cannot be compiled: {readError}");
            }
        }

        return new CompatibilityMarkdownCompilation(extensions, diagnostics);
    }

    private static void CompileCommands(
        string rootDirectory,
        string relativeDirectory,
        string originFormat,
        List<PluginExtensionEntry> extensions,
        List<string> diagnostics,
        HashSet<string> usedNames)
    {
        var directory = ResolveInside(rootDirectory, relativeDirectory);
        if (directory is null || !Directory.Exists(directory)) return;
        foreach (var file in EnumerateFiles(directory, "*.md", diagnostics, originFormat))
        {
            var relativeFile = RelativeDisplay(rootDirectory, file);
            if (!ReadBounded(file, out var text, out var readError))
            {
                diagnostics.Add($"{originFormat}: '{relativeFile}' cannot be read: {readError}");
                continue;
            }

            if (!MarkdownFrontmatter.TryParse(text, out var document, out var error) || document is null)
            {
                diagnostics.Add($"{originFormat}: '{relativeFile}' was rejected: {error}");
                continue;
            }

            var unsupported = FirstUnsupported(
                document.Fields,
                ["description", "arguments", "name", "argument-hint"]);
            if (unsupported is not null)
            {
                diagnostics.Add(
                    $"{originFormat}: '{relativeFile}' declares unsupported field '{unsupported}' and was skipped.");
                continue;
            }

            var declaredName = Scalar(document, "name") ?? Path.GetFileNameWithoutExtension(file);
            var name = NormalizeName(declaredName, true, 64);
            if (name is null || !PromptTemplateContributionKind.IsValidName(name))
            {
                diagnostics.Add(
                    $"{originFormat}: '{relativeFile}' command name '{declaredName}' is not a valid prompt-template name and was skipped.");
                continue;
            }

            if (!usedNames.Add(name))
            {
                diagnostics.Add(
                    $"{originFormat}: '{relativeFile}' duplicates prompt template '{name}' and was skipped.");
                continue;
            }

            var description = Scalar(document, "description") ?? string.Empty;
            if (description.Length > PromptTemplateContributionKind.MaximumDescriptionCharacters)
            {
                diagnostics.Add(
                    $"{originFormat}: '{relativeFile}' description exceeds {PromptTemplateContributionKind.MaximumDescriptionCharacters} characters and was skipped.");
                continue;
            }

            var body = document.Body.Trim();
            if (body.Length == 0 || body.Length > PromptTemplateContributionKind.MaximumTemplateCharacters)
            {
                diagnostics.Add(
                    $"{originFormat}: '{relativeFile}' body must be non-blank and at most {PromptTemplateContributionKind.MaximumTemplateCharacters} characters; it was skipped.");
                continue;
            }

            var declaredArguments = ReadList(document, "arguments");
            if (!TryCompileTemplate(body, declaredArguments, relativeFile, originFormat, diagnostics, out var template, out var arguments))
                continue;

            var entry = new CompatibilityPromptTemplate(name, description, arguments, template);
            extensions.Add(new PluginExtensionEntry(
                PromptTemplateContributionKind.Instance.KindName,
                CompatibilityJson.Serialize(entry, CompatibilityJsonContext.Default.CompatibilityPromptTemplate)));
            diagnostics.Add($"{originFormat}: '{relativeFile}' -> PromptTemplate '{name}'.");
        }
    }

    private static bool TryCompileTemplate(
        string body,
        IReadOnlyList<string>? declaredArguments,
        string relativeFile,
        string originFormat,
        List<string> diagnostics,
        out string template,
        out CompatibilityPromptArgument[] arguments)
    {
        template = string.Empty;
        arguments = [];
        var argumentNames = new List<string>();
        var declaredPositional = declaredArguments ?? [];
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var matches = PlaceholderPattern.Matches(body);
        var hasArgumentsPlaceholder = false;
        var maximumPositional = 0;
        foreach (Match match in matches)
        {
            var token = match.Groups[1].Value;
            if (token == "ARGUMENTS") hasArgumentsPlaceholder = true;
            else if (int.TryParse(token, out var position)) maximumPositional = Math.Max(maximumPositional, position);
        }

        for (var position = 0; position < maximumPositional; position++)
        {
            var name = position < declaredPositional.Count
                ? NormalizeArgumentName(declaredPositional[position])
                : $"arg{position + 1}";
            if (name is null || !seen.Add(name))
            {
                diagnostics.Add(
                    $"{originFormat}: '{relativeFile}' declares an invalid or duplicate argument name and was skipped.");
                return false;
            }

            argumentNames.Add(name);
        }

        string? argumentsName = null;
        if (hasArgumentsPlaceholder)
        {
            var candidate = "arguments";
            var suffix = 2;
            while (!seen.Add(candidate))
                candidate = "arguments-" + (suffix++).ToString(System.Globalization.CultureInfo.InvariantCulture);
            argumentsName = candidate;
            argumentNames.Add(candidate);
        }

        if (argumentNames.Count > PromptTemplateContributionKind.MaximumArguments)
        {
            diagnostics.Add(
                $"{originFormat}: '{relativeFile}' declares more than {PromptTemplateContributionKind.MaximumArguments} arguments and was skipped.");
            return false;
        }

        template = PlaceholderPattern.Replace(body, match =>
        {
            var token = match.Groups[1].Value;
            string name;
            if (token == "ARGUMENTS")
            {
                name = argumentsName ?? argumentNames[^1];
            }
            else
            {
                var position = int.Parse(token, System.Globalization.CultureInfo.InvariantCulture);
                name = argumentNames[position - 1];
            }

            return "{{" + name + "}}";
        }).Replace("\\$", "$", StringComparison.Ordinal);

        if (template.Contains("{{", StringComparison.Ordinal) || template.Contains("}}", StringComparison.Ordinal))
        {
            var stripped = Regex.Replace(template, @"\{\{[A-Za-z0-9_-]+\}\}", string.Empty);
            if (stripped.Contains("{{", StringComparison.Ordinal) || stripped.Contains("}}", StringComparison.Ordinal))
            {
                diagnostics.Add(
                    $"{originFormat}: '{relativeFile}' contains malformed template placeholders and was skipped.");
                return false;
            }
        }

        arguments =
        [
            .. argumentNames.Select(static name =>
                new CompatibilityPromptArgument(name, Required: false, Default: string.Empty))
        ];
        return true;
    }

    private static void CompileAgents(
        string rootDirectory,
        string relativeDirectory,
        string originFormat,
        List<PluginExtensionEntry> extensions,
        List<string> diagnostics,
        HashSet<string> usedNames)
    {
        var directory = ResolveInside(rootDirectory, relativeDirectory);
        if (directory is null || !Directory.Exists(directory)) return;
        foreach (var file in EnumerateFiles(directory, "*.md", diagnostics, originFormat))
        {
            var relativeFile = RelativeDisplay(rootDirectory, file);
            if (!ReadBounded(file, out var text, out var readError))
            {
                diagnostics.Add($"{originFormat}: '{relativeFile}' cannot be read: {readError}");
                continue;
            }

            if (!MarkdownFrontmatter.TryParse(text, out var document, out var error) || document is null)
            {
                diagnostics.Add($"{originFormat}: '{relativeFile}' was rejected: {error}");
                continue;
            }

            var unsupported = FirstUnsupported(
                document.Fields,
                ["name", "description", "tools", "excludeTools", "disallowedTools", "maxDepth",
                    "maxTurnDurationSeconds"]);
            if (unsupported is not null)
            {
                diagnostics.Add(
                    $"{originFormat}: '{relativeFile}' declares unsupported field '{unsupported}' and was skipped.");
                continue;
            }

            var rawName = Scalar(document, "name") ?? Path.GetFileNameWithoutExtension(file);
            var name = NormalizeName(rawName, false, 64);
            if (name is null)
            {
                diagnostics.Add(
                    $"{originFormat}: '{relativeFile}' profile name '{rawName}' is invalid and was skipped.");
                continue;
            }

            if (!usedNames.Add(name))
            {
                diagnostics.Add(
                    $"{originFormat}: '{relativeFile}' duplicates subagent profile '{name}' and was skipped.");
                continue;
            }

            var description = Scalar(document, "description")?.Trim() ?? string.Empty;
            var instructions = document.Body.Trim();
            if (description.Length is 0 or > SubagentProfileContributionKind.MaximumDescriptionCharacters ||
                instructions.Length is 0 ||
                instructions.Length > SubagentProfileContributionKind.MaximumInstructionCharacters)
            {
                diagnostics.Add(
                    $"{originFormat}: '{relativeFile}' requires a description and instructions within bounds; it was skipped.");
                continue;
            }

            string[]? tools = null;
            if (document.Fields.ContainsKey("tools"))
            {
                var rawTools = ReadList(document, "tools") ?? [];
                ValidateToolNameBounds(rawTools, relativeFile, originFormat, diagnostics, out var validNames);
                if (validNames is null) continue;
                tools = [.. ToolAliasCatalog.NarrowAllowList(validNames, $"subagent profile '{name}'", diagnostics)];
                if (tools.Length > SubagentProfileContributionKind.MaximumToolNames)
                {
                    diagnostics.Add(
                        $"{originFormat}: '{relativeFile}' maps to more than {SubagentProfileContributionKind.MaximumToolNames} tools and was skipped.");
                    continue;
                }
            }

            string[]? excludeTools = null;
            if (document.Fields.ContainsKey("excludeTools") || document.Fields.ContainsKey("disallowedTools"))
            {
                var rawDenied = new List<string>();
                foreach (var key in new[] { "excludeTools", "disallowedTools" })
                    if (document.Fields.ContainsKey(key))
                        rawDenied.AddRange(ReadList(document, key) ?? []);
                ValidateToolNameBounds(rawDenied, relativeFile, originFormat, diagnostics, out var validDenied);
                if (validDenied is null) continue;
                if (!ToolAliasCatalog.TryNarrowDenyList(
                        validDenied,
                        $"subagent profile '{name}'",
                        diagnostics,
                        out var denied))
                {
                    diagnostics.Add($"{originFormat}: '{relativeFile}' was rejected because its denylist cannot be mapped.");
                    continue;
                }

                excludeTools = [.. denied];
                if (excludeTools.Length > SubagentProfileContributionKind.MaximumToolNames)
                {
                    diagnostics.Add(
                        $"{originFormat}: '{relativeFile}' maps to more than {SubagentProfileContributionKind.MaximumToolNames} denied tools and was skipped.");
                    continue;
                }
            }

            int? maxDepth = null;
            if (document.Fields.ContainsKey("maxDepth") &&
                !TryReadInteger(document, "maxDepth", 0, 8, out maxDepth))
            {
                diagnostics.Add($"{originFormat}: '{relativeFile}' maxDepth must be an integer between 0 and 8; it was skipped.");
                continue;
            }

            int? maxTurn = null;
            if (document.Fields.ContainsKey("maxTurnDurationSeconds") &&
                !TryReadInteger(document, "maxTurnDurationSeconds", 1, 3_600, out maxTurn))
            {
                diagnostics.Add(
                    $"{originFormat}: '{relativeFile}' maxTurnDurationSeconds must be an integer between 1 and 3600; it was skipped.");
                continue;
            }

            var entry = new CompatibilitySubagentProfile(
                name, description, instructions, tools, excludeTools, maxTurn, maxDepth);
            extensions.Add(new PluginExtensionEntry(
                SubagentProfileContributionKind.Instance.KindName,
                CompatibilityJson.Serialize(entry, CompatibilityJsonContext.Default.CompatibilitySubagentProfile)));
            diagnostics.Add($"{originFormat}: '{relativeFile}' -> SubagentProfile '{name}'.");
        }
    }

    private static void ValidateToolNameBounds(
        IReadOnlyList<string> values,
        string relativeFile,
        string originFormat,
        List<string> diagnostics,
        out IReadOnlyList<string>? valid)
    {
        valid = null;
        if (values.Count > SubagentProfileContributionKind.MaximumToolNames)
        {
            diagnostics.Add(
                $"{originFormat}: '{relativeFile}' declares more than {SubagentProfileContributionKind.MaximumToolNames} tool names and was skipped.");
            return;
        }

        foreach (var value in values)
        {
            if (value.Length is 0 or > 64 ||
                value.Any(static character => !char.IsAsciiLetterOrDigit(character) && character is not ('_' or '-')))
            {
                diagnostics.Add(
                    $"{originFormat}: '{relativeFile}' contains invalid tool name '{value}' and was skipped.");
                return;
            }
        }

        valid = values;
    }

    private static void CompileRules(
        string rootDirectory,
        string relativeDirectory,
        string extension,
        string originFormat,
        List<PluginExtensionEntry> extensions,
        List<string> diagnostics,
        HashSet<string> usedNames)
    {
        var directory = ResolveInside(rootDirectory, relativeDirectory);
        if (directory is null || !Directory.Exists(directory)) return;
        foreach (var file in EnumerateFiles(directory, extension, diagnostics, originFormat))
        {
            var relativeFile = RelativeDisplay(rootDirectory, file);
            if (!ReadBounded(file, out var text, out var readError))
            {
                diagnostics.Add($"{originFormat}: '{relativeFile}' cannot be read: {readError}");
                continue;
            }

            if (!MarkdownFrontmatter.TryParse(text, out var document, out var error) || document is null)
            {
                diagnostics.Add($"{originFormat}: '{relativeFile}' was rejected: {error}");
                continue;
            }

            var unsupported = FirstUnsupported(document.Fields, ["description", "globs", "alwaysApply"]);
            if (unsupported is not null)
            {
                diagnostics.Add(
                    $"{originFormat}: '{relativeFile}' declares unsupported field '{unsupported}' and was skipped.");
                continue;
            }

            var content = document.Body.Trim();
            if (content.Length == 0 || content.Length > SystemPromptContributionKind.MaximumEntryCharacters)
            {
                diagnostics.Add(
                    $"{originFormat}: '{relativeFile}' rule body must be non-blank and at most {SystemPromptContributionKind.MaximumEntryCharacters} characters; it was skipped.");
                continue;
            }

            var rawName = Scalar(document, "name") ?? Path.GetFileNameWithoutExtension(file);
            var baseName = NormalizeName(rawName, true, 60) ?? "rule";
            var name = EnsureUnique(baseName, usedNames);
            string[]? globs = null;
            if (document.Fields.ContainsKey("globs"))
            {
                var values = ReadList(document, "globs") ?? [];
                if (values.Count > 32 || values.Any(static value =>
                        string.IsNullOrWhiteSpace(value) || value.Length > 256 || value.Contains('\0')))
                {
                    diagnostics.Add($"{originFormat}: '{relativeFile}' globs must contain 1-32 non-blank patterns; it was skipped.");
                    continue;
                }

                globs = [.. values];
            }

            if (document.Fields.ContainsKey("alwaysApply") &&
                !document.Fields["alwaysApply"].TryGetBoolean(out _))
            {
                diagnostics.Add($"{originFormat}: '{relativeFile}' alwaysApply must be a boolean; it was skipped.");
                continue;
            }
            else if (document.Fields.TryGetValue("alwaysApply", out var alwaysValue) &&
                     alwaysValue.TryGetBoolean(out var parsedAlways) && parsedAlways)
            {
                globs = null;
            }

            var entry = new CompatibilitySystemPrompt(name, content, globs);
            extensions.Add(new PluginExtensionEntry(
                SystemPromptContributionKind.Instance.KindName,
                CompatibilityJson.Serialize(entry, CompatibilityJsonContext.Default.CompatibilitySystemPrompt)));
            diagnostics.Add($"{originFormat}: '{relativeFile}' -> SystemPrompt '{name}'.");
        }
    }

    private static IEnumerable<string> EnumerateFiles(
        string directory,
        string pattern,
        List<string> diagnostics,
        string originFormat)
    {
        string[] files;
        try
        {
            files = Directory.EnumerateFiles(directory, pattern, SearchOption.TopDirectoryOnly)
                .OrderBy(static path => path, StringComparer.Ordinal).ToArray();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            diagnostics.Add($"{originFormat}: directory '{directory}' cannot be enumerated: {exception.Message}");
            yield break;
        }

        if (files.Length > MaximumFilesPerDirectory)
        {
            diagnostics.Add(
                $"{originFormat}: directory '{directory}' contains more than {MaximumFilesPerDirectory} assets; the excess was ignored.");
        }

        var count = 0;
        foreach (var file in files)
        {
            if (++count > MaximumFilesPerDirectory) yield break;
            if (!string.Equals(Path.GetExtension(file), pattern[1..], StringComparison.Ordinal)) continue;
            yield return file;
        }
    }

    private static bool ReadBounded(string path, out string text, out string error)
    {
        text = string.Empty;
        error = string.Empty;
        try
        {
            var info = new FileInfo(path);
            if (info.Length > MaximumFileBytes)
            {
                error = $"it exceeds {MaximumFileBytes} bytes";
                return false;
            }

            text = File.ReadAllText(path);
            return true;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            error = exception.Message;
            return false;
        }
    }

    private static string? ResolveInside(string root, string relative)
    {
        try
        {
            var rootFull = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
            var full = Path.GetFullPath(Path.Combine(rootFull, relative));
            if (!string.Equals(full, rootFull, StringComparison.Ordinal) &&
                !full.StartsWith(rootFull + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                return null;
            return full;
        }
        catch (Exception exception) when (exception is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }
    }

    private static string RelativeDisplay(string root, string path) =>
        Path.GetRelativePath(root, path).Replace('\\', '/');

    private static string? FirstUnsupported(
        IReadOnlyDictionary<string, FrontmatterValue> fields,
        IReadOnlyList<string> allowed)
    {
        foreach (var key in fields.Keys.OrderBy(static key => key, StringComparer.Ordinal))
            if (!allowed.Contains(key, StringComparer.Ordinal))
                return key;
        return null;
    }

    private static string? Scalar(FrontmatterDocument document, string key) =>
        document.Fields.TryGetValue(key, out var value) && !value.IsList
            ? value.Scalar
            : null;

    private static IReadOnlyList<string>? ReadList(FrontmatterDocument document, string key)
    {
        if (!document.Fields.TryGetValue(key, out var value)) return null;
        if (value.Items is not null) return value.Items;
        if (string.IsNullOrWhiteSpace(value.Scalar)) return [];
        return value.Scalar.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);
    }

    private static bool TryReadInteger(
        FrontmatterDocument document,
        string key,
        int minimum,
        int maximum,
        out int? result)
    {
        result = null;
        if (!document.Fields.TryGetValue(key, out var value) || value.IsList || value.Scalar is not { } scalar)
            return false;
        if (!int.TryParse(scalar, System.Globalization.CultureInfo.InvariantCulture, out var parsed) ||
            parsed < minimum || parsed > maximum)
            return false;
        result = parsed;
        return true;
    }

    private static string? NormalizeName(string? raw, bool allowColon, int maximum)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var builder = new StringBuilder(raw.Length);
        foreach (var character in raw.Trim())
        {
            if (char.IsAsciiLetterLower(character) || char.IsAsciiDigit(character) || character is '-' or '_' ||
                (allowColon && character == ':') || (!allowColon && char.IsAsciiLetterUpper(character)))
            {
                builder.Append(character);
            }
            else if (char.IsAsciiLetterUpper(character))
            {
                builder.Append(char.ToLowerInvariant(character));
            }
            else if (builder.Length > 0 && builder[^1] != '-')
            {
                builder.Append('-');
            }

            if (builder.Length >= maximum) break;
        }

        var result = builder.ToString().Trim('-');
        return result.Length == 0 ? null : result;
    }

    private static string? NormalizeArgumentName(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var builder = new StringBuilder();
        foreach (var character in raw.Trim())
        {
            if (char.IsAsciiLetterOrDigit(character) || character is '_' or '-')
                builder.Append(character);
            else
                return null;
        }

        var result = builder.ToString();
        return result.Length is >= 1 and <= 32 ? result : null;
    }

    private static string EnsureUnique(string name, HashSet<string> used)
    {
        if (used.Add(name)) return name;
        for (var index = 2; index < 1_000; index++)
        {
            var suffix = "-" + index.ToString(System.Globalization.CultureInfo.InvariantCulture);
            var limit = Math.Max(1, 64 - suffix.Length);
            var baseName = name.Length > limit ? name[..limit] : name;
            var candidate = baseName + suffix;
            if (used.Add(candidate)) return candidate;
        }

        var fallback = name[..Math.Min(name.Length, 56)] + "-" + Guid.NewGuid().ToString("N")[..6];
        used.Add(fallback);
        return fallback;
    }
}
