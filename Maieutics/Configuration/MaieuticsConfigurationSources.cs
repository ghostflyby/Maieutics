using System.Collections;
using Microsoft.Extensions.Configuration;

namespace Maieutics.Configuration;

internal static class MaieuticsConfigurationSources
{
    internal static IReadOnlyDictionary<string, string> CommandLineSwitchMappings { get; } =
        new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["--config"] = "Maieutics:ConfigurationFile",
            ["--config-dir"] = "Maieutics:ConfigRoot",
            ["--plugins-dir"] = "Maieutics:PluginsRoot",
            ["--data-dir"] = "Maieutics:DataRoot",
            ["--cache-dir"] = "Maieutics:CacheRoot",
            ["--runtime-dir"] = "Maieutics:RuntimeRoot",
            ["--temp-dir"] = "Maieutics:TempRoot",
            ["--share-dir"] = "Maieutics:ShareRoot",
            ["--plugin-approvals"] = "Maieutics:PluginApprovalsPath",
            ["--log-dir"] = "Maieutics:LogDirectory",
            ["--user-skills-dir"] = "Maieutics:Skills:UserRoot",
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
        AddAlias(aliases, getEnvironmentVariable, "MAIEUTICS_CONFIG_DIR", "Maieutics:ConfigRoot");
        AddAlias(aliases, getEnvironmentVariable, "MAIEUTICS_PLUGINS_ROOT", "Maieutics:PluginsRoot");
        AddAlias(aliases, getEnvironmentVariable, "MAIEUTICS_DATA_DIR", "Maieutics:DataRoot");
        AddAlias(aliases, getEnvironmentVariable, "MAIEUTICS_CACHE_DIR", "Maieutics:CacheRoot");
        AddAlias(aliases, getEnvironmentVariable, "MAIEUTICS_RUNTIME_DIR", "Maieutics:RuntimeRoot");
        AddAlias(aliases, getEnvironmentVariable, "MAIEUTICS_TEMP_DIR", "Maieutics:TempRoot");
        AddAlias(aliases, getEnvironmentVariable, "MAIEUTICS_SHARE_DIR", "Maieutics:ShareRoot");
        AddAlias(aliases, getEnvironmentVariable, "MAIEUTICS_PLUGIN_APPROVALS", "Maieutics:PluginApprovalsPath");
        AddAlias(aliases, getEnvironmentVariable, "MAIEUTICS_LOG_DIR", "Maieutics:LogDirectory");
        AddAlias(aliases, getEnvironmentVariable, "MAIEUTICS_USER_SKILLS_DIR", "Maieutics:Skills:UserRoot");
        AddAlias(aliases, getEnvironmentVariable, "MAIEUTICS_FRONTEND_DISCOVERY", "Maieutics:Frontend:DiscoveryFile");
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
