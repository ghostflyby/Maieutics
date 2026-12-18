using System.Text.Json;
using System.Text.RegularExpressions;

namespace Maieutics.Plugins.Contributions;

internal sealed record PromptTemplateArgument(
    string Name,
    string? Description,
    bool Required,
    string? Default);

internal sealed record PromptTemplateDeclaration(
    string Source,
    string Name,
    string Description,
    IReadOnlyList<PromptTemplateArgument> Arguments,
    string Template);

internal sealed record PromptTemplateProviderDeclaration(
    string Export,
    string Name,
    string Description,
    IReadOnlyList<PromptTemplateArgument> Arguments);

internal sealed partial class PromptTemplateContributionKind : ContributionKindContract
{
    public const string ExtensionKind = "PromptTemplate";
    internal const int MaximumTemplates = 32;
    internal const int MaximumDescriptionCharacters = 512;
    internal const int MaximumTemplateCharacters = 32_000;
    internal const int MaximumArguments = 16;

    private static readonly HashSet<string> ReservedNames = new(StringComparer.Ordinal)
    {
        "approve", "allow", "clear", "close", "compact", "current", "deny", "fork", "gc", "list",
        "maieutics", "mcp", "model", "new", "open", "permissions", "plugin", "prompts", "remove",
        "rename", "repair", "reset", "resume", "revoke", "session", "status", "use", "workspace"
    };

    private static readonly Regex PlaceholderPattern = new(
        @"\{\{([A-Za-z0-9_-]+)\}\}", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    public static readonly PromptTemplateContributionKind Instance = new();

    public override string KindName => ExtensionKind;
    public override string? DataEntryName => null;
    public override string? ExtensionPointName => Control.ReplExtensionPointName.PromptTemplate;
    public override bool HasComputeForm => true;
    public override bool HasPublishForm => false;
    public override string? PublishCapability => null;
    public override bool HasDeclarativeRegistrations => false;
    public override ContributionKindMetadata Metadata { get; } = new(
        MaximumTemplates, MaximumTemplates, false, false, null, false);

    internal static bool IsValidName(string? name)
    {
        if (name is not { Length: >= 1 and <= 64 } || ReservedNames.Contains(name)) return false;
        foreach (var character in name)
            if (!(character is >= 'a' and <= 'z' or >= '0' and <= '9' or '-' or '_' or ':'))
                return false;
        return true;
    }

    internal static PromptTemplateProviderDeclaration ParseProvider(JsonElement entry)
    {
        if (entry.ValueKind != JsonValueKind.Object)
            throw new JsonException("PromptTemplate provider entries must be objects.");
        var fields = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in entry.EnumerateObject())
            if (!fields.Add(property.Name) || property.Name is not ("provider" or "name" or "description" or "arguments"))
                throw new JsonException("PromptTemplate provider entries contain an unknown or repeated field.");
        if (!entry.TryGetProperty("provider", out var provider) ||
            provider.ValueKind != JsonValueKind.String ||
            provider.GetString() is not { Length: >= 1 and <= 64 } export)
            throw new JsonException("PromptTemplate provider must name a worker export.");
        var name = ReadRequiredName(entry);
        var description = ReadDescription(entry);
        var arguments = ReadArguments(entry);
        return new PromptTemplateProviderDeclaration(export, name, description, arguments);
    }

    private static string ReadRequiredName(JsonElement entry)
    {
        if (!entry.TryGetProperty("name", out var nameElement) ||
            nameElement.ValueKind != JsonValueKind.String ||
            nameElement.GetString() is not { } name || !IsValidName(name))
            throw new JsonException(
                "PromptTemplate name must contain 1-64 lowercase ASCII letters, digits, '-', '_' or ':', and must not be a reserved command name.");
        return name;
    }

    private static string ReadDescription(JsonElement entry)
    {
        if (!entry.TryGetProperty("description", out var descriptionElement)) return string.Empty;
        if (descriptionElement.ValueKind != JsonValueKind.String ||
            descriptionElement.GetString() is not { Length: <= MaximumDescriptionCharacters } text)
            throw new JsonException(
                $"PromptTemplate description must be a string of at most {MaximumDescriptionCharacters} characters.");
        return text;
    }

