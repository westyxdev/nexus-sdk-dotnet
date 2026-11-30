using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace Westyx.Nexus;

/// <summary>
/// Owns the <see cref="NexusClient"/> that <c>AddWestyxNexus</c> created on the
/// host builder, so the container disposes it when the application shuts down.
/// </summary>
/// <remarks>
/// The factory registration is what makes the container take ownership -
/// <c>AddSingleton(instance)</c> does not dispose the instance - and it only does so
/// once the service is resolved, which <see cref="NexusClientOwnerInitialiser"/>
/// guarantees.
/// </remarks>
internal sealed class NexusClientOwner : IAsyncDisposable
{
    internal NexusClientOwner(NexusClient client) => Client = client;

    internal NexusClient Client { get; }

    public ValueTask DisposeAsync() => Client.DisposeAsync();
}

/// <summary>
/// Resolves <see cref="NexusClientOwner"/> during startup so the container has
/// realised - and therefore will dispose - the singleton.
/// </summary>
internal sealed class NexusClientOwnerInitialiser : IHostedService
{
    // The unused parameter is the point: it forces the owner singleton into existence.
    internal NexusClientOwnerInitialiser(NexusClientOwner owner) => _ = owner;

    public Task StartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

/// <summary>
/// Wires Westyx Nexus into a host builder in one call, over a single client.
/// </summary>
public static class NexusHostApplicationBuilderExtensions
{
    /// <summary>
    /// Adds Nexus configs to <see cref="IConfiguration"/> <b>and</b> registers the
    /// <see cref="NexusClient"/> in the container, both backed by the same client -
    /// so <c>IConfiguration</c>, <c>AddWestyxNexusSecrets&lt;T&gt;()</c>,
    /// <c>AddWestyxNexusFeatureManagement()</c> and an injected
    /// <see cref="NexusClient"/> all read one cache, over one sync loop and one SSE
    /// connection.
    /// <para>
    /// This is the call to use when you want more than one of those things.
    /// <c>builder.Configuration.AddWestyx(config)</c> serves
    /// <see cref="IConfiguration"/> only and <c>services.AddWestyxNexus(...)</c> the
    /// container only; calling both wires two independent clients.
    /// </para>
    /// <para>
    /// <b>What this path gives up.</b> The configuration provider needs Nexus data
    /// while <see cref="IConfiguration"/> is being built, which is before a service
    /// provider exists, so the client is created here with a blocking initial sync.
    /// Two consequences follow:
    /// </para>
    /// <list type="bullet">
    /// <item><description>
    /// <c>IHttpClientFactory</c> is not used - the client owns its own
    /// <see cref="HttpClient"/>, so no <c>AddHttpClient</c> policy applies to it.
    /// <see cref="NexusConfig.PooledConnectionLifetime"/> is what keeps DNS
    /// observations fresh, defaulting to 2 minutes.
    /// </description></item>
    /// <item><description>
    /// The application's <c>ILoggerFactory</c> does not exist yet, so
    /// <see cref="NexusConfig.LoggerFactory"/> is what routes SDK diagnostics.
    /// </description></item>
    /// </list>
    /// <para>
    /// Without Nexus values in <see cref="IConfiguration"/>, prefer
    /// <c>services.AddWestyxNexus(...)</c>: it wires <c>IHttpClientFactory</c> and
    /// the application's logging, and syncs asynchronously during host startup.
    /// </para>
    /// </summary>
    /// <param name="builder">The host application builder.</param>
    /// <param name="config">Client configuration.</param>
    /// <param name="enableStream">
    /// Start the SSE live-update stream, so <c>IOptionsMonitor&lt;T&gt;</c>
    /// consumers and secret bindings see changes without a restart. Without it
    /// the client syncs once per TTL instead.
    /// </param>
    /// <param name="includeSecrets">
    /// Opt in to placing secrets in <see cref="IConfiguration"/>. Leave this
    /// <c>false</c> and bind secrets with <c>AddWestyxNexusSecrets&lt;T&gt;()</c>
    /// instead - see the overload on <see cref="IConfigurationBuilder"/> for what
    /// the configuration tree exposes.
    /// </param>
    /// <example>
    /// <code>
    /// var builder = WebApplication.CreateBuilder(args);
    ///
    /// builder.AddWestyxNexus(new NexusConfig
    /// {
    ///     BaseUrl = builder.Configuration["Nexus:BaseUrl"]!,
    ///     ApiKey  = builder.Configuration["Nexus:ApiKey"]!,
    /// });
    ///
    /// builder.Services.Configure&lt;MyOptions&gt;(builder.Configuration.GetSection("MyOptions"));
    /// builder.Services.AddWestyxNexusSecrets&lt;MyOptions&gt;("MyOptions");
    /// builder.Services.AddWestyxNexusFeatureManagement();
    /// </code>
    /// </example>
    public static IHostApplicationBuilder AddWestyxNexus(
        this IHostApplicationBuilder builder,
        NexusConfig config,
        bool enableStream = true,
        bool includeSecrets = false)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(config);

        // Two clients is the failure this method exists to prevent, so a second
        // registration is an error rather than a silent winner.
        if (builder.Services.Any(static d => d.ServiceType == typeof(NexusClient)))
            throw new InvalidOperationException(
                "A NexusClient is already registered. builder.AddWestyxNexus(config) registers one itself, so " +
                "combining it with services.AddWestyxNexus(...) would create two clients - two syncs, two poll " +
                "loops and two SSE connections. Keep builder.AddWestyxNexus(config) and drop the other call.");

        // Task.Run rather than blocking directly: host builder configuration is
        // synchronous by contract, and on a host with a SynchronizationContext the
        // continuations would need the very thread this blocks.
        var client = Task.Run(() => NexusClient.CreateAsync(config)).GetAwaiter().GetResult();
        if (enableStream) client.ConnectStream();
        else client.StartTtlRefresh();

        // The configuration source reads this client; it neither creates nor owns one.
        builder.Configuration.AddWestyx(client, includeSecrets: includeSecrets);

        builder.Services.AddSingleton(_ => new NexusClientOwner(client));
        builder.Services.AddSingleton(sp => sp.GetRequiredService<NexusClientOwner>().Client);

        // A factory rather than AddHostedService<T>(): that helper activates the type,
        // which would need a public constructor on an internal class.
        builder.Services.AddSingleton<IHostedService>(sp =>
            new NexusClientOwnerInitialiser(sp.GetRequiredService<NexusClientOwner>()));

        return builder;
    }
}
