using System.Diagnostics.CodeAnalysis;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Westyx.Nexus;
using Westyx.Nexus.DependencyInjection;

// A knowing departure from Microsoft's guidance, which reserves this namespace for
// its own packages: Serilog, Polly and the AWS and Azure SDKs all register their
// Add* extensions here, so a developer who types `services.` with their usual usings
// sees AddWestyxNexus with the rest.
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Registers the Westyx Nexus client with the dependency-injection container.
/// </summary>
public static class NexusServiceCollectionExtensions
{
    /// <summary>
    /// Registers a <see cref="NexusClient"/> singleton from an existing
    /// <see cref="NexusConfig"/> - the same object
    /// <c>builder.Configuration.AddWestyx(config)</c> takes, so one configuration can
    /// drive both without being retyped into <see cref="NexusOptions"/>.
    /// <para>
    /// <see cref="NexusConfig.HttpClient"/> and <see cref="NexusConfig.StreamHandler"/>
    /// are rejected rather than ignored: on this path both come from
    /// <c>IHttpClientFactory</c>, and dropping them would mean the caller's handler
    /// never runs.
    /// </para>
    /// </summary>
    /// <remarks>
    /// This registers a client of its own. An application that also calls
    /// <c>builder.Configuration.AddWestyx(config)</c> gets a second one - two syncs,
    /// two poll loops, two SSE connections. Use <c>builder.AddWestyxNexus(config)</c>
    /// from <c>WestyxNexus.Extensions.Configuration</c> for one client serving both.
    /// </remarks>
    public static IServiceCollection AddWestyxNexus(this IServiceCollection services, NexusConfig config)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(config);

        if (config.HttpClient is not null)
            throw new ArgumentException(
                "NexusConfig.HttpClient cannot be used with AddWestyxNexus: the sync client comes from " +
                "IHttpClientFactory. Configure it with services.AddHttpClient(NexusHttpClientNames.Sync).",
                nameof(config));

        if (config.StreamHandler is not null)
            throw new ArgumentException(
                "NexusConfig.StreamHandler cannot be used with AddWestyxNexus: the stream handler comes from " +
                "IHttpClientFactory. Configure it with services.AddHttpClient(NexusHttpClientNames.Stream).",
                nameof(config));

        if (config.PooledConnectionLifetime is not null)
            throw new ArgumentException(
                "NexusConfig.PooledConnectionLifetime cannot be used with AddWestyxNexus: IHttpClientFactory owns " +
                "handler lifetime. Configure it with services.AddHttpClient(NexusHttpClientNames.Sync)" +
                ".SetHandlerLifetime(...).",
                nameof(config));

