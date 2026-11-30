using Xunit;

namespace WestyxNexus.Tests;

/// <summary>
/// Every test that mutates a process-wide environment variable for WIF belongs to
/// this collection. xUnit runs tests of one collection sequentially, which is what
/// stops two WIF classes from racing over the same variables.
/// </summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class WifEnvironmentCollection
{
    public const string Name = "wif-environment";
}