    private static IReadOnlyList<PromptTemplateArgument> ReadArguments(JsonElement entry)
    {
        var arguments = new List<PromptTemplateArgument>();
        if (!entry.TryGetProperty("arguments", out var argumentsElement) ||
            argumentsElement.ValueKind == JsonValueKind.Null) return arguments;
        if (argumentsElement.ValueKind != JsonValueKind.Array ||
            argumentsElement.GetArrayLength() > MaximumArguments)
            throw new JsonException($"PromptTemplate arguments must be an array of at most {MaximumArguments} entries.");
        var names = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in argumentsElement.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object)
                throw new JsonException("PromptTemplate argument entries must be objects.");
            var argumentFields = new HashSet<string>(StringComparer.Ordinal);
            foreach (var property in item.EnumerateObject())
                if (!argumentFields.Add(property.Name) ||
                    property.Name is not ("name" or "description" or "required" or "default"))
                    throw new JsonException("PromptTemplate argument contains an unknown or repeated field.");
            if (!item.TryGetProperty("name", out var argumentName) ||
                argumentName.ValueKind != JsonValueKind.String ||
                argumentName.GetString() is not { Length: >= 1 and <= 32 } parsedName ||
                !names.Add(parsedName) ||
                parsedName.Any(static character =>
                    !char.IsAsciiLetterOrDigit(character) && character is not ('_' or '-')))
                throw new JsonException("PromptTemplate argument names must be unique ASCII letters, digits, '_' or '-'.");
            string? argumentDescription = null;
            var required = false;
            string? defaultValue = null;
            if (item.TryGetProperty("description", out var description))
            {
                if (description.ValueKind != JsonValueKind.String)
                    throw new JsonException("PromptTemplate argument description must be a string.");
                argumentDescription = description.GetString();
            }

            if (item.TryGetProperty("required", out var requiredElement))
            {
                if (requiredElement.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                    throw new JsonException("PromptTemplate argument required must be a boolean.");
                required = requiredElement.GetBoolean();
            }

            if (item.TryGetProperty("default", out var defaultElement))
            {
                if (defaultElement.ValueKind != JsonValueKind.String)
                    throw new JsonException("PromptTemplate argument default must be a string.");
                defaultValue = defaultElement.GetString();
            }

            arguments.Add(new PromptTemplateArgument(parsedName, argumentDescription, required, defaultValue));
        }

