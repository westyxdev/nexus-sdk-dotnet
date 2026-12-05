using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Westyx.Nexus;

/// <summary>
/// What provider selection produced. Exactly one of <see cref="ExchangePayload"/>
/// and <see cref="DirectSession"/> is non-null when <see cref="Active"/>.
/// </summary>
internal sealed record WifResolution(
    string Provider,
    Func<CancellationToken, Task<byte[]>>? ExchangePayload,
    Func<CancellationToken, Task<Session>>? DirectSession)
{
    internal static readonly WifResolution None = new(string.Empty, null, null);

    internal bool Active => ExchangePayload is not null || DirectSession is not null;
}

/// <summary>
/// Resolves a <see cref="WifConfig"/> to a <see cref="WifResolution"/>. Called once
/// at construction; the producer it carries runs once per session refresh.
/// </summary>
internal static class WifTokenSources
{
    internal const string K8sTokenPath             = "/var/run/secrets/kubernetes.io/serviceaccount/token";
    internal const string AwsTokenEnv              = "AWS_WEB_IDENTITY_TOKEN_FILE";
    internal const string AzureFederatedTokenEnv   = "AZURE_FEDERATED_TOKEN_FILE";
    internal const string AzureClientIdEnv         = "AZURE_CLIENT_ID";
    internal const string AzureTenantIdEnv         = "AZURE_TENANT_ID";
    internal const string AzureAuthorityHostEnv    = "AZURE_AUTHORITY_HOST";
    internal const string EntraClientAssertionType = "urn:ietf:params:oauth:client-assertion-type:jwt-bearer";
    internal const string DefaultAudience          = "westyx-nexus";

    private static readonly TimeSpan EntraTokenTimeout = TimeSpan.FromSeconds(10);

