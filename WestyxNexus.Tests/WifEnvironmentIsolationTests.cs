using System.Reflection;
using Xunit;

namespace WestyxNexus.Tests;

/// <summary>
/// Pins the invariant that keeps WIF environment-variable tests isolated: every
/// test class that mutates a process-wide variable shares one collection whose
/// parallelisation is disabled, so no two of them race over the same variable
/// (<c>WESTYX_DEV_TOKEN</c> among them). A refactor that drops the attribute
/// fails here, not as an intermittent test failure attributable to nothing.
/// </summary>
public sealed class WifEnvironmentIsolationTests
{
    [Fact]
    public void EnvMutatingWifClasses_ShareTheNonParallelCollection()
    {
        foreach (var type in new[] { typeof(NexusWifAzureEntraTests), typeof(NexusWifDeveloperTests), typeof(NexusWifTests), typeof(ServiceEndpointTests) })
        {
            var collection = type.GetCustomAttribute<CollectionAttribute>();
            Assert.NotNull(collection);
            Assert.Equal(WifEnvironmentCollection.Name, collection!.Name);
        }

        var definition = typeof(WifEnvironmentCollection)
            .GetCustomAttribute<CollectionDefinitionAttribute>();
        Assert.NotNull(definition);
        Assert.True(
            definition!.DisableParallelization,
            "the wif-environment collection must stay non-parallel or env-var tests can race");
    }
}