        return arguments;
    }

    internal static PromptTemplateDeclaration ParseStatic(JsonElement entry, string source)
    {
        if (entry.ValueKind != JsonValueKind.Object)
            throw new JsonException("PromptTemplate entries must be objects.");
        var fields = new HashSet<string>(StringComparer.Ordinal);
        foreach (var property in entry.EnumerateObject())
            if (!fields.Add(property.Name) ||
                property.Name is not ("name" or "description" or "arguments" or "template"))
                throw new JsonException("PromptTemplate contains an unknown or repeated field.");
        if (!entry.TryGetProperty("name", out var nameElement) ||
            nameElement.ValueKind != JsonValueKind.String ||
            nameElement.GetString() is not { } name || !IsValidName(name))
            throw new JsonException(
                "PromptTemplate name must contain 1-64 lowercase ASCII letters, digits, '-', '_' or ':', and must not be a reserved command name.");
        string? description = null;
        if (entry.TryGetProperty("description", out var descriptionElement))
        {
            if (descriptionElement.ValueKind != JsonValueKind.String ||
                descriptionElement.GetString() is not { Length: <= MaximumDescriptionCharacters } text)
                throw new JsonException(
                    $"PromptTemplate description must be a string of at most {MaximumDescriptionCharacters} characters.");
            description = text;
        }

        var arguments = new List<PromptTemplateArgument>();
        if (entry.TryGetProperty("arguments", out var argumentsElement) &&
            argumentsElement.ValueKind != JsonValueKind.Null)
        {
            if (argumentsElement.ValueKind != JsonValueKind.Array ||
                argumentsElement.GetArrayLength() > MaximumArguments)
                throw new JsonException($"PromptTemplate arguments must be an array of at most {MaximumArguments} entries.");
            var names = new HashSet<string>(StringComparer.Ordinal);
            foreach (var item in argumentsElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object)
                    throw new JsonException("PromptTemplate argument entries must be objects.");
                var argumentFields = new HashSet<string>(StringComparer.Ordinal);
                foreach (var property in item.EnumerateObject())
                    if (!argumentFields.Add(property.Name) ||
                        property.Name is not ("name" or "description" or "required" or "default"))
                        throw new JsonException("PromptTemplate argument contains an unknown or repeated field.");
                if (!item.TryGetProperty("name", out var argumentName) ||
                    argumentName.ValueKind != JsonValueKind.String ||
                    argumentName.GetString() is not { Length: >= 1 and <= 32 } parsedName ||
                    !names.Add(parsedName) ||
                    parsedName.Any(static character =>
                        !char.IsAsciiLetterOrDigit(character) && character is not ('_' or '-')))
                    throw new JsonException("PromptTemplate argument names must be unique ASCII letters, digits, '_' or '-'.");
                string? argumentDescription = null;
                var required = false;
                string? defaultValue = null;
                if (item.TryGetProperty("description", out var argDescription))
                {
                    if (argDescription.ValueKind != JsonValueKind.String)
                        throw new JsonException("PromptTemplate argument description must be a string.");
                    argumentDescription = argDescription.GetString();
                }

                if (item.TryGetProperty("required", out var requiredElement))
                {
                    if (requiredElement.ValueKind is not (JsonValueKind.True or JsonValueKind.False))
                        throw new JsonException("PromptTemplate argument required must be a boolean.");
                    required = requiredElement.GetBoolean();
                }

                if (item.TryGetProperty("default", out var defaultElement))
                {
                    if (defaultElement.ValueKind != JsonValueKind.String)
                        throw new JsonException("PromptTemplate argument default must be a string.");
                    defaultValue = defaultElement.GetString();
                }

                arguments.Add(new PromptTemplateArgument(parsedName, argumentDescription, required, defaultValue));
            }
        }

        if (!entry.TryGetProperty("template", out var templateElement) ||
            templateElement.ValueKind != JsonValueKind.String ||
            templateElement.GetString() is not { } template ||
            string.IsNullOrWhiteSpace(template) || template.Length > MaximumTemplateCharacters)
            throw new JsonException(
                $"PromptTemplate template must be non-blank and at most {MaximumTemplateCharacters} characters.");
        var declaredNames = arguments.Select(static argument => argument.Name).ToHashSet(StringComparer.Ordinal);
        foreach (Match match in PlaceholderPattern.Matches(template))
            if (!declaredNames.Contains(match.Groups[1].Value))
                throw new JsonException(
                    $"PromptTemplate template references undeclared argument '{match.Groups[1].Value}'.");
        var stripped = PlaceholderPattern.Replace(template, string.Empty);
        if (stripped.Contains("{{", StringComparison.Ordinal) ||
            stripped.Contains("}}", StringComparison.Ordinal))
            throw new JsonException("PromptTemplate contains a malformed argument placeholder.");
        return new PromptTemplateDeclaration(source, name, description ?? string.Empty, arguments, template);
    }

    internal static bool TryInterpolate(
        PromptTemplateDeclaration declaration,
        IReadOnlyDictionary<string, string> arguments,
        out string text,
        out string error)
    {
        text = string.Empty;
        if (!TryResolveArguments(declaration.Name, declaration.Arguments, arguments, out var values, out error))
            return false;
        text = PlaceholderPattern.Replace(declaration.Template,
            match => values.TryGetValue(match.Groups[1].Value, out var value) ? value : match.Value);
        return true;
    }

    internal static bool TryResolveArguments(
        string templateName,
        IReadOnlyList<PromptTemplateArgument> declarations,
        IReadOnlyDictionary<string, string> arguments,
        out Dictionary<string, string> values,
        out string error)
    {
        values = new Dictionary<string, string>(StringComparer.Ordinal);
        error = string.Empty;
        foreach (var name in arguments.Keys)
        {
            if (declarations.All(argument => !string.Equals(argument.Name, name, StringComparison.Ordinal)))
            {
                error = $"The prompt template '{templateName}' does not declare argument '{name}'.";
                return false;
            }
        }

        foreach (var argument in declarations)
        {
            if (arguments.TryGetValue(argument.Name, out var value))
            {
                values[argument.Name] = value;
            }
            else if (argument.Default is { } fallback)
            {
                values[argument.Name] = fallback;
            }
            else if (argument.Required)
            {
                error = $"The prompt template '{templateName}' requires argument '{argument.Name}'.";
                return false;
            }
            else
            {
                values[argument.Name] = string.Empty;
            }
        }

        return true;
    }
}
