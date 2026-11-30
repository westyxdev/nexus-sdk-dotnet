using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using System.Diagnostics.CodeAnalysis;
using Westyx.Nexus;
using Westyx.Nexus.DependencyInjection;

// See NexusServiceCollectionExtensions for why this namespace is used.
namespace Microsoft.Extensions.DependencyInjection;

/// <summary>
/// Binds Westyx Nexus secrets to strongly-typed options <b>without</b> routing
/// them through <see cref="Microsoft.Extensions.Configuration.IConfiguration"/>.
/// </summary>
public static class NexusSecretsServiceCollectionExtensions
{
    /// <summary>
    /// Binds the secrets under <paramref name="prefix"/> to
    /// <typeparamref name="TOptions"/> and registers
    /// <c>IOptions&lt;TOptions&gt;</c>, <c>IOptionsSnapshot&lt;TOptions&gt;</c>
    /// and <c>IOptionsMonitor&lt;TOptions&gt;</c>. The options re-bind
    /// automatically after every Nexus sync, so a rotated secret reaches
    /// <c>IOptionsMonitor&lt;TOptions&gt;.CurrentValue</c> without a restart.
    ///
    /// <para>
    /// <b>Why this exists instead of putting secrets in <c>IConfiguration</c>.</b>
    /// The obvious design - a configuration provider that serves secrets, the way
    /// the Azure Key Vault provider does - was rejected. .NET has no way to mark a
    /// configuration value as secret: once a value is in the configuration tree,
    /// the parameterless <c>IConfigurationRoot.GetDebugView()</c> prints it,
    /// <c>configuration.AsEnumerable()</c> walks it, and the developer exception
    /// page displays it. The <c>GetDebugView(Func&lt;ConfigurationDebugViewContext,
    /// string&gt;)</c> overload can mask by originating provider, but only if the
    /// caller opts in, and an SDK cannot force that. On that design, whether a
    /// secret leaks depends on the discipline of every piece of code that touches
    /// the configuration root.
    /// </para>
    /// <para>
    /// This method removes the exposure structurally rather than by convention:
    /// <c>IOptions&lt;T&gt;</c> does not require <c>IConfiguration</c>, so the
    /// value is delivered through an options factory and never enters the
    /// application's configuration tree at all. You still get constructor
    /// injection, strong typing and live reload - you just cannot accidentally
    /// dump it.
    /// </para>
    /// </summary>
    /// <typeparam name="TOptions">The POCO to bind to. Must have a public parameterless constructor.</typeparam>
    /// <param name="services">The service collection.</param>
    /// <param name="prefix">
    /// The secret-key prefix, without a trailing dot. Secrets named
    /// <c>{prefix}.{property}</c> are bound; a further dot creates a nested
    /// section, so <c>stripe.webhook.secret</c> under prefix <c>stripe</c> binds
    /// to <c>Webhook.Secret</c>. Matching is case-insensitive.
    /// </param>
    /// <example>
    /// <code>
    /// // Nexus secrets: "stripe.api_key", "stripe.webhook_secret"
    /// public sealed class StripeOptions
    /// {
    ///     public string ApiKey { get; set; } = "";
    ///     public string WebhookSecret { get; set; } = "";
    /// }
    ///
    /// builder.Services.AddWestyxNexus(o => { /* ... */ });
    /// builder.Services.AddWestyxNexusSecrets&lt;StripeOptions&gt;("stripe");
    ///
    /// // then inject IOptionsMonitor&lt;StripeOptions&gt; anywhere
    /// </code>
    /// </example>
    [RequiresUnreferencedCode("Binding secrets to TOptions uses reflection over its properties.")]
    [RequiresDynamicCode("Binding secrets to TOptions may require runtime code generation.")]
    public static IServiceCollection AddWestyxNexusSecrets<TOptions>(this IServiceCollection services, string prefix)
        where TOptions : class
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentException.ThrowIfNullOrWhiteSpace(prefix);

        services.AddOptions<TOptions>();
        services.TryAddSingleton<NexusSecretsChangeSignal>();

        services.AddSingleton<IConfigureOptions<TOptions>>(sp =>
            new NexusSecretsConfigureOptions<TOptions>(
                () => RequireClient<TOptions>(sp),
                sp.GetRequiredService<NexusSecretsChangeSignal>(),
                prefix.TrimEnd('.')));

        services.AddSingleton<IOptionsChangeTokenSource<TOptions>>(sp =>
            new NexusSecretsChangeTokenSource<TOptions>(sp.GetRequiredService<NexusSecretsChangeSignal>()));

        return services;
    }

    /// <summary>
    /// Resolves the client, or explains which call registers it.
    /// </summary>
    /// <remarks>
    /// The container's own message - "No service for type 'Westyx.Nexus.NexusClient'
    /// has been registered" - is true and unhelpful to someone who has a working
    /// client three lines above: <c>builder.Configuration.AddWestyx(config)</c>
    /// creates one but keeps it private to the configuration provider, which is
    /// exactly the case this message exists to name.
    /// </remarks>
    private static NexusClient RequireClient<TOptions>(IServiceProvider sp) where TOptions : class =>
        sp.GetService<NexusClient>()
        ?? throw new InvalidOperationException(
            $"AddWestyxNexusSecrets<{typeof(TOptions).Name}>() needs a NexusClient in the container, and none is registered. " +
            "Call builder.AddWestyxNexus(config) to wire the configuration source and the container over one client, " +
            "or services.AddWestyxNexus(...) if you do not need Nexus configs in IConfiguration. " +
            "builder.Configuration.AddWestyx(config) on its own does not register the client - it keeps its own.");
}