    // Plain HTTP on a fixed link-local address is what both platforms define; there
    // is no TLS endpoint and no configuration. MetadataClient is what makes that
    // safe - see its redirect and proxy settings.
    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Major Code Smell", "S1075:URIs should not be hardcoded",
        Justification = "A cloud metadata endpoint is a fixed link-local address defined by the platform.")]
    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Minor Code Smell", "S5332:Using clear-text protocols is security-sensitive",
        Justification = "Link-local metadata services are HTTP-only by specification; there is no https endpoint.")]
    private static class MetadataEndpoints
    {
        internal const string GcpIdentity   = "http://metadata.google.internal/computeMetadata/v1/instance/service-accounts/default/identity";
        internal const string AzureIdentity = "http://169.254.169.254/metadata/identity/oauth2/token";
        internal const string GcpProbe      = "http://metadata.google.internal/computeMetadata/v1/";
        internal const string AzureProbe    = "http://169.254.169.254/metadata/instance?api-version=2018-02-01";
    }

    // Internal so the ordering tests can answer for one probe and not the other.
    internal const string GcpProbeUrl   = MetadataEndpoints.GcpProbe;
    internal const string AzureProbeUrl = MetadataEndpoints.AzureProbe;

    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(1);

    /// <summary>
    /// Overridable so auto-detection is deterministic in tests: with the live probes
    /// in the chain, an ordering assertion depends on whether the test host can reach
    /// a metadata server.
    /// </summary>
    internal delegate Task<bool> MetadataProbe(string url, string headerName, string headerValue);

    /// <summary>
    /// Never follows redirects and never uses the proxy: the endpoint is link-local,
    /// so either would divert a credential-bearing request off-host.
    /// </summary>
    internal static readonly HttpClient MetadataClient = new(new SocketsHttpHandler
    {
        AllowAutoRedirect        = false,
        UseProxy                 = false,
        UseCookies               = false,
        ConnectTimeout           = TimeSpan.FromSeconds(2),
        // Process-lifetime client: recycle pooled connections like the SDK's own clients.
        PooledConnectionLifetime = TimeSpan.FromMinutes(2),
    })
    {
        Timeout = TimeSpan.FromSeconds(2),
    };

    /// <summary>
    /// Process-lifetime client for Entra ID <c>client_assertion</c> exchanges. Refuses
    /// redirects so the projected JWT is never forwarded to another host, keeps no
    /// cookies, and bounds every request to <see cref="EntraTokenTimeout"/>.
    /// </summary>
    internal static readonly HttpClient EntraTokenClient = CreateEntraTokenClient();

    internal static HttpClient CreateEntraTokenClient(TimeSpan? timeout = null)
    {
        var effectiveTimeout = timeout ?? EntraTokenTimeout;
        return new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect        = false,
            UseCookies               = false,
            ConnectTimeout           = effectiveTimeout,
            PooledConnectionLifetime = TimeSpan.FromMinutes(2),
        })
        {
            Timeout = effectiveTimeout,
        };
    }

    /// <summary>
    /// Returns <see cref="WifResolution.None"/> when WIF is not enabled, and throws
    /// <see cref="NexusWifNotConfiguredException"/> when auto-detection finds no
    /// usable provider. The last four parameters are test seams; null takes the real
    /// path in each case.
    /// </summary>
    public static async Task<WifResolution> ResolveAsync(
        WifConfig? cfg, Uri baseUri, ILogger? log = null, string? developerDirectory = null,
        string? kubernetesTokenPath = null, MetadataProbe? metadataProbe = null,
        TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(baseUri);
        if (cfg is null || !cfg.Enabled)
            return WifResolution.None;

        var serverId     = ServerIdOf(baseUri);
        var developerDir = developerDirectory ?? WifDeveloper.DefaultDirectory();
        var k8sPath      = kubernetesTokenPath ?? K8sTokenPath;
        var probe        = metadataProbe ?? ProbeAsync;
        var time         = timeProvider ?? TimeProvider.System;

        var request = new WifCredentialRequest
        {
            BaseUrl  = baseUri,
            ServerId = serverId,
            Audience = cfg.Audience,
        };

        var source = cfg.CredentialSource;
        if (source is not null)
        {
            // Names itself for the logs and the wif.provider span attribute only; the
            // wire name still comes from the credential it returns.
            var name = source.Name;
            return new WifResolution(
                string.IsNullOrWhiteSpace(name) ? "custom" : name.Trim(),
                CredentialPayload(source, request), null);
        }

        var audience = string.IsNullOrEmpty(cfg.Audience) ? DefaultAudience : cfg.Audience;

        return cfg.Provider switch
        {
            WifProvider.Kubernetes => new WifResolution("kubernetes", OidcPayload(Kubernetes(k8sPath)), null),
            WifProvider.Aws        => new WifResolution("aws",   OidcPayload(Aws()),            null),
            WifProvider.Gcp        => new WifResolution("gcp",   OidcPayload(Gcp(audience)),    null),
            WifProvider.Azure      => new WifResolution("azure", OidcPayload(AzureSource(cfg)), null),
            WifProvider.Developer  => new WifResolution("developer", null,
                WifDeveloper.RequireSessionSource(baseUri, developerDir, log, time)),
            WifProvider.Auto       => await DetectAsync(
                new Detection(cfg, baseUri, audience, developerDir, k8sPath, probe, time, log)).ConfigureAwait(false),
            // Unreachable - WifConfig.Provider validates on init - and still an error
            // rather than a silent default.
            _ => throw new NexusWifNotConfiguredException(
                     $"Unknown WIF provider. Valid values: {WifProviderWire.ValidValues}."),
        };
    }

    /// <summary>
    /// The value signed into <c>X-Nexus-Server-ID</c> and sent as <c>Host</c>. One
    /// expression for both: the backend validates the signature against the request's
    /// own <c>Host</c>, so a disagreement is a 401 that names nothing.
    /// </summary>
    /// <remarks>
    /// <see cref="Uri.Authority"/> keeps a non-default port, normalises an explicit
    /// <c>:443</c>/<c>:80</c> away at parse time and never carries userinfo. That is
    /// a .NET answer - a URL type that keeps an explicit default port would need a
    /// different expression.
    /// </remarks>
    internal static string ServerIdOf(Uri baseUri) => baseUri.Authority;

    internal static Func<CancellationToken, Task<byte[]>> CredentialPayload(
        IWifCredentialSource source, WifCredentialRequest request) => async (ct) =>
    {
        var credential = await source.GetCredentialAsync(request, ct).ConfigureAwait(false)
            ?? throw new NexusWifNotConfiguredException("The WIF credential source returned null.");
        return Serialize(credential);
    };

    /// <summary>The single site that turns a credential into the exchange wire body.</summary>
    internal static byte[] Serialize(WifCredential credential) => credential switch
    {
        WifCredential.OidcTokenCredential oidc =>
            SerializeOidc(oidc.Token),
        WifCredential.SignedRequestCredential signed =>
            JsonSerializer.SerializeToUtf8Bytes(
                new AwsIamExchangeRequest
                {
                    Provider      = signed.Provider,
                    AwsStsRequest = new AwsStsRequest { Headers = signed.Headers, Body = signed.Body },
                },
                NexusJsonContext.Default.AwsIamExchangeRequest),
        // Unreachable - the hierarchy is closed.
        _ => throw new NexusWifNotConfiguredException("Unsupported WIF credential kind."),
    };

    /// <summary>
    /// Wraps a token in the <c>{"oidc_token": ...}</c> exchange body. Trimmed: a
    /// file-projected token routinely carries a trailing newline that corrupts the JWT.
    /// </summary>
    private static byte[] SerializeOidc(string? token)
    {
        var trimmed = token?.Trim();
        if (string.IsNullOrEmpty(trimmed))
            throw new NexusWifNotConfiguredException("The WIF token source returned an empty token.");
        return JsonSerializer.SerializeToUtf8Bytes(
            new TokenExchangeRequest { OidcToken = trimmed }, NexusJsonContext.Default.TokenExchangeRequest);
    }

    internal static Func<CancellationToken, Task<byte[]>> OidcPayload(
        Func<CancellationToken, Task<string>> tokenSource) => async (ct) =>
        SerializeOidc(await tokenSource(ct).ConfigureAwait(false));

    private sealed record Detection(
        WifConfig Cfg,
        Uri BaseUri,
        string Audience,
        string DeveloperDirectory,
        string KubernetesTokenPath,
        MetadataProbe Probe,
        TimeProvider Time,
        ILogger? Log)
    {
        public HttpClient? EntraClient { get; init; }
        public bool AllowLoopbackEntraHttp { get; init; }
    }

    internal static Task<WifResolution> ResolveAutoForTestsAsync(
        WifConfig cfg,
        Uri baseUri,
        string kubernetesTokenPath,
        HttpClient? entraClient = null,
        bool allowLoopbackEntraHttp = false)
    {
        var audience = string.IsNullOrEmpty(cfg.Audience) ? DefaultAudience : cfg.Audience;
        return DetectAsync(new Detection(
            cfg, baseUri, audience, string.Empty, kubernetesTokenPath,
            (_, _, _) => Task.FromResult(false), TimeProvider.System, null)
        {
            EntraClient = entraClient,
            AllowLoopbackEntraHttp = allowLoopbackEntraHttp,
        });
    }

    /// <summary>
    /// Picks the first provider whose credential material is actually present, in the
    /// order below. aws_iam is deliberately not among them: resolvable AWS credentials
    /// alone (a laptop with ~/.aws/credentials) are too weak a signal, so it has to be
    /// selected explicitly through <c>WestyxNexus.Wif.Aws</c>.
    /// </summary>
    private static async Task<WifResolution> DetectAsync(Detection d)
    {
        var (cfg, baseUri, audience, developerDirectory, kubernetesTokenPath, probe, time, log) = d;

        if (File.Exists(kubernetesTokenPath))
            return new WifResolution("kubernetes", OidcPayload(Kubernetes(kubernetesTokenPath)), null);

        var awsPath = Environment.GetEnvironmentVariable(AwsTokenEnv);
        if (!string.IsNullOrEmpty(awsPath) && File.Exists(awsPath))
            return new WifResolution("aws", OidcPayload(Aws()), null);

        // Before the two network probes: a file check is free, a live probe costs up
        // to a second.
        var azurePath = Environment.GetEnvironmentVariable(AzureFederatedTokenEnv);
        if (!string.IsNullOrEmpty(azurePath) && File.Exists(azurePath))
            return new WifResolution("azure", OidcPayload(AzureSource(cfg, d.EntraClient, d.AllowLoopbackEntraHttp)), null);

        if (await probe(GcpProbeUrl, "Metadata-Flavor", "Google").ConfigureAwait(false))
            return new WifResolution("gcp", OidcPayload(Gcp(audience)), null);

        if (await probe(AzureProbeUrl, "Metadata", "true").ConfigureAwait(false))
            return new WifResolution("azure", OidcPayload(AzureSource(cfg, d.EntraClient, d.AllowLoopbackEntraHttp)), null);

        // Always last: on a cloud host the cloud identity must win, and a stale laptop
        // credential must never shadow it.
        if (WifDeveloper.TrySessionSource(baseUri, developerDirectory, log, time, out var developer))
            return new WifResolution("developer", null, developer);

        throw new NexusWifNotConfiguredException(
            "Workload identity federation auto-detect found no matching provider " +
            "(checked: kubernetes service-account file, AWS_WEB_IDENTITY_TOKEN_FILE file, " +
            "AZURE_FEDERATED_TOKEN_FILE file, GCP metadata.google.internal probe, " +
            $"Azure 169.254.169.254 IMDS probe, {WifDeveloper.TokenEnv} and " +
            $"{WifDeveloper.CredentialsPath(developerDirectory)}). " +
            "Set WifConfig.Provider, supply WifConfig.CredentialSource, or run 'westyx dev setup' " +
            "for local development.");
    }

    /// <summary>
    /// Picks the Azure credential path:
    /// <list type="bullet">
    /// <item>AKS Workload Identity (<c>$AZURE_FEDERATED_TOKEN_FILE</c>) with an Entra ID
    /// <c>api://&lt;client-id&gt;</c> audience: exchange the projected federated JWT at
    /// Entra ID's v2.0 token endpoint for a genuine Entra ID v2.0 access token.</item>
    /// <item>AKS Workload Identity without an <c>api://</c> audience: send the projected
    /// federated JWT directly (backward-compatible path for a Nexus kubernetes trust policy).</item>
    /// <item>Otherwise: fetch a managed-identity token from Azure IMDS (requires an
    /// explicit <c>api://&lt;client-id&gt;</c> audience).</item>
    /// </list>
    /// </summary>
    internal static Func<CancellationToken, Task<string>> AzureSource(
        WifConfig cfg,
        HttpClient? entraClient = null,
        bool allowLoopbackHttp = false)
    {
        var path = Environment.GetEnvironmentVariable(AzureFederatedTokenEnv);
        if (!string.IsNullOrEmpty(path) && File.Exists(path))
        {
            var configuredAudience = cfg.Audience;
            if (configuredAudience is not null
                && configuredAudience.Trim().StartsWith(AppIdUriPrefix, StringComparison.Ordinal))
            {
                if (!IsValidAzureApiAudience(configuredAudience))
                    throw new NexusWifNotConfiguredException(
                        "The AKS Entra ID path requires WifConfig.Audience set to your app registration's " +
                        "Application ID URI (api://<client-id>) with no whitespace, query string, or fragment.");

                var clientId = ValidateAzureClientId(Environment.GetEnvironmentVariable(AzureClientIdEnv));
                var tenantId = ValidateAzureTenantId(Environment.GetEnvironmentVariable(AzureTenantIdEnv));
                var authorityHost = ValidateAzureAuthorityHost(
                    Environment.GetEnvironmentVariable(AzureAuthorityHostEnv), allowLoopbackHttp);

                return AzureEntraTokenSource(
                    entraClient ?? EntraTokenClient, authorityHost, tenantId, clientId, configuredAudience);
            }

            return AzureFederated();
        }

        var audience = cfg.Audience;
        if (string.IsNullOrEmpty(audience) || audience == DefaultAudience)
            throw new NexusWifNotConfiguredException(
                "The Azure IMDS path requires WifConfig.Audience set to your app registration's " +
                "Application ID URI (api://<client-id>); the generic default " +
                $"\"{DefaultAudience}\" is not a valid Azure resource.");

        // Not trimmed: a stray space is a misconfiguration to report, not to repair.
        if (!IsValidAzureApiAudience(audience))
            throw new NexusWifNotConfiguredException(
                "WifConfig.Audience for the Azure IMDS path must be an Application ID URI of the form " +
                "api://<client-id> with no whitespace; a broad resource such as https://management.azure.com is refused.");

        return AzureImds(audience);
    }

    private const string AppIdUriPrefix = "api://";

    internal static bool IsValidAzureApiAudience(string? audience)
    {
        if (string.IsNullOrEmpty(audience) || !audience.StartsWith(AppIdUriPrefix, StringComparison.Ordinal))
            return false;

        foreach (var ch in audience)
        {
            if (char.IsWhiteSpace(ch) || ch < 0x21 || ch > 0x7e || ch is '?' or '#')
                return false;
        }

        var id = audience[AppIdUriPrefix.Length..].TrimEnd('/');
        return id.Length > 0;
    }

    internal static string ValidateAzureClientId(string? raw)
    {
        var clientId = raw?.Trim();
        if (string.IsNullOrEmpty(clientId))
            throw new NexusWifNotConfiguredException($"{AzureClientIdEnv} is not set.");

        if (clientId.Length > 255)
            throw new NexusWifNotConfiguredException($"Invalid {AzureClientIdEnv}.");

        foreach (var ch in clientId)
        {
            if (ch < 0x21 || ch > 0x7e)
                throw new NexusWifNotConfiguredException($"Invalid {AzureClientIdEnv}.");
        }

        return clientId;
    }

    internal static string ValidateAzureTenantId(string? raw)
    {
        var tenantId = raw?.Trim();
        if (string.IsNullOrEmpty(tenantId))
            throw new NexusWifNotConfiguredException($"{AzureTenantIdEnv} is not set.");

        if (tenantId.Length > 255
            || tenantId[0] == '.'
            || tenantId[^1] == '.'
            || tenantId.Contains("..", StringComparison.Ordinal))
        {
            throw new NexusWifNotConfiguredException($"Invalid {AzureTenantIdEnv}.");
        }

        foreach (var ch in tenantId)
        {
            var isValid = ch is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '-' or '.';
            if (!isValid)
                throw new NexusWifNotConfiguredException($"Invalid {AzureTenantIdEnv}.");
        }

        return tenantId;
    }

    internal static string ValidateAzureAuthorityHost(string? raw, bool allowLoopbackHttp)
    {
        var trimmed = raw?.Trim();
        if (string.IsNullOrEmpty(trimmed))
            throw new NexusWifNotConfiguredException($"{AzureAuthorityHostEnv} is not set.");

        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out var uri))
            throw new NexusWifNotConfiguredException($"Invalid {AzureAuthorityHostEnv}: it does not parse as a URL.");

        if (!string.IsNullOrEmpty(uri.UserInfo) || trimmed.Contains('@', StringComparison.Ordinal))
            throw new NexusWifNotConfiguredException($"Invalid {AzureAuthorityHostEnv}: credentials in the URL are not allowed.");

        if (!string.IsNullOrEmpty(uri.Query) || trimmed.Contains('?', StringComparison.Ordinal))
            throw new NexusWifNotConfiguredException($"Invalid {AzureAuthorityHostEnv}: a query string is not allowed.");

        if (!string.IsNullOrEmpty(uri.Fragment) || trimmed.Contains('#', StringComparison.Ordinal))
            throw new NexusWifNotConfiguredException($"Invalid {AzureAuthorityHostEnv}: a fragment is not allowed.");

        if (string.IsNullOrEmpty(uri.Host))
            throw new NexusWifNotConfiguredException($"Invalid {AzureAuthorityHostEnv}: missing host.");

        if (uri.AbsolutePath is not "" and not "/")
            throw new NexusWifNotConfiguredException($"Invalid {AzureAuthorityHostEnv}: a path is not allowed.");

        var scheme = uri.Scheme.ToLowerInvariant();
        var allowed = scheme == Uri.UriSchemeHttps
            || (scheme == Uri.UriSchemeHttp && allowLoopbackHttp && uri.IsLoopback);
        if (!allowed)
            throw new NexusWifNotConfiguredException($"{AzureAuthorityHostEnv} must use https.");

        return uri.GetLeftPart(UriPartial.Authority);
    }

    internal static string ValidateOidcToken(string? raw)
    {
        var token = raw?.Trim();
        if (string.IsNullOrEmpty(token))
            throw new NexusWifNotConfiguredException("The OIDC token is empty.");

        foreach (var ch in token)
        {
            if (ch < 0x21 || ch > 0x7e)
                throw new NexusWifNotConfiguredException(
                    "The OIDC token contains whitespace, a control character or non-ASCII.");
        }

        return token;
    }

    /// <summary>
    /// Exchanges the AKS Workload Identity projected JWT from
    /// <c>$AZURE_FEDERATED_TOKEN_FILE</c> at Entra ID's v2.0 token endpoint for a
    /// genuine Entra ID v2.0 access token scoped to <c>&lt;audience&gt;/.default</c>.
    /// </summary>
    internal static Func<CancellationToken, Task<string>> AzureEntraTokenSource(
        HttpClient httpClient,
        string authorityHost,
        string tenantId,
        string clientId,
        string audience)
    {
        var endpoint = new Uri($"{authorityHost}/{tenantId}/oauth2/v2.0/token", UriKind.Absolute);
        var scope = $"{audience.TrimEnd('/')}/.default";
        var readFederated = AzureFederated();

        return async (ct) =>
        {
            var rawAssertion = await readFederated(ct).ConfigureAwait(false);
            var assertion = ValidateOidcToken(rawAssertion);

            using var content = new FormUrlEncodedContent(
            [
                new KeyValuePair<string, string>("grant_type", "client_credentials"),
                new KeyValuePair<string, string>("client_id", clientId),
                new KeyValuePair<string, string>("client_assertion_type", EntraClientAssertionType),
                new KeyValuePair<string, string>("client_assertion", assertion),
                new KeyValuePair<string, string>("scope", scope),
            ]);
            using var req = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = content };
            req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));

            try
            {
                using var resp = await httpClient
                    .SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct)
                    .ConfigureAwait(false);
                if (resp.StatusCode != HttpStatusCode.OK)
                {
                    throw new NexusWifTokenExchangeFailedException(
                        $"Azure Entra ID token endpoint returned {(int)resp.StatusCode}.");
                }

                var raw = await BoundedContentReader
                    .ReadBoundedAsync(resp.Content, BoundedContentReader.MaxMetadataBytes, ct)
                    .ConfigureAwait(false);

                var body = JsonSerializer.Deserialize(raw, NexusJsonContext.Default.AzureImdsResponse);
                if (body is null || string.IsNullOrEmpty(body.AccessToken))
                    throw new NexusWifTokenExchangeFailedException("Azure Entra ID returned an empty access_token.");

                return body.AccessToken.Trim();
            }
            catch (NexusException)
            {
                throw;
            }
            catch (HttpRequestException)
            {
                throw new NexusWifTokenExchangeFailedException("Azure Entra ID token exchange request failed.");
            }
            catch (TaskCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new NexusWifTokenExchangeFailedException(
                    $"Azure Entra ID token exchange timed out after {httpClient.Timeout.TotalSeconds:0} s.");
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException)
            {
                throw new NexusWifTokenExchangeFailedException("Azure Entra ID token response was invalid.");
            }
        };
    }

    /// <summary>Read on every call: kubelet rotates the file.</summary>
    internal static Func<CancellationToken, Task<string>> Kubernetes(string? path = null) => async (ct) =>
    {
        var tokenPath = path ?? K8sTokenPath;
        try
        {
            return (await BoundedFileReader.ReadTextAsync(tokenPath, BoundedContentReader.MaxMetadataBytes, ct).ConfigureAwait(false)).Trim();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new NexusWifNotConfiguredException(
                $"Reading kubernetes service-account token from {tokenPath}: {ex.Message}");
        }
    };

    /// <summary>
    /// The IRSA web-identity token at $AWS_WEB_IDENTITY_TOKEN_FILE. Read on every
    /// call: AWS rotates the file on a schedule.
    /// </summary>
    internal static Func<CancellationToken, Task<string>> Aws() => async (ct) =>
    {
        var path = Environment.GetEnvironmentVariable(AwsTokenEnv);
        if (string.IsNullOrEmpty(path))
            throw new NexusWifNotConfiguredException($"{AwsTokenEnv} is not set.");
        try
        {
            return (await BoundedFileReader.ReadTextAsync(path, BoundedContentReader.MaxMetadataBytes, ct).ConfigureAwait(false)).Trim();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new NexusWifNotConfiguredException(
                $"Reading AWS web-identity token at {path}: {ex.Message}");
        }
    };

    /// <summary>
    /// The AKS projected token at $AZURE_FEDERATED_TOKEN_FILE. Read on every call:
    /// kubelet rotates the file. Its audience is fixed by the federated credential on
    /// the Azure side, so no SDK-side resource string applies here.
    /// </summary>
    internal static Func<CancellationToken, Task<string>> AzureFederated() => async (ct) =>
    {
        var path = Environment.GetEnvironmentVariable(AzureFederatedTokenEnv);
        if (string.IsNullOrEmpty(path))
            throw new NexusWifNotConfiguredException($"{AzureFederatedTokenEnv} is not set.");
        try
        {
            return (await BoundedFileReader.ReadTextAsync(path, BoundedContentReader.MaxMetadataBytes, ct).ConfigureAwait(false)).Trim();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new NexusWifNotConfiguredException(
                $"Reading Azure federated token at {path}: {ex.Message}");
        }
    };

    /// <summary>An identity token from the GCE metadata server.</summary>
    internal static Func<CancellationToken, Task<string>> Gcp(string audience)
        => GcpAt(MetadataEndpoints.GcpIdentity, audience);

    /// <summary>Endpoint-injectable implementation behind <see cref="Gcp"/> for tests.</summary>
    internal static Func<CancellationToken, Task<string>> GcpAt(string baseUrl, string audience) => async (ct) =>
    {
        using var req = new HttpRequestMessage(HttpMethod.Get,
            $"{baseUrl}?audience={Uri.EscapeDataString(audience)}");
        req.Headers.TryAddWithoutValidation("Metadata-Flavor", "Google");

        try
        {
            using var resp = await MetadataClient.SendAsync(req, ct).ConfigureAwait(false);
            if (resp.StatusCode != HttpStatusCode.OK)
                throw new NexusWifNotConfiguredException(
                    $"GCP metadata returned {(int)resp.StatusCode}.");
            var token = await BoundedContentReader
                .ReadBoundedStringAsync(resp.Content, BoundedContentReader.MaxMetadataBytes, ct)
                .ConfigureAwait(false);
            return token.Trim();
        }
        catch (HttpRequestException ex)
        {
            throw new NexusWifNotConfiguredException($"GCP metadata request failed: {ex.Message}");
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new NexusWifNotConfiguredException($"GCP metadata request timed out after {MetadataClient.Timeout.TotalSeconds:0} s.");
        }
        catch (InvalidOperationException ex)
        {
            throw new NexusWifNotConfiguredException($"GCP metadata response invalid: {ex.Message}");
        }
    };

    /// <summary>
    /// An OAuth token from Azure IMDS. The audience must be the app registration's
    /// Application ID URI (api://&lt;client-id&gt;); <see cref="AzureSource"/> is what
    /// checks that.
    /// </summary>
    internal static Func<CancellationToken, Task<string>> AzureImds(string audience)
        => AzureImdsAt(MetadataEndpoints.AzureIdentity, audience);

    /// <summary>Endpoint-injectable implementation behind <see cref="AzureImds"/> for tests.</summary>
    internal static Func<CancellationToken, Task<string>> AzureImdsAt(string baseUrl, string audience) => async (ct) =>
    {
        using var req = new HttpRequestMessage(HttpMethod.Get,
            $"{baseUrl}?api-version=2018-02-01&resource={Uri.EscapeDataString(audience)}");
        req.Headers.TryAddWithoutValidation("Metadata", "true");

        try
        {
            using var resp = await MetadataClient.SendAsync(req, ct).ConfigureAwait(false);
            if (resp.StatusCode != HttpStatusCode.OK)
                throw new NexusWifNotConfiguredException(
                    $"Azure IMDS returned {(int)resp.StatusCode}.");
            var raw = await BoundedContentReader
                .ReadBoundedAsync(resp.Content, BoundedContentReader.MaxMetadataBytes, ct)
                .ConfigureAwait(false);
            var body = JsonSerializer.Deserialize(raw, NexusJsonContext.Default.AzureImdsResponse);
            if (body is null || string.IsNullOrEmpty(body.AccessToken))
                throw new NexusWifNotConfiguredException("Azure IMDS returned an empty access_token.");
            return body.AccessToken.Trim();
        }
        catch (HttpRequestException ex)
        {
            throw new NexusWifNotConfiguredException($"Azure IMDS request failed: {ex.Message}");
        }
        catch (TaskCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new NexusWifNotConfiguredException($"Azure IMDS request timed out after {MetadataClient.Timeout.TotalSeconds:0} s.");
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            throw new NexusWifNotConfiguredException($"Azure IMDS response invalid: {ex.Message}");
        }
    };

    /// <summary>
    /// Reachability only - does not consume a token. Bounded by
    /// <see cref="ProbeTimeout"/> so a non-cloud host fails fast.
    /// </summary>
    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Design", "CA1031:Do not catch general exception types",
        Justification = "A reachability probe: every failure means the same thing, that the endpoint is not there, and the answer is the return value.")]
    private static async Task<bool> ProbeAsync(string url, string headerName, string headerValue)
    {
        try
        {
            using var cts = new CancellationTokenSource(ProbeTimeout);
            using var req = new HttpRequestMessage(HttpMethod.Get, url);
            req.Headers.TryAddWithoutValidation(headerName, headerValue);
            using var resp = await MetadataClient.SendAsync(req, cts.Token).ConfigureAwait(false);
            return resp.StatusCode == HttpStatusCode.OK;
        }
        catch
        {
            return false;
        }
    }

}

