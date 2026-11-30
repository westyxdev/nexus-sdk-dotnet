using Westyx.Nexus;
using Xunit;

namespace WestyxNexus.Tests;

/// <summary>
/// Pins the provider type itself: the documented default, the construction-time
/// closing of a set the CLR does not close, and the wire mapping that is the
/// single source of truth for the spellings.
/// </summary>
public sealed class NexusWifProviderTypeTests
{
    [Fact]
    public void Default_IsAuto()
        => Assert.Equal(WifProvider.Auto, default(WifProvider));

    [Fact]
    public void WifConfig_DefaultProvider_IsAuto()
        => Assert.Equal(WifProvider.Auto, new WifConfig().Provider);

    [Fact]
    public void WifConfig_UndeclaredValue_Throws_AndListsValidValues()
    {
        var ex = Assert.Throws<ArgumentOutOfRangeException>(
            () => new WifConfig { Provider = (WifProvider)999 });
        Assert.Contains("kubernetes", ex.Message, StringComparison.Ordinal);
        Assert.Contains("developer", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void WifConfig_BitwiseOrValue_IsRejected()
    {
        var or = (WifProvider)((int)WifProvider.Aws | (int)WifProvider.Azure);
        // Guard against a vacuous pass: the OR must not itself be a declared member.
        Assert.False(Enum.IsDefined(or), $"{(int)or} is a declared member - pick a different pair.");

        Assert.Throws<ArgumentOutOfRangeException>(() => new WifConfig { Provider = or });
    }

    /// <summary>
    /// Documents why the init accessor exists, and why <c>TryParse</c> never calls
    /// <c>Enum.Parse</c>. On an enum with no <c>[Flags]</c>, Enum.Parse still
    /// accepts a bare number and a comma-separated list - and on this enum the
    /// list is worse than an undefined value: <c>"Aws,Gcp"</c> is 2|3 = 3, which
    /// is <see cref="WifProvider.Gcp"/>, so the parse would silently select
    /// a different, real provider. Do not delete the guard as paranoia; this test
    /// is the evidence.
    /// </summary>
    [Fact]
    public void EnumParse_AcceptsValuesTheTypeDoesNotDeclare()
    {
        Assert.Equal(999, (int)Enum.Parse<WifProvider>("999"));
        Assert.Equal(WifProvider.Gcp, Enum.Parse<WifProvider>("Aws,Gcp"));

        // The SDK's own parse refuses both.
        Assert.False(WifProviderWire.TryParse("999", out _));
        Assert.False(WifProviderWire.TryParse("Aws,Gcp", out _));
    }

    [Fact]
    public void WireTable_CoversEveryEnumMember()
    {
        foreach (var value in Enum.GetValues<WifProvider>())
        {
            var wire = WifProviderWire.ToWire(value);
            Assert.False(string.IsNullOrWhiteSpace(wire));
            Assert.True(WifProviderWire.TryParse(wire, out var parsed), $"{wire} did not parse back");
            Assert.Equal(value, parsed);
        }
    }

    [Theory]
    [InlineData("kubernetes", WifProvider.Kubernetes)]
    [InlineData("KUBERNETES", WifProvider.Kubernetes)]
    [InlineData("  kubernetes  ", WifProvider.Kubernetes)]
    [InlineData("Kubernetes", WifProvider.Kubernetes)]
    [InlineData("developer", WifProvider.Developer)]
    [InlineData(" developer\t", WifProvider.Developer)]
    [InlineData("auto", WifProvider.Auto)]
    [InlineData("gcp", WifProvider.Gcp)]
    [InlineData("azure", WifProvider.Azure)]
    public void TryParse_AcceptsWireAndMemberSpellings(string text, WifProvider expected)
    {
        Assert.True(WifProviderWire.TryParse(text, out var parsed));
        Assert.Equal(expected, parsed);
    }

    [Theory]
    [InlineData("999")]
    [InlineData("0")]
    [InlineData("-1")]
    [InlineData("Aws,Gcp")]
    [InlineData("aws,gcp")]
    [InlineData("okta")]
    [InlineData("aws_iam")]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public void TryParse_RejectsNumericsCommaListsAndUnknownNames(string? text)
    {
        Assert.False(WifProviderWire.TryParse(text, out var parsed));
        Assert.Equal(WifProvider.Auto, parsed);
    }

    [Fact]
    public void ToWire_UsesTheProtocolSpellings()
    {
        Assert.Equal("kubernetes", WifProviderWire.ToWire(WifProvider.Kubernetes));
        Assert.Equal("developer", WifProviderWire.ToWire(WifProvider.Developer));
    }

    [Fact]
    public void ValidValues_ListsEveryWireSpelling()
    {
        foreach (var value in Enum.GetValues<WifProvider>())
        {
            Assert.Contains(WifProviderWire.ToWire(value), WifProviderWire.ValidValues, StringComparison.Ordinal);
        }
    }
}
