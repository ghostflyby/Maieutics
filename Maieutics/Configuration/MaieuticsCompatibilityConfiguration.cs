using Microsoft.Extensions.Configuration;

namespace Maieutics.Configuration;

internal static class MaieuticsCompatibilityConfiguration
{
    internal static MaieuticsCompatibilityOptions Resolve(
        IReadOnlyList<string> args,
        string applicationBaseDirectory,
        string currentDirectory,
        string applicationDataDirectory)
    {
        var configurationFile = MaieuticsConfigurationFile.Resolve(
            args,
            Environment.GetEnvironmentVariable,
            applicationBaseDirectory,
            currentDirectory,
            applicationDataDirectory);
        var builder = new ConfigurationBuilder();
        if (configurationFile.Path is { } path)
        {
            if (!File.Exists(path))
            {
                if (configurationFile.Required)
                    throw new FileNotFoundException(
                        "The selected Maieutics configuration file does not exist.", path);
            }
            else
            {
                builder.AddJsonFile(path, optional: false, reloadOnChange: false);
            }
        }

        builder.AddEnvironmentVariables();
        var configuration = builder.Build();
        var options = new MaieuticsCompatibilityOptions();
        configuration.GetSection($"{MaieuticsOptions.SectionName}:Compatibility").Bind(options);
        options.Validate();
        return options;
    }
}