/// <summary>
/// The token-exchange body for a signed-request credential. Serialised here rather
/// than in <c>WestyxNexus.Wif.Aws</c> because the shape is the core's contract with
/// the backend, not that package's.
/// </summary>
internal sealed class AwsIamExchangeRequest
{
    [System.Text.Json.Serialization.JsonPropertyName("provider")]
    public string Provider { get; init; } = string.Empty;

    [System.Text.Json.Serialization.JsonPropertyName("aws_sts_request")]
    public AwsStsRequest AwsStsRequest { get; init; } = new();
}

/// <summary>Carries the signed-but-unsent GetCallerIdentity request.</summary>
internal sealed class AwsStsRequest
{
    [System.Text.Json.Serialization.JsonPropertyName("headers")]
    public IReadOnlyDictionary<string, string> Headers { get; init; } = new Dictionary<string, string>();

    [System.Text.Json.Serialization.JsonPropertyName("body")]
    public string Body { get; init; } = string.Empty;
}

/// <summary>
/// The Azure IMDS token response. File-scoped rather than nested inside
/// <see cref="WifTokenSources"/>: a source-generated serializer context cannot
/// describe a private nested type.
/// </summary>
internal sealed class AzureImdsResponse
{
    [System.Text.Json.Serialization.JsonPropertyName("access_token")]
    public string AccessToken { get; init; } = string.Empty;
}
