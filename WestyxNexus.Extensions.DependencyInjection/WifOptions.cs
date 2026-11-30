namespace Westyx.Nexus.DependencyInjection;

/// <summary>
/// Mutable, configuration-bindable Workload Identity Federation options.
/// </summary>
/// <remarks>
/// <see cref="Provider"/> is a <see cref="string"/> and not the
/// <see cref="WifProvider"/> enum, deliberately. Binding a string to an enum
/// property is unsafe in .NET: <c>"999"</c> and <c>"Aws,Gcp"</c> bind silently to
/// undefined values, the wire spelling <c>aws_iam</c> does not bind at all, and a
/// <c>[TypeConverter]</c> that would repair the last case makes the reflection
/// binder and the source-generated binder disagree - so the same appsettings.json
/// would mean different things under <c>dotnet run</c> and under a published
/// AOT/trimmed binary. The string is parsed here, in SDK-owned code, where the
/// result is the same either way.
/// <para>
/// <see cref="WifConfig.CredentialSource"/> is also absent, for the same reason
/// <see cref="NexusConfig.LoggerFactory"/> is absent from <see cref="NexusOptions"/>:
/// an <c>IWifCredentialSource</c> cannot come from configuration. Register it with
/// <c>services.AddSingleton&lt;IWifCredentialSource, MySource&gt;()</c> instead.
/// </para>
/// </remarks>
public sealed class WifOptions
{
    /// <summary>Master switch.</summary>
    public bool Enabled { get; set; }

    /// <summary>
    /// Provider name: <c>auto</c> (default), <c>kubernetes</c>, <c>aws</c>,
    /// <c>gcp</c>, <c>azure</c> or <c>developer</c>. The C# member spelling
    /// (<c>Kubernetes</c>) is accepted too. Case-insensitive. Null or empty means
    /// <c>auto</c>.
    /// </summary>
    public string? Provider { get; set; }

    /// <summary>Audience requested from the provider. Required on the Azure IMDS path.</summary>
    public string? Audience { get; set; }

    // Two analysers, one disposition: the .NET rule and SonarQube's own both object
    // to a paramName that is not a parameter, and a suppression names exactly one.
    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Usage", "CA2208:Instantiate argument exceptions correctly",
        Justification = "The paramName is the configuration path the value came from, not a C# " +
                        "parameter. A developer reading the failure is looking at appsettings.json, " +
                        "where 'Nexus:Wif:Provider' is the thing they can fix; the name of the " +
                        "delegate parameter this arrived through would tell them nothing.")]
    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Major Code Smell", "S3928:Parameter names used into ArgumentException constructors should match an existing one",
        Justification = "Same reason as the CA2208 suppression above: the name is a configuration path.")]
    internal WifConfig ToConfig(IWifCredentialSource? fromContainer)
    {
        var provider = WifProvider.Auto;
        if (!string.IsNullOrWhiteSpace(Provider) && !WifProviderWire.TryParse(Provider, out provider))
            throw new ArgumentException(
                UnknownProviderMessage(Provider),
                $"{nameof(NexusOptions)}.{nameof(NexusOptions.Wif)}.{nameof(Provider)}");

        return new WifConfig
        {
            Enabled          = Enabled,
            Provider         = provider,
            Audience         = Audience,
            CredentialSource = fromContainer,
        };
    }

    // aws_iam is a credential source rather than a provider name, so a configuration
    // that still selects it gets the one sentence that resolves it instead of a
    // valid-values list it would search in vain.
    private static string UnknownProviderMessage(string configured)
        => configured.Trim() is var trimmed &&
           (trimmed.Equals("aws_iam", StringComparison.OrdinalIgnoreCase) ||
            trimmed.Equals("awsiam", StringComparison.OrdinalIgnoreCase))
            ? $"'{configured}' is not a WIF provider name. aws_iam is a credential source: add the " +
              "WestyxNexus.Wif.Aws package and call services.AddWestyxNexusAwsIam(region), which also " +
              $"takes the region. Valid provider values: {WifProviderWire.ValidValues}."
            : $"'{configured}' is not a known WIF provider. Valid values: {WifProviderWire.ValidValues}.";

    internal static WifOptions FromConfig(WifConfig cfg)
        => new()
        {
            Enabled          = cfg.Enabled,
            Provider         = WifProviderWire.ToWire(cfg.Provider),
            Audience         = cfg.Audience,
        };
}
