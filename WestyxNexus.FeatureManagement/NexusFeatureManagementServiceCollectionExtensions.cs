using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.FeatureManagement;
using Westyx.Nexus;
using Westyx.Nexus.FeatureManagement;

// Deliberately placed in Microsoft.Extensions.DependencyInjection rather than a
// Westyx.* namespace. Microsoft's guidance reserves this namespace for official
// Microsoft packages, and we are knowingly departing from it: Serilog, Polly and
// the AWS and Azure SDKs all register their Add* extensions here, so a developer
// who types `services.` with their usual usings sees AddWestyxNexus* alongside
// everything else. Following the letter of the guidance while every neighbouring
// package ignores it would make this SDK the odd one out. See the "Design
// decisions and deviations" section of the README.
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Registers the Westyx Nexus feature-flag source with
/// <c>Microsoft.FeatureManagement</c>.
/// </summary>
public static class NexusFeatureManagementServiceCollectionExtensions
{
    /// <summary>
    /// Wires Nexus feature flags into <c>IFeatureManager</c>.
    ///
    /// <para>
    /// Requires a <see cref="NexusClient"/> in the container - register one with
    /// <c>AddWestyxNexus()</c> from
    /// <c>WestyxNexus.Extensions.DependencyInjection</c> first.
    /// </para>
    /// <para>
    /// Only the boolean <c>is_active</c> state of each flag is mapped; per-user
    /// targeting and percentage rollout are not routed through
    /// <c>IFeatureManager</c>. See <see cref="NexusFeatureDefinitionProvider"/>.
    /// </para>
    /// </summary>
    /// <example>
    /// <code>
    /// builder.Services.AddWestyxNexus(options =>
    /// {
    ///     options.BaseUrl = "https://my-slug.westyx.dev";
    ///     options.ApiKey  = builder.Configuration["Nexus:ApiKey"];
    /// });
    /// builder.Services.AddWestyxNexusFeatureManagement();
    ///
    /// // then, anywhere:
    /// //   if (await featureManager.IsEnabledAsync("new.checkout")) { ... }
    /// </code>
    /// </example>
    public static IFeatureManagementBuilder AddWestyxNexusFeatureManagement(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        // TryAddSingleton, not AddSingleton: AddFeatureManagement() registers the
        // configuration-backed provider by default, and the last registration of
        // a service wins for a single-service resolve. Registering ours first and
        // letting FeatureManagement skip its own keeps Nexus authoritative.
        services.TryAddSingleton<IFeatureDefinitionProvider>(sp =>
            new NexusFeatureDefinitionProvider(RequireClient(sp)));

        return services.AddFeatureManagement();
    }

    /// <summary>
    /// Resolves the client, or explains which call registers it.
    /// </summary>
    /// <remarks>
    /// The container's own message - "No service for type 'Westyx.Nexus.NexusClient'
    /// has been registered" - is true and unhelpful to someone who has a working
    /// client three lines above: <c>builder.Configuration.AddWestyx(config)</c>
    /// creates one but keeps it private to the configuration provider, which is
    /// exactly the case this message exists to name. The failure also arrives late -
    /// the provider is resolved on the first evaluation, not at startup - so the
    /// message is the only context the reader gets.
    /// </remarks>
    private static NexusClient RequireClient(IServiceProvider sp) =>
        sp.GetService<NexusClient>()
        ?? throw new InvalidOperationException(
            "AddWestyxNexusFeatureManagement() needs a NexusClient in the container, and none is registered. " +
            "Call builder.AddWestyxNexus(config) to wire the configuration source and the container over one client, " +
            "or services.AddWestyxNexus(...) if you do not need Nexus configs in IConfiguration. " +
            "builder.Configuration.AddWestyx(config) on its own does not register the client - it keeps its own.");
}
