using System.Reflection;
using Maieutics.Configuration;
using Maieutics.Execution;

namespace Maieutics.Product.Tests;

internal static class SubagentProfileTestSupport
{
    internal static SubagentProfileRegistry CreateRegistry(
        params SubagentProfileOverride[] overrides)
    {
        var runtime = DispatchProxy.Create<IMaieuticsRuntimeConfiguration, OverrideRuntime>();
        // DispatchProxy returns a generated OverrideRuntime subclass.
        // ReSharper disable RedundantCast
        // ReSharper disable SuspiciousTypeConversion.Global
        ((OverrideRuntime)(object)runtime).Overrides = overrides;
        // ReSharper restore SuspiciousTypeConversion.Global
        // ReSharper restore RedundantCast
        return new SubagentProfileRegistry(() => null, () => runtime);
    }

    private class OverrideRuntime : DispatchProxy
    {
        internal IReadOnlyList<SubagentProfileOverride> Overrides { get; set; } = [];

        protected override object Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name ==
                nameof(IMaieuticsRuntimeConfiguration.SnapshotSubagentProfileOverrides))
                return Overrides;
            throw new NotSupportedException(
                $"The profile test runtime does not support '{targetMethod?.Name}'.");
        }
    }
}
