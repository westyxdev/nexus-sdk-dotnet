using System.Runtime.Serialization;
using System.Text.Json.Serialization;
namespace Westyx.Nexus;

/// <summary>
/// Context handed to an <see cref="IWifCredentialSource"/> on every credential
/// request.
/// </summary>
/// <remarks>
/// <see cref="ServerId"/> is supplied by the SDK rather than restated by the
/// caller: binding a signed request to this exact host is what makes a captured
/// request valid for one service only, and that guarantee must not depend on the
/// caller remembering to pass the right value.
/// </remarks>
public sealed class WifCredentialRequest
{
    /// <summary>The client's configured base URL.</summary>
    public required Uri BaseUrl { get; init; }

    /// <summary>
    /// The value to bind a signed request to - the base URL's authority, so it
    /// carries a non-default port. Sign it into <c>X-Nexus-Server-ID</c>; Nexus
    /// verifies it against the <c>Host</c> the exchange request arrived on, which
    /// is the same value.
    /// </summary>
    public required string ServerId { get; init; }

    /// <summary>The configured audience, when one was set.</summary>
    public string? Audience { get; init; }
}

/// <summary>
/// Supplies a workload credential the SDK exchanges for a Nexus session.
/// Register one with <c>WifConfig.CredentialSource</c>, or - on the
/// dependency-injection path - as <c>services.AddSingleton&lt;IWifCredentialSource, T&gt;()</c>.
/// </summary>
public interface IWifCredentialSource
{
    /// <summary>
    /// The name this source reports in the SDK's logs and in the <c>wif.provider</c>
    /// span attribute. Diagnostics only - it never reaches the wire, which carries
    /// the name the credential itself declares. Defaults to <c>custom</c>.
    /// </summary>
    string Name => "custom";

    /// <summary>Produces a credential. Called once per session refresh; never cache the result.</summary>
    /// <param name="request">The request context, including the server-id a signed credential must bind to.</param>
    /// <param name="cancellationToken">Cancels the credential acquisition.</param>
    ValueTask<WifCredential> GetCredentialAsync(WifCredentialRequest request, CancellationToken cancellationToken);
}

/// <summary>
/// A workload credential in one of the forms the Nexus token-exchange endpoint
/// accepts. The hierarchy is closed - the constructor is private and only the
/// nested cases derive from it - so the wire contract stays owned by the SDK.
/// </summary>
public abstract class WifCredential
{
    private WifCredential() { }

    /// <summary>A bearer OIDC token, exchanged as <c>{"oidc_token": ...}</c>.</summary>
    /// <param name="token">The OIDC token.</param>
    public static WifCredential FromOidcToken(string token) => new OidcTokenCredential(token);

    /// <summary>
    /// A request signed by the workload but never sent, which Nexus replays to
    /// prove the caller's identity - the <c>aws_iam</c> shape.
    /// </summary>
    /// <param name="provider">The wire provider name, e.g. <c>aws_iam</c>.</param>
    /// <param name="headers">The signed headers, including the binding header.</param>
    /// <param name="body">The signed request body.</param>
    public static WifCredential FromSignedRequest(
        string provider, IReadOnlyDictionary<string, string> headers, string body)
        => new SignedRequestCredential(provider, headers, body);

    /// <summary>A bearer OIDC token.</summary>
    public sealed class OidcTokenCredential : WifCredential
    {
        internal OidcTokenCredential(string token)
            => Token = string.IsNullOrWhiteSpace(token)
                ? throw new ArgumentException("The OIDC token is empty.", nameof(token))
                : token;

        /// <summary>The token, as supplied.</summary>
        [JsonIgnore]
        [IgnoreDataMember]
        public string Token { get; }

        /// <summary>Never the token.</summary>
        public override string ToString() => "OidcTokenCredential(redacted)";
    }

    /// <summary>A signed-but-unsent request that Nexus replays.</summary>
    public sealed class SignedRequestCredential : WifCredential
    {
        internal SignedRequestCredential(
            string provider, IReadOnlyDictionary<string, string> headers, string body)
        {
            ArgumentException.ThrowIfNullOrWhiteSpace(provider);
            ArgumentNullException.ThrowIfNull(headers);
            ArgumentException.ThrowIfNullOrWhiteSpace(body);
            Provider = provider;
            Headers  = headers;
            Body     = body;
        }

        /// <summary>The wire provider name this signed request represents.</summary>
        public string Provider { get; }

        /// <summary>The signed headers.</summary>
        [JsonIgnore]
        [IgnoreDataMember]
        public IReadOnlyDictionary<string, string> Headers { get; }

        /// <summary>The signed body.</summary>
        [JsonIgnore]
        [IgnoreDataMember]
        public string Body { get; }

        /// <summary>The provider only; never a header or the body.</summary>
        public override string ToString() => $"SignedRequestCredential({Provider}, redacted)";
    }
}

/// <summary>Adapters for the common credential-source shapes.</summary>
public static class WifCredentialSource
{
    /// <summary>Wraps a token producer that does not need the request context.</summary>
    /// <param name="tokenSource">Produces the OIDC token.</param>
    public static IWifCredentialSource FromOidcToken(Func<CancellationToken, Task<string>> tokenSource)
    {
        ArgumentNullException.ThrowIfNull(tokenSource);
        return new OidcDelegateSource((_, ct) => tokenSource(ct));
    }

    /// <summary>Wraps a token producer that needs the request context.</summary>
    /// <param name="tokenSource">Produces the OIDC token from the request context.</param>
    public static IWifCredentialSource FromOidcToken(
        Func<WifCredentialRequest, CancellationToken, Task<string>> tokenSource)
    {
        ArgumentNullException.ThrowIfNull(tokenSource);
        return new OidcDelegateSource(tokenSource);
    }

    private sealed class OidcDelegateSource : IWifCredentialSource
    {
        private readonly Func<WifCredentialRequest, CancellationToken, Task<string>> _inner;

        internal OidcDelegateSource(Func<WifCredentialRequest, CancellationToken, Task<string>> inner)
            => _inner = inner;

        public async ValueTask<WifCredential> GetCredentialAsync(
            WifCredentialRequest request, CancellationToken cancellationToken)
        {
            var token = (await _inner(request, cancellationToken).ConfigureAwait(false))?.Trim();
            if (string.IsNullOrEmpty(token))
                throw new NexusWifNotConfiguredException("The WIF credential source returned an empty token.");
            return WifCredential.FromOidcToken(token);
        }
    }
}
