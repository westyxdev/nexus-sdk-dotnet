using System.Net.Http.Headers;
using System.Text.Json.Serialization;

namespace Westyx.Nexus;

/// <summary>
/// Configures Workload Identity Federation. When <see cref="Enabled"/> is true the
/// SDK obtains a workload credential from the running environment, exchanges it at
/// <c>POST /v1/auth/token-exchange</c> for a Nexus session JWT, and uses that JWT
/// as the bearer credential on subsequent API calls.
///
/// <para>
/// When <see cref="NexusConfig.Wif"/> is null or <see cref="Enabled"/> is false the
/// SDK authenticates with the static API key (<c>X-Nexus-API-Key</c>).
/// </para>
///
/// <para>
/// <see cref="Provider"/> selects the credential source; <see cref="WifProvider.Auto"/>
/// - the default - probes the environment in order: AWS IRSA file, Azure federated
/// file, kubernetes, GCP, Azure IMDS, and finally <see cref="WifProvider.Developer"/>,
/// so a real cloud identity always wins where one exists.
/// </para>
///
/// <para>
/// Set <see cref="CredentialSource"/> to supply a credential the SDK does not
/// natively produce. Unlike a token-returning delegate it can express a signed,
/// server-bound request as well as a bearer token; the <c>aws_iam</c> source in
/// <c>WestyxNexus.Wif.Aws</c> is one, and it is set here.
/// </para>
/// </summary>
public sealed class WifConfig
{
    private readonly WifProvider _provider;

    /// <summary>
    /// Master switch. The default (false) means WIF is not used and the SDK
    /// authenticates with the static API key.
    /// </summary>
    public bool Enabled { get; init; }

    /// <summary>
    /// Selected workload-identity provider. Defaults to <see cref="WifProvider.Auto"/>.
    /// </summary>
    /// <exception cref="ArgumentOutOfRangeException">
    /// The value is not a declared member. A C# enum is not closed at runtime - a
    /// cast or a parse can produce an undefined value - so the set is closed here.
    /// </exception>
    public WifProvider Provider
    {
        get => _provider;
        init
        {
            if (!Enum.IsDefined(value))
                throw new ArgumentOutOfRangeException(
                    nameof(value), value,
                    $"Unknown WIF provider. Valid values: {WifProviderWire.ValidValues}.");
            _provider = value;
        }
    }

    /// <summary>
    /// Supplies the workload credential yourself, bypassing provider selection -
    /// so it wins over <see cref="Provider"/>. Called once per session refresh.
    /// </summary>
    public IWifCredentialSource? CredentialSource { get; init; }

    /// <summary>
    /// Audience requested from the workload-identity provider. Used by the GCP
    /// metadata endpoint (defaults to <c>"westyx-nexus"</c> there). For Azure IMDS
    /// and AKS Workload Identity Entra ID exchange (<c>$AZURE_FEDERATED_TOKEN_FILE</c>
    /// with <c>AZURE_CLIENT_ID</c>, <c>AZURE_TENANT_ID</c>, and <c>AZURE_AUTHORITY_HOST</c>)
    /// set this to your app registration's Application ID URI (<c>api://&lt;client-id&gt;</c>).
    /// Kubernetes and AWS projected tokens carry the audience configured in the pod spec;
    /// this field is informational there.
    /// </summary>
    public string? Audience { get; init; }
}

/// <summary>Internal - request body for /v1/auth/token-exchange.</summary>
internal sealed class TokenExchangeRequest
{
    [JsonPropertyName("oidc_token")]
    public string OidcToken { get; init; } = string.Empty;
}

/// <summary>Internal - response body from /v1/auth/token-exchange.</summary>
internal sealed class TokenExchangeResponse
{
    [JsonPropertyName("session_token")]
    public string SessionToken { get; init; } = string.Empty;

    [JsonPropertyName("token_type")]
    public string TokenType { get; init; } = "Bearer";

    [JsonPropertyName("expires_in")]
    public int ExpiresIn { get; init; }

    [JsonPropertyName("service_kind")]
    public string ServiceKind { get; init; } = string.Empty;

    [JsonPropertyName("wif_provider")]
    public string WifProvider { get; init; } = string.Empty;
}

/// <summary>Internal - the most recently exchanged Nexus session JWT plus its metadata.</summary>
internal sealed class Session
{
    public required string Token { get; init; }
    public required DateTimeOffset Expires { get; init; }
    public required string ServiceKind { get; init; }
    public required string WifProvider { get; init; }

    // The instant is passed in rather than read here: this type is reached from both
    // the client and the credential sources, and all of them must agree on "now".
    public bool ExpiringSoon(DateTimeOffset now, TimeSpan window) => now + window >= Expires;

    /// <summary>True once the session token itself is past its expiry - it must not be sent any more.</summary>
    public bool IsExpiredAt(DateTimeOffset now) => now >= Expires;

    public AuthenticationHeaderValue ToBearerHeader()
    {
        ArgumentNullException.ThrowIfNull(Token);
        return new AuthenticationHeaderValue("Bearer", Token);
    }
}