        // LoggerFactory and Observer are service-typed, so they cannot ride on
        // NexusOptions; they go to this client alone. Registering them would replace
        // the host's ILoggerFactory for every other library in the container.
        return services.AddWestyxNexusCore(o =>
        {
            // Every remaining NexusConfig property is carried, and a reflection test
            // fails when one is neither copied here nor rejected above.
            o.BaseUrl              = config.BaseUrl ?? string.Empty;
            o.ApiKey               = config.ApiKey;
            o.Ttl                  = config.Ttl;
            o.Wif                  = config.Wif is null ? null : WifOptions.FromConfig(config.Wif);
            o.SseReconnectCooldown = config.SseReconnectCooldown;
            o.StreamIdleTimeout    = config.StreamIdleTimeout;
            o.StreamConnectTimeout = config.StreamConnectTimeout;
            o.LogSyncErrors        = config.LogSyncErrors;
            o.ClosedNetwork        = config.ClosedNetwork;
            o.ProxyPort            = config.ProxyPort;
            o.ProxyUrl             = config.ProxyUrl;
            o.CaCertFile           = config.CaCertFile;
        }, config.LoggerFactory, config.Observer);
    }

    /// <summary>
    /// Registers the client from a configuration section, e.g.
    /// <c>services.AddWestyxNexus(builder.Configuration.GetSection("Nexus"))</c>.
    /// </summary>
    /// <example>
    /// <code>
    /// {
    ///   "Nexus": {
    ///     "BaseUrl": "https://my-slug.westyx.dev",
    ///     "Wif": { "Enabled": true, "Provider": "kubernetes" }
    ///   }
    /// }
    /// </code>
    /// </example>
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(NexusOptions))]
    [DynamicDependency(DynamicallyAccessedMemberTypes.PublicProperties, typeof(WifOptions))]
    [UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "The bound types' properties are preserved by the DynamicDependency attributes.")]
    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "The bound surface is scalars, an array and one nested class - no generic instantiation.")]
    public static IServiceCollection AddWestyxNexus(this IServiceCollection services, IConfiguration section)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(section);
        return services.AddWestyxNexus(section.Bind);
    }

    /// <summary>
    /// Registers the client from a configuration delegate - the overload the other two
    /// delegate to, and the one to use when the values come from code rather than from
    /// an <see cref="IConfiguration"/> section.
    /// </summary>
    /// <example>
    /// <code>
    /// builder.Services.AddWestyxNexus(options =>
    /// {
    ///     options.BaseUrl = "https://my-slug.westyx.dev";
    ///     options.ApiKey  = builder.Configuration["Nexus:ApiKey"];
    /// });
    /// </code>
    /// </example>
    /// <param name="services">The container.</param>
    /// <param name="configure">Fills in <see cref="NexusOptions"/>.</param>
    /// <exception cref="ArgumentException">
    /// neither <see cref="NexusOptions.BaseUrl"/> nor <c>WESTYX_SERVICE_ENDPOINT</c> names an endpoint, or an option that belongs to
    /// <c>IHttpClientFactory</c> on this path was set on the config.
    /// </exception>
    /// <remarks>
    /// Replacing a client's primary handler via
    /// <c>services.AddHttpClient(NexusHttpClientNames.Sync).ConfigurePrimaryHttpMessageHandler(...)</c>
    /// (or <c>Stream</c>) overrides the SDK's closed-network proxy and custom Root CA wiring.
    /// </remarks>
    public static IServiceCollection AddWestyxNexus(this IServiceCollection services, Action<NexusOptions> configure)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configure);
        return services.AddWestyxNexusCore(configure, loggerFactory: null, observer: null);
    }

    private static IServiceCollection AddWestyxNexusCore(
        this IServiceCollection services,
        Action<NexusOptions> configure,
        ILoggerFactory? loggerFactory,
        IStreamObserver? observer)
    {
        var options = new NexusOptions();
        configure(options);

        var (endpoint, endpointSource) = ServiceEndpoint.Resolve(options.BaseUrl, "NexusOptions.BaseUrl", nameof(configure));
        _ = Uri.TryCreate(endpoint, UriKind.Absolute, out var baseUri);
        var closedNetwork = ClosedNetworkSettings.Resolve(
            options.ClosedNetwork, options.ProxyPort, options.ProxyUrl, options.CaCertFile, baseUri, endpointSource);

        // Keep the first registration's settings in sync with TryAddSingleton(NexusClientProvider)
        // so a later AddWestyxNexus call cannot overwrite the shared named clients' proxy or CA.
        services.TryAddSingleton(closedNetwork);

        // Redirects are refused on both clients: every request carries a credential,
        // and the runtime strips only Authorization on a cross-host redirect - the
        // SDK's X-Nexus-API-Key is a custom header it would forward. Cookies are off:
        // the API sets none, and a pooled handler would share a jar across requests.
        // Handler rotation stays the factory's. Overriding the primary handler via
        // ConfigurePrimaryHttpMessageHandler replaces closed-network proxy/CA wiring.
        services.AddHttpClient(NexusHttpClientNames.Sync, static c => c.Timeout = TimeSpan.FromSeconds(10))
            .ConfigurePrimaryHttpMessageHandler(static sp => NewPrimaryHandler(sp.GetRequiredService<ClosedNetworkSettings>()));

        // The SSE client must never time out. Each connection attempt takes a fresh
        // client, so rotation applies from the next reconnect; an expired handler
        // stays alive under a connection still open on it.
        services.AddHttpClient(NexusHttpClientNames.Stream, static c => c.Timeout = Timeout.InfiniteTimeSpan)
            .ConfigurePrimaryHttpMessageHandler(static sp => NewPrimaryHandler(sp.GetRequiredService<ClosedNetworkSettings>()));

        services.TryAddSingleton(sp =>
        {
            var httpClientFactory = sp.GetRequiredService<IHttpClientFactory>();
            var logs              = loggerFactory ?? sp.GetService<ILoggerFactory>() ?? NullLoggerFactory.Instance;
            var credentialSource  = sp.GetService<IWifCredentialSource>();
            var streamObserver    = observer ?? sp.GetService<IStreamObserver>();

            // A fresh client per request, as Microsoft's guidance for a singleton
            // using IHttpClientFactory has it: a cached one would pin its handler.
            return new NexusClientProvider(() => NexusClient.CreateAsync(options.ToConfig(
                () => httpClientFactory.CreateClient(NexusHttpClientNames.Sync),
                () => httpClientFactory.CreateClient(NexusHttpClientNames.Stream),
                logs, credentialSource, streamObserver)));
        });

        services.TryAddSingleton(sp => sp.GetRequiredService<NexusClientProvider>().Get());

        // At the front, so the client is initialised before any hosted service
        // registered earlier can resolve it and block.
        services.Insert(0, ServiceDescriptor.Singleton<IHostedService>(sp =>
            new NexusClientHostedService(sp.GetRequiredService<NexusClientProvider>(), options.EnableStream)));

        return services;
    }

    private static SocketsHttpHandler NewPrimaryHandler(ClosedNetworkSettings closedNetwork)
    {
        var handler = new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false };
        closedNetwork.ApplyTo(handler);
        return handler;
    }
}
