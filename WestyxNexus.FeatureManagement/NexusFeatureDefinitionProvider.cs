using Microsoft.FeatureManagement;
using System.Runtime.CompilerServices;

namespace Westyx.Nexus.FeatureManagement;

/// <summary>
/// Serves Westyx Nexus feature flags to <c>Microsoft.FeatureManagement</c>.
///
/// <para>
/// Every read comes from the <see cref="NexusClient"/>'s in-memory cache, so an
/// <c>IFeatureManager.IsEnabledAsync</c> call makes no network request. The cache
/// is refreshed by the SDK's own TTL polling and SSE stream, which means a flag
/// flipped in the Nexus console takes effect without a restart and without
/// <c>FeatureManagement</c> knowing anything about it.
/// </para>
///
/// <para>
/// <b>Scope: boolean flags only.</b> A Nexus flag exposes <c>is_active</c>
/// (computed from <c>is_enabled</c> plus its schedule window), and separately
/// supports percentage rollout and cohort targeting that are evaluated
/// <i>server-side</i> against a supplied user context. Only <c>is_active</c> is
/// mapped here. Per-user targeting through the FeatureManagement and OpenFeature
/// bridges is not implemented here, deliberately: a targeting-aware flag would
/// otherwise silently evaluate as its untargeted default, which is worse than not
/// being supported at all.
/// </para>
/// </summary>
public sealed class NexusFeatureDefinitionProvider : IFeatureDefinitionProvider
{
    // Microsoft.FeatureManagement's own configuration provider represents a
    // plain `"MyFeature": true` as a single AlwaysOn filter, and `false` as an
    // empty filter list. Matching that representation exactly is what makes
    // Nexus flags behave identically to configuration-defined ones.
    private const string AlwaysOnFilterName = "AlwaysOn";

    private readonly NexusClient _client;

    /// <summary>Creates a provider over an existing client.</summary>
    public NexusFeatureDefinitionProvider(NexusClient client)
    {
        ArgumentNullException.ThrowIfNull(client);
        _client = client;
    }

    /// <inheritdoc/>
    public Task<FeatureDefinition> GetFeatureDefinitionAsync(string featureName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(featureName);

        var flags = _client.GetAllFlags();
        if (!flags.TryGetValue(featureName, out var isActive))
        {
            // Unknown feature. Returning null is the contract the built-in
            // providers use; FeatureManagement then treats the feature as
            // undefined and applies its own missing-feature behaviour rather
            // than silently reporting it as disabled.
            return Task.FromResult<FeatureDefinition>(null!);
        }

        return Task.FromResult(Build(featureName, isActive));
    }

    /// <inheritdoc/>
    public async IAsyncEnumerable<FeatureDefinition> GetAllFeatureDefinitionsAsync()
    {
        foreach (var (key, isActive) in _client.GetAllFlags())
            yield return Build(key, isActive);

        // Nothing here awaits: the whole snapshot is already in memory. The
        // method is async only because the interface returns IAsyncEnumerable.
        await Task.CompletedTask.ConfigureAwait(false);
    }

    private static FeatureDefinition Build(string name, bool isActive) => new()
    {
        Name = name,
        EnabledFor = isActive
            ? new[] { new FeatureFilterConfiguration { Name = AlwaysOnFilterName } }
            : Array.Empty<FeatureFilterConfiguration>(),
    };
}
