using Maieutics;
using Maieutics.Compatibility;
using Maieutics.Plugins;

if (args.Length > 0 && string.Equals(args[0], "plugin", StringComparison.Ordinal))
    return await PluginCli.RunAsync(args[1..], CancellationToken.None);

await MaieuticsHost.CreateApplication(args).RunAsync();
return 0;
