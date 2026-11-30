using Microsoft.Extensions.DependencyInjection.Extensions;
using Westyx.Nexus;
using Westyx.Nexus.Wif.Aws;

// Same placement as the SDK's own AddWestyxNexus - see the "Design decisions and
// deviations" section of the README for why this namespace rather than a Westyx.* one.
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Registers the <c>aws_iam</c> workload-identity credential source with the
/// dependency-injection container.
/// </summary>
public static class AwsIamServiceCollectionExtensions
{
    /// <summary>
    /// Registers <see cref="AwsIamCredentialSource"/> as the container's
    /// <see cref="IWifCredentialSource"/>, which <c>AddWestyxNexus</c> picks up.
    /// Call it alongside the client registration; order does not matter.
    /// </summary>
    /// <example>
    /// <code>
    /// builder.Services
    ///     .AddWestyxNexus(builder.Configuration.GetSection("Nexus"))
    ///     .AddWestyxNexusAwsIam();
    /// </code>
    /// </example>
    /// <param name="services">The container.</param>
    /// <param name="region">
    /// AWS region for the STS endpoint. Null takes the standard AWS configuration chain.
    /// </param>
    /// <remarks>
    /// A credential source already registered in the container wins - the
    /// registration here is a <c>TryAdd</c>.
    /// </remarks>
    public static IServiceCollection AddWestyxNexusAwsIam(this IServiceCollection services, string? region = null)
    {
        ArgumentNullException.ThrowIfNull(services);
        services.TryAddSingleton(_ => AwsIamCredentialSource.Create(region));
        return services;
    }
}
