using System.Collections;
using Microsoft.Extensions.Configuration;

namespace Maieutics.Configuration;

internal static class MaieuticsConfigurationSources
{
    internal static IReadOnlyDictionary<string, string> CommandLineSwitchMappings { get; } =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["--config"] = "Maieutics:ConfigurationFile",
            ["--frontend-discovery"] = "Maieutics:Frontend:DiscoveryFile",
            ["--profile"] = "Maieutics:DefaultProfile",
            ["--provider"] = "Maieutics:Model:Provider",
            ["--model"] = "Maieutics:Model:Name",
            ["--openai-api"] = "Maieutics:Sources:openai:ApiFlavor"
        };

    internal static IReadOnlyDictionary<string, string?> ReadProcessEnvironment()
    {
        var result = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (DictionaryEntry entry in Environment.GetEnvironmentVariables())
        {
            if (entry.Key is string key && entry.Value is string value)
                result[key] = value;
        }

        return result;
    }

    internal static IReadOnlyDictionary<string, string?> NormalizeEnvironment(
        IEnumerable<KeyValuePair<string, string?>> variables)
    {
        var result = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in variables)
            result[key.Replace("__", ConfigurationPath.KeyDelimiter, StringComparison.Ordinal)] = value;
        return result;
    }

    internal static void AddSharedSources(
        IConfigurationBuilder builder,
        IReadOnlyList<string> args,
        Action<IConfigurationBuilder> addJsonSources,
        Func<string, string?> getEnvironmentVariable,
        Action<IConfigurationBuilder> addEnvironmentVariables)
    {
        addJsonSources(builder);
        builder.AddInMemoryCollection(GetEnvironmentAliases(getEnvironmentVariable));
        addEnvironmentVariables(builder);
        builder.AddCommandLine([.. args], new Dictionary<string, string>(CommandLineSwitchMappings));
    }

    internal static bool IsCommandLineOption(string argument)
    {
        var name = argument;
        var equals = argument.IndexOf('=');
        if (equals >= 0) name = argument[..equals];
        return CommandLineSwitchMappings.ContainsKey(name) ||
               name.StartsWith("--Maieutics:", StringComparison.OrdinalIgnoreCase);
    }

    private static IReadOnlyDictionary<string, string?> GetEnvironmentAliases(
        Func<string, string?> getEnvironmentVariable)
    {
        var aliases = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        AddAlias(aliases, getEnvironmentVariable, "MAIEUTICS_PROFILE", "Maieutics:DefaultProfile");
        AddAlias(aliases, getEnvironmentVariable, "MAIEUTICS_PROVIDER", "Maieutics:Model:Provider");
        AddAlias(aliases, getEnvironmentVariable, "MAIEUTICS_MODEL", "Maieutics:Model:Name");
        AddAlias(aliases, getEnvironmentVariable, "MAIEUTICS_OPENAI_API", "Maieutics:Sources:openai:ApiFlavor");
        AddAlias(aliases, getEnvironmentVariable, "OPENAI_API_KEY", "Maieutics:Sources:openai:ApiKey");
        AddAlias(aliases, getEnvironmentVariable, "OPENAI_BASE_URL", "Maieutics:Sources:openai:Endpoint");
        AddAlias(aliases, getEnvironmentVariable, "ANTHROPIC_API_KEY", "Maieutics:Sources:anthropic:ApiKey");
        AddAlias(aliases, getEnvironmentVariable, "ANTHROPIC_BASE_URL", "Maieutics:Sources:anthropic:Endpoint");
        return aliases;
    }

    private static void AddAlias(
        IDictionary<string, string?> aliases,
        Func<string, string?> getEnvironmentVariable,
        string environmentVariable,
        string key)
    {
        var value = getEnvironmentVariable(environmentVariable);
        if (!string.IsNullOrWhiteSpace(value)) aliases.Add(key, value);
    }
}
