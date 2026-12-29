using Microsoft.Extensions.Configuration;

namespace Maieutics.Configuration;

internal static class MaieuticsCompatibilityConfiguration
{
    internal static (IConfigurationRoot Configuration, MaieuticsCompatibilityOptions Options) ResolveWithConfiguration(
        IReadOnlyList<string> args,
        string applicationBaseDirectory,
        string currentDirectory,
        IConfigRootPath configRoot,
        IReadOnlyDictionary<string, string?>? environmentVariables = null)
    {
        var rawEnvironment = environmentVariables is null
            ? MaieuticsConfigurationSources.ReadProcessEnvironment()
            : new Dictionary<string, string?>(environmentVariables, StringComparer.OrdinalIgnoreCase);
        Func<string, string?> getEnvironmentVariable = environmentVariables is null
            ? Environment.GetEnvironmentVariable
            : name => rawEnvironment.TryGetValue(name, out var value) ? value : null;
        var configurationFile = MaieuticsConfigurationFile.Resolve(
            args,
            getEnvironmentVariable,
            applicationBaseDirectory,
            currentDirectory,
            configRoot);
        return BuildConfigurationAndOptions(args, configurationFile, getEnvironmentVariable, rawEnvironment);
    }

    internal static MaieuticsCompatibilityOptions Resolve(
        IReadOnlyList<string> args,
        string applicationBaseDirectory,
        string currentDirectory,
        IConfigRootPath configRoot,
        IReadOnlyDictionary<string, string?>? environmentVariables = null) =>
        ResolveWithConfiguration(args, applicationBaseDirectory, currentDirectory, configRoot, environmentVariables).Options;

    internal static MaieuticsCompatibilityOptions Resolve(
        IReadOnlyList<string> args,
        string applicationBaseDirectory,
        string currentDirectory,
        string applicationDataDirectory,
        IReadOnlyDictionary<string, string?>? environmentVariables = null)
    {
        var rawEnvironment = environmentVariables is null
            ? MaieuticsConfigurationSources.ReadProcessEnvironment()
            : new Dictionary<string, string?>(environmentVariables, StringComparer.OrdinalIgnoreCase);
        Func<string, string?> getEnvironmentVariable = environmentVariables is null
            ? Environment.GetEnvironmentVariable
            : name => rawEnvironment.TryGetValue(name, out var value) ? value : null;
        var configurationFile = MaieuticsConfigurationFile.Resolve(
            args,
            getEnvironmentVariable,
            applicationBaseDirectory,
            currentDirectory,
            applicationDataDirectory);
        return BuildConfigurationAndOptions(args, configurationFile, getEnvironmentVariable, rawEnvironment).Options;
    }

    private static (IConfigurationRoot Configuration, MaieuticsCompatibilityOptions Options) BuildConfigurationAndOptions(
        IReadOnlyList<string> args,
        MaieuticsConfigurationFile configurationFile,
        Func<string, string?> getEnvironmentVariable,
        IReadOnlyDictionary<string, string?> rawEnvironment)
    {
        var builder = new ConfigurationBuilder();
        MaieuticsConfigurationSources.AddSharedSources(
            builder,
            args,
            configuration =>
            {
                if (configurationFile.Path is not { } path) return;
                if (!File.Exists(path))
                {
                    if (configurationFile.Required)
                        throw new FileNotFoundException(
                            "The selected Maieutics configuration file does not exist.", path);
                    return;
                }

                configuration.AddJsonFile(path, optional: false, reloadOnChange: false);
            },
            getEnvironmentVariable,
            configuration => configuration.AddInMemoryCollection(
                MaieuticsConfigurationSources.NormalizeEnvironment(rawEnvironment)));
        var configuration = builder.Build();
        var options = new MaieuticsCompatibilityOptions();
        configuration.GetSection($"{MaieuticsOptions.SectionName}:Compatibility").Bind(options);
        options.Validate();
        return (configuration, options);
    }
}
