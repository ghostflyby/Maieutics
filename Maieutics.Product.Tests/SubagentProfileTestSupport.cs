using System.Reflection;
using Maieutics.Configuration;
using Maieutics.Execution;

namespace Maieutics.Product.Tests;

internal static class SubagentProfileTestSupport
{
    private interface IOverrideRuntime : IMaieuticsRuntimeConfiguration
    {
        void Initialize(SubagentProfileOverride[] overrides);
    }

    internal static SubagentProfileRegistry CreateRegistry(
        params SubagentProfileOverride[] overrides)
    {
        var runtime = DispatchProxy.Create<IOverrideRuntime, OverrideRuntime>();
        runtime.Initialize(overrides);
        return new SubagentProfileRegistry(() => null, () => runtime);
    }

    private class OverrideRuntime : DispatchProxy
    {
        private IReadOnlyList<SubagentProfileOverride> _overrides = [];

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod is null)
                throw new InvalidOperationException("The profile test runtime call is missing a target method.");
            if (targetMethod.Name == nameof(IOverrideRuntime.Initialize) &&
                args is [SubagentProfileOverride[] overrides])
            {
                _overrides = overrides;
                return null;
            }

            if (targetMethod.Name ==
                nameof(IMaieuticsRuntimeConfiguration.SnapshotSubagentProfileOverrides))
                return _overrides;
            throw new NotSupportedException(
                $"The profile test runtime does not support '{targetMethod.Name}'.");
        }
    }
}
