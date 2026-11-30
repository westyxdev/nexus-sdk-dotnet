using System.Reflection;
using Westyx.Nexus;
using Westyx.Nexus.DependencyInjection;
using Xunit;

namespace WestyxNexus.Tests;

/// <summary>
/// The general guard this release establishes: it must fail for a FUTURE option,
/// not only for WIF.
/// </summary>
public sealed class NexusOptionsSurfaceTests
{
    private static readonly Assembly[] OptionAssemblies =
    [
        typeof(NexusOptions).Assembly,
        typeof(NexusHostApplicationBuilderExtensions).Assembly,
    ];

    /// <summary>
    /// A configuration-bindable options property must never be an enum. Measured
    /// against binder 8.0.0: "999" and "Aws,Gcp" bind silently to undefined
    /// values, the wire spelling does not bind at all, and a [TypeConverter]
    /// repair makes the reflection binder and the source-generated binder
    /// disagree - so the same appsettings.json would mean two different things
    /// depending on how the consumer publishes. Keep the bindable surface strings
    /// and convert in SDK-owned code.
    /// </summary>
    [Fact]
    public void NoBindableOptionsPropertyIsAnEnum()
    {
        var (offenders, _) = WalkOptionTypes();
        Assert.Empty(offenders);
    }

    /// <summary>A guard that silently examines nothing is worse than no guard.</summary>
    [Fact]
    public void TheGuardIsNotVacuous()
    {
        var (_, inspected) = WalkOptionTypes();

        Assert.Contains($"{nameof(NexusOptions)}.{nameof(NexusOptions.Wif)}", inspected);
        Assert.Contains($"{nameof(WifOptions)}.{nameof(WifOptions.Provider)}", inspected);
        Assert.True(inspected.Count(p => p.StartsWith($"{nameof(WifOptions)}.", StringComparison.Ordinal)) > 1);
    }

    /// <summary>
    /// Every public property of <see cref="WifConfig"/> is either carried onto
    /// <see cref="WifOptions"/> or explicitly rejected. A property added to
    /// <see cref="WifConfig"/> later fails here rather than being dropped in
    /// silence.
    /// </summary>
    [Fact]
    public void WifOptions_AccountsForEveryWifConfigProperty()
    {
        // CredentialSource is service-typed, so it is registered into the
        // container directly instead of carried onto WifOptions - see its remarks.
        var rejected = new HashSet<string>(StringComparer.Ordinal)
        {
            nameof(WifConfig.CredentialSource),
        };

        var carried = typeof(WifOptions)
            .GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Select(p => p.Name)
            .ToHashSet(StringComparer.Ordinal);

        var unaccounted = typeof(WifConfig)
            .GetProperties(BindingFlags.Public | BindingFlags.Instance)
            .Select(p => p.Name)
            .Where(name => !rejected.Contains(name) && !carried.Contains(name))
            .ToList();

        Assert.Empty(unaccounted);
    }

    private static (List<string> Offenders, List<string> Inspected) WalkOptionTypes()
    {
        var offenders = new List<string>();
        var inspected = new List<string>();
        var seen      = new HashSet<Type>();

        foreach (var type in OptionAssemblies.SelectMany(a => a.GetExportedTypes())
                                             .Where(t => t.IsClass && t.Name.EndsWith("Options", StringComparison.Ordinal)))
        {
            Walk(type);
        }

        return (offenders, inspected);

        void Walk(Type type)
        {
            if (!seen.Add(type)) return;
            foreach (var p in type.GetProperties(BindingFlags.Public | BindingFlags.Instance))
            {
                if (p.GetSetMethod() is null) continue;
                inspected.Add($"{type.Name}.{p.Name}");

                var t = Nullable.GetUnderlyingType(p.PropertyType) ?? p.PropertyType;
                if (t.IsEnum)
                    offenders.Add($"{type.Name}.{p.Name} is {t.Name}");
                // Follow SDK-owned composite option types (e.g. NexusOptions.Wif).
                else if (t.IsClass && OptionAssemblies.Contains(t.Assembly))
                    Walk(t);
            }
        }
    }
}
