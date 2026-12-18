using System.Reflection;
using System.Runtime.CompilerServices;
using Maieutics.Configuration;
using Maieutics.Execution;

namespace Maieutics.Product.Tests;

internal static class SubagentProfileTestSupport
{
    private static readonly ConditionalWeakTable<object, IReadOnlyList<SubagentProfileOverride>> Overrides = new();

    internal static SubagentProfileRegistry CreateRegistry(
        params SubagentProfileOverride[] overrides)
    {
        var runtime = DispatchProxy.Create<IMaieuticsRuntimeConfiguration, OverrideRuntime>();
        Overrides.Add(runtime, overrides);
        return new SubagentProfileRegistry(() => null, () => runtime);
    }

    private class OverrideRuntime : DispatchProxy
    {
        protected override object Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == nameof(IMaieuticsRuntimeConfiguration.SnapshotSubagentProfileOverrides) &&
                Overrides.TryGetValue(this, out var overrides))
                return overrides;
            throw new NotSupportedException(
                $"The profile test runtime does not support '{targetMethod?.Name}'.");
        }
    }
}
