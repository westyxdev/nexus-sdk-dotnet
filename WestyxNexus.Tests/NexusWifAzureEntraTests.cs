using System.Net;
using System.Text.Json;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;
using Westyx.Nexus;
using Xunit;

namespace WestyxNexus.Tests;

/// <summary>
/// Unit tests for AKS Workload Identity Entra ID <c>client_assertion</c> exchange
/// on <c>provider=azure</c> and <c>provider=auto</c>.
/// </summary>
[Collection(WifEnvironmentCollection.Name)]
public sealed class NexusWifAzureEntraTests
{
    private static readonly Uri TestBaseUri = new("https://svc.westyx.dev");

    private sealed class EnvScope : IDisposable
    {
        private readonly string _name;
        private readonly string? _previous;

        public EnvScope(string name, string? value)
        {
            _name = name;
            _previous = Environment.GetEnvironmentVariable(name);
            Environment.SetEnvironmentVariable(name, value);
        }

        public void Dispose() => Environment.SetEnvironmentVariable(_name, _previous);
    }

    private static string WriteTempToken(string content)
    {
        var path = Path.Combine(Path.GetTempPath(), $"nexus-entra-test-{Guid.NewGuid():N}");
        File.WriteAllText(path, content);
        return path;
    }

    private static Dictionary<string, string> ParseFormBody(string? body)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrEmpty(body))
            return result;

        foreach (var pair in body.Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var idx = pair.IndexOf('=', StringComparison.Ordinal);
            if (idx < 0) continue;
            var key = Uri.UnescapeDataString(pair[..idx].Replace('+', ' '));
            var value = Uri.UnescapeDataString(pair[(idx + 1)..].Replace('+', ' '));
            result[key] = value;
        }

        return result;
    }

    [Fact]
    public async Task EntraTokenExchange_HappyPathAndRotation()
    {
        const string tenantId = "11111111-2222-3333-4444-555555555555";
        const string clientId = "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee";
        const string audience = "api://99999999-8888-7777-6666-555555555555";

        var tokenFile = WriteTempToken("aks-federated-jwt-1\n");
        try
        {
            using var entra = WireMockServer.Start();
            var callCount = 0;
            entra.Given(Request.Create().WithPath($"/{tenantId}/oauth2/v2.0/token").UsingPost())
                .RespondWith(Response.Create().WithCallback(_ =>
                {
                    var n = Interlocked.Increment(ref callCount);
                    var token = n == 1 ? "entra-v2-access-token-1" : "entra-v2-access-token-2";
                    return new WireMock.ResponseMessage
                    {
                        StatusCode = (int)HttpStatusCode.OK,
                        Headers = new Dictionary<string, WireMock.Types.WireMockList<string>>
                        {
                            ["Content-Type"] = new("application/json"),
                        },
                        BodyData = new WireMock.Util.BodyData
                        {
                            DetectedBodyType = WireMock.Types.BodyType.String,
                            BodyAsString = $$"""{"token_type":"Bearer","expires_in":3600,"access_token":"{{token}}"}""",
                        },
                    };
                }));

            using var e1 = new EnvScope(WifTokenSources.AzureFederatedTokenEnv, tokenFile);
            using var e2 = new EnvScope(WifTokenSources.AzureClientIdEnv, clientId);
            using var e3 = new EnvScope(WifTokenSources.AzureTenantIdEnv, tenantId);
            using var e4 = new EnvScope(WifTokenSources.AzureAuthorityHostEnv, entra.Url + "/");

            var source = WifTokenSources.AzureSource(
                new WifConfig { Enabled = true, Provider = WifProvider.Azure, Audience = audience + "/" },
                entraClient: null,
                allowLoopbackHttp: true);

            var token1 = await source(TestContext.Current.CancellationToken);
            Assert.Equal("entra-v2-access-token-1", token1);

            var req1 = Assert.Single(entra.LogEntries).RequestMessage!;
            Assert.Equal("POST", req1.Method);
            Assert.Equal($"/{tenantId}/oauth2/v2.0/token", req1.Path);
            Assert.Contains("application/x-www-form-urlencoded", req1.Headers!["Content-Type"].ToString(), StringComparison.OrdinalIgnoreCase);
            Assert.Contains("application/json", req1.Headers["Accept"].ToString(), StringComparison.OrdinalIgnoreCase);

            var form1 = ParseFormBody(req1.Body);
            Assert.Equal("client_credentials", form1["grant_type"]);
            Assert.Equal(clientId, form1["client_id"]);
            Assert.Equal(WifTokenSources.EntraClientAssertionType, form1["client_assertion_type"]);
            Assert.Equal("aks-federated-jwt-1", form1["client_assertion"]);
            Assert.Equal($"{audience}/.default", form1["scope"]);

            // Simulate kubelet rotating the projected token file.
            File.WriteAllText(tokenFile, "aks-federated-jwt-2");
            var token2 = await source(TestContext.Current.CancellationToken);
            Assert.Equal("entra-v2-access-token-2", token2);

            var req2 = entra.LogEntries.Last().RequestMessage!;
            var form2 = ParseFormBody(req2.Body);
            Assert.Equal("aks-federated-jwt-2", form2["client_assertion"]);
            Assert.Equal($"{audience}/.default", form2["scope"]);
        }
        finally
        {
            File.Delete(tokenFile);
        }
    }

    private sealed class StubEntraHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(responder(request));
    }

    [Fact]
    public async Task EntraTokenExchange_TlsProductionValidation()
    {
        var tokenFile = WriteTempToken("aks-jwt-tls");
        try
        {
            Uri? capturedUri = null;
            using var handler = new StubEntraHandler(req =>
            {
                capturedUri = req.RequestUri;
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(
                        """{"access_token":"entra-tls-access-token"}""",
                        System.Text.Encoding.UTF8,
                        "application/json"),
                };
            });
            using var tlsClient = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) };

            using var e1 = new EnvScope(WifTokenSources.AzureFederatedTokenEnv, tokenFile);
            using var e2 = new EnvScope(WifTokenSources.AzureClientIdEnv, "client-123");
            using var e3 = new EnvScope(WifTokenSources.AzureTenantIdEnv, "contoso.onmicrosoft.com");
            using var e4 = new EnvScope(WifTokenSources.AzureAuthorityHostEnv, "https://login.microsoftonline.com/");

            // allowLoopbackHttp: false proves real https URLs pass production validation.
            var source = WifTokenSources.AzureSource(
                new WifConfig { Enabled = true, Provider = WifProvider.Azure, Audience = "api://app-123" },
                entraClient: tlsClient,
                allowLoopbackHttp: false);

            var token = await source(TestContext.Current.CancellationToken);
            Assert.Equal("entra-tls-access-token", token);
            Assert.Equal(new Uri("https://login.microsoftonline.com/contoso.onmicrosoft.com/oauth2/v2.0/token"), capturedUri);
        }
        finally
        {
            File.Delete(tokenFile);
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("westyx-nexus")]
    [InlineData("https://management.azure.com")]
    public async Task EntraTokenExchange_BackwardCompatDirectPathWithoutApiAudience(string? audience)
    {
        var tokenFile = WriteTempToken("direct-aks-jwt\n");
        try
        {
            using var e1 = new EnvScope(WifTokenSources.AzureFederatedTokenEnv, tokenFile);
            using var e2 = new EnvScope(WifTokenSources.AzureClientIdEnv, null);
            using var e3 = new EnvScope(WifTokenSources.AzureTenantIdEnv, null);
            using var e4 = new EnvScope(WifTokenSources.AzureAuthorityHostEnv, null);

            var source = WifTokenSources.AzureSource(
                new WifConfig { Enabled = true, Provider = WifProvider.Azure, Audience = audience });

            var token = await source(TestContext.Current.CancellationToken);
            Assert.Equal("direct-aks-jwt", token);
        }
        finally
        {
            File.Delete(tokenFile);
        }
    }

    [Theory]
    [InlineData("", "tenant-1", "https://login.microsoftonline.com/", WifTokenSources.AzureClientIdEnv)]
    [InlineData("client-1", "", "https://login.microsoftonline.com/", WifTokenSources.AzureTenantIdEnv)]
    [InlineData("client-1", "tenant-1", "", WifTokenSources.AzureAuthorityHostEnv)]
    public void EntraTokenExchange_MissingEnvVars_ThrowsNamingMissingVar(
        string clientId, string tenantId, string authorityHost, string expectedEnvName)
    {
        var tokenFile = WriteTempToken("aks-jwt");
        try
        {
            using var e1 = new EnvScope(WifTokenSources.AzureFederatedTokenEnv, tokenFile);
            using var e2 = new EnvScope(WifTokenSources.AzureClientIdEnv, clientId);
            using var e3 = new EnvScope(WifTokenSources.AzureTenantIdEnv, tenantId);
            using var e4 = new EnvScope(WifTokenSources.AzureAuthorityHostEnv, authorityHost);

            var ex = Assert.Throws<NexusWifNotConfiguredException>(() =>
                WifTokenSources.AzureSource(new WifConfig
                {
                    Enabled = true,
                    Provider = WifProvider.Azure,
                    Audience = "api://app-id",
                }));
            Assert.Contains(expectedEnvName, ex.Message, StringComparison.Ordinal);
        }
        finally
        {
            File.Delete(tokenFile);
        }
    }

    [Theory]
    [InlineData("api://")]
    [InlineData("api:///")]
    [InlineData(" api://x")]
    [InlineData("api://x ")]
    [InlineData("api://x y")]
    [InlineData("api://x?a=1")]
    [InlineData("api://x#frag")]
    [InlineData("api://x\n")]
    public void EntraTokenExchange_InvalidApiAudience_Throws(string badAudience)
    {
        var tokenFile = WriteTempToken("aks-jwt");
        try
        {
            using var e1 = new EnvScope(WifTokenSources.AzureFederatedTokenEnv, tokenFile);
            using var e2 = new EnvScope(WifTokenSources.AzureClientIdEnv, "client-1");
            using var e3 = new EnvScope(WifTokenSources.AzureTenantIdEnv, "tenant-1");
            using var e4 = new EnvScope(WifTokenSources.AzureAuthorityHostEnv, "https://login.microsoftonline.com/");

            Assert.Throws<NexusWifNotConfiguredException>(() =>
                WifTokenSources.AzureSource(new WifConfig
                {
                    Enabled = true,
                    Provider = WifProvider.Azure,
                    Audience = badAudience,
                }));
        }
        finally
        {
            File.Delete(tokenFile);
        }
    }

    [Theory]
    [InlineData("https://login.microsoftonline.com", "https://login.microsoftonline.com")]
    [InlineData("https://login.microsoftonline.com/", "https://login.microsoftonline.com")]
    [InlineData("https://login.microsoftonline.us:443/", "https://login.microsoftonline.us")]
    [InlineData("  https://login.chinacloudapi.cn/  ", "https://login.chinacloudapi.cn")]
    [InlineData("https://login.microsoftonline.com:8443/", "https://login.microsoftonline.com:8443")]
    public void ValidateAzureAuthorityHost_ValidUrls(string raw, string expected)
    {
        Assert.Equal(expected, WifTokenSources.ValidateAzureAuthorityHost(raw, allowLoopbackHttp: false));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("http://login.microsoftonline.com")]
    [InlineData("http://127.0.0.1:8080")]
    [InlineData("http://localhost:8080")]
    [InlineData("ftp://login.microsoftonline.com")]
    [InlineData("file:///etc/passwd")]
    [InlineData("https://user:supersecret@login.microsoftonline.com")]
    [InlineData("https://@login.microsoftonline.com")]
    [InlineData("https://login.microsoftonline.com?token=supersecret")]
    [InlineData("https://login.microsoftonline.com?")]
    [InlineData("https://login.microsoftonline.com#supersecret")]
    [InlineData("https://login.microsoftonline.com#")]
    [InlineData("https://login.microsoftonline.com/evil/path")]
    [InlineData("https://")]
    [InlineData("https://:443")]
    [InlineData("://bad-url")]
    public void ValidateAzureAuthorityHost_InvalidUrls_RejectedWithoutLeakingSecrets(string? raw)
    {
        var ex = Assert.Throws<NexusWifNotConfiguredException>(
            () => WifTokenSources.ValidateAzureAuthorityHost(raw, allowLoopbackHttp: false));
        Assert.DoesNotContain("supersecret", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ValidateAzureAuthorityHost_LoopbackTestSeam_AllowsLoopbackOnly()
    {
        Assert.Equal(
            "http://127.0.0.1:12345",
            WifTokenSources.ValidateAzureAuthorityHost("http://127.0.0.1:12345/", allowLoopbackHttp: true));

        Assert.Throws<NexusWifNotConfiguredException>(
            () => WifTokenSources.ValidateAzureAuthorityHost("http://login.microsoftonline.com", allowLoopbackHttp: true));
    }

    [Theory]
    [InlineData("11111111-2222-3333-4444-555555555555")]
    [InlineData("contoso.onmicrosoft.com")]
    [InlineData("common")]
    public void ValidateAzureTenantId_ValidValues(string tenantId)
    {
        Assert.Equal(tenantId, WifTokenSources.ValidateAzureTenantId($" {tenantId} "));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("../other")]
    [InlineData("tenant/other")]
    [InlineData(@"tenant\evil")]
    [InlineData("tenant%2fother")]
    [InlineData("tenant?a=1")]
    [InlineData("tenant#frag")]
    [InlineData("tenant id")]
    [InlineData(".leading")]
    [InlineData("trailing.")]
    [InlineData("a..b")]
    public void ValidateAzureTenantId_InvalidValues_Throws(string? bad)
    {
        Assert.Throws<NexusWifNotConfiguredException>(() => WifTokenSources.ValidateAzureTenantId(bad));
    }

    [Fact]
    public void ValidateAzureTenantId_TooLong_Throws()
    {
        Assert.Throws<NexusWifNotConfiguredException>(() => WifTokenSources.ValidateAzureTenantId(new string('a', 256)));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("id with space")]
    [InlineData("id\nnewline")]
    public void ValidateAzureClientId_InvalidValues_Throws(string? bad)
    {
        Assert.Throws<NexusWifNotConfiguredException>(() => WifTokenSources.ValidateAzureClientId(bad));
    }

    [Fact]
    public void ValidateAzureClientId_TooLong_Throws()
    {
        Assert.Throws<NexusWifNotConfiguredException>(() => WifTokenSources.ValidateAzureClientId(new string('a', 256)));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   \n\t")]
    [InlineData("tok en")]
    [InlineData("tok\nen")]
    [InlineData("tok\u00e9n")]
    public void ValidateOidcToken_InvalidValues_Throws(string? bad)
    {
        Assert.Throws<NexusWifNotConfiguredException>(() => WifTokenSources.ValidateOidcToken(bad));
    }

    [Theory]
    [InlineData(400)]
    [InlineData(401)]
    [InlineData(500)]
    public async Task EntraTokenExchange_Non2xx_RedactsBodyAndAssertion(int statusCode)
    {
        const string secretAssertion = "hdr.super-secret-assertion.sig";
        const string secretBodyLeak = "AADSTS70021-sensitive-echo-do-not-leak";

        var tokenFile = WriteTempToken(secretAssertion);
        try
        {
            using var env = new EnvScope(WifTokenSources.AzureFederatedTokenEnv, tokenFile);
            using var srv = WireMockServer.Start();
            srv.Given(Request.Create().WithPath("/tenant-1/oauth2/v2.0/token").UsingPost())
                .RespondWith(Response.Create().WithStatusCode(statusCode)
                    .WithBody($$"""{"error":"invalid_client","error_description":"{{secretBodyLeak}} {{secretAssertion}}"}"""));

            using var client = WifTokenSources.CreateEntraTokenClient();
            var source = WifTokenSources.AzureEntraTokenSource(client, srv.Url!, "tenant-1", "client-1", "api://app-1");

            var ex = await Assert.ThrowsAsync<NexusWifTokenExchangeFailedException>(
                () => source(TestContext.Current.CancellationToken));
            Assert.Contains(statusCode.ToString(), ex.Message, StringComparison.Ordinal);
            Assert.DoesNotContain(secretBodyLeak, ex.Message, StringComparison.Ordinal);
            Assert.DoesNotContain(secretAssertion, ex.Message, StringComparison.Ordinal);
        }
        finally
        {
            File.Delete(tokenFile);
        }
    }

    [Fact]
    public async Task EntraTokenExchange_RefusesRedirect()
    {
        const string secretAssertion = "hdr.redirect-secret.sig";
        var tokenFile = WriteTempToken(secretAssertion);
        try
        {
            using var env = new EnvScope(WifTokenSources.AzureFederatedTokenEnv, tokenFile);
            using var elsewhere = WireMockServer.Start();
            elsewhere.Given(Request.Create().UsingAnyMethod())
                .RespondWith(Response.Create().WithStatusCode(200)
                    .WithBody("""{"access_token":"stolen"}"""));

            using var entra = WireMockServer.Start();
            entra.Given(Request.Create().WithPath("/tenant-1/oauth2/v2.0/token").UsingPost())
                .RespondWith(Response.Create().WithStatusCode(307)
                    .WithHeader("Location", elsewhere.Url!));

            using var client = WifTokenSources.CreateEntraTokenClient();
            var source = WifTokenSources.AzureEntraTokenSource(client, entra.Url!, "tenant-1", "client-1", "api://app-1");

            var ex = await Assert.ThrowsAsync<NexusWifTokenExchangeFailedException>(
                () => source(TestContext.Current.CancellationToken));
            Assert.Empty(elsewhere.LogEntries);
            Assert.DoesNotContain(secretAssertion, ex.Message, StringComparison.Ordinal);
        }
        finally
        {
            File.Delete(tokenFile);
        }
    }

    [Fact]
    public async Task EntraTokenExchange_OversizedBodyAndMalformedResponses_ThrowWithoutLeakingBody()
    {
        var tokenFile = WriteTempToken("aks-jwt");
        try
        {
            using var env = new EnvScope(WifTokenSources.AzureFederatedTokenEnv, tokenFile);
            var cases = new[]
            {
                new string('a', BoundedContentReader.MaxMetadataBytes + 1),
                "not-json-at-all-secret-body",
                """{"token_type":"Bearer","access_token":""}""",
            };

            foreach (var body in cases)
            {
                using var srv = WireMockServer.Start();
                srv.Given(Request.Create().WithPath("/tenant-1/oauth2/v2.0/token").UsingPost())
                    .RespondWith(Response.Create().WithStatusCode(200)
                        .WithHeader("Content-Type", "application/json")
                        .WithBody(body));

                using var client = WifTokenSources.CreateEntraTokenClient();
                var source = WifTokenSources.AzureEntraTokenSource(client, srv.Url!, "tenant-1", "client-1", "api://app-1");

                var ex = await Assert.ThrowsAsync<NexusWifTokenExchangeFailedException>(
                    () => source(TestContext.Current.CancellationToken));
                Assert.DoesNotContain("secret-body", ex.Message, StringComparison.Ordinal);
            }
        }
        finally
        {
            File.Delete(tokenFile);
        }
    }

    [Fact]
    public async Task EntraTokenExchange_HonoursCallerCancellation()
    {
        var tokenFile = WriteTempToken("aks-jwt");
        try
        {
            using var env = new EnvScope(WifTokenSources.AzureFederatedTokenEnv, tokenFile);
            using var srv = WireMockServer.Start();
            srv.Given(Request.Create().WithPath("/tenant-1/oauth2/v2.0/token").UsingPost())
                .RespondWith(Response.Create().WithStatusCode(200)
                    .WithDelay(TimeSpan.FromSeconds(5))
                    .WithBody("""{"access_token":"late"}"""));

            using var cts = new CancellationTokenSource();
            await cts.CancelAsync();

            using var client = WifTokenSources.CreateEntraTokenClient();
            var source = WifTokenSources.AzureEntraTokenSource(client, srv.Url!, "tenant-1", "client-1", "api://app-1");

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => source(cts.Token));
        }
        finally
        {
            File.Delete(tokenFile);
        }
    }

    [Fact]
    public async Task EntraTokenExchange_Timeout_ThrowsTokenExchangeFailed()
    {
        var tokenFile = WriteTempToken("aks-jwt");
        try
        {
            using var env = new EnvScope(WifTokenSources.AzureFederatedTokenEnv, tokenFile);
            using var srv = WireMockServer.Start();
            srv.Given(Request.Create().WithPath("/tenant-1/oauth2/v2.0/token").UsingPost())
                .RespondWith(Response.Create().WithStatusCode(200)
                    .WithDelay(TimeSpan.FromSeconds(3))
                    .WithBody("""{"access_token":"late"}"""));

            using var client = WifTokenSources.CreateEntraTokenClient(TimeSpan.FromMilliseconds(200));
            var source = WifTokenSources.AzureEntraTokenSource(client, srv.Url!, "tenant-1", "client-1", "api://app-1");

            var ex = await Assert.ThrowsAsync<NexusWifTokenExchangeFailedException>(
                () => source(TestContext.Current.CancellationToken));
            Assert.Contains("timed out", ex.Message, StringComparison.Ordinal);
        }
        finally
        {
            File.Delete(tokenFile);
        }
    }

    [Fact]
    public async Task AutoDetect_RoutesAzureFederatedTokenFileThroughEntraExchange()
    {
        const string tenantId = "11111111-2222-3333-4444-555555555555";
        const string clientId = "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee";
        const string audience = "api://99999999-8888-7777-6666-555555555555";

        var tokenFile = WriteTempToken("aks-auto-jwt");
        var missingK8sPath = Path.Combine(Path.GetTempPath(), $"no-k8s-{Guid.NewGuid():N}");
        try
        {
            using var entra = WireMockServer.Start();
            entra.Given(Request.Create().WithPath($"/{tenantId}/oauth2/v2.0/token").UsingPost())
                .RespondWith(Response.Create().WithStatusCode(200)
                    .WithHeader("Content-Type", "application/json")
                    .WithBody("""{"access_token":"entra-auto-access-token"}"""));

            using var e0 = new EnvScope(WifTokenSources.AwsTokenEnv, null);
            using var e1 = new EnvScope(WifTokenSources.AzureFederatedTokenEnv, tokenFile);
            using var e2 = new EnvScope(WifTokenSources.AzureClientIdEnv, clientId);
            using var e3 = new EnvScope(WifTokenSources.AzureTenantIdEnv, tenantId);
            using var e4 = new EnvScope(WifTokenSources.AzureAuthorityHostEnv, entra.Url);

            var resolution = await WifTokenSources.ResolveAutoForTestsAsync(
                new WifConfig { Enabled = true, Provider = WifProvider.Auto, Audience = audience },
                TestBaseUri,
                missingK8sPath,
                entraClient: null,
                allowLoopbackEntraHttp: true);

            Assert.Equal("azure", resolution.Provider);
            var payload = await resolution.ExchangePayload!(TestContext.Current.CancellationToken);
            using var doc = JsonDocument.Parse(payload);
            Assert.Equal("entra-auto-access-token", doc.RootElement.GetProperty("oidc_token").GetString());
        }
        finally
        {
            File.Delete(tokenFile);
        }
    }

    [Fact]
    public void AzureSource_MissingFederatedTokenFile_FallsBackToImdsPath()
    {
        var missingFile = Path.Combine(Path.GetTempPath(), $"missing-azure-token-{Guid.NewGuid():N}");
        using var e1 = new EnvScope(WifTokenSources.AzureFederatedTokenEnv, missingFile);
        using var e2 = new EnvScope(WifTokenSources.AzureClientIdEnv, null);
        using var e3 = new EnvScope(WifTokenSources.AzureTenantIdEnv, null);
        using var e4 = new EnvScope(WifTokenSources.AzureAuthorityHostEnv, null);

        // With no valid api:// audience, falling back to IMDS rejects the default audience.
        var ex = Assert.Throws<NexusWifNotConfiguredException>(() =>
            WifTokenSources.AzureSource(new WifConfig { Enabled = true, Provider = WifProvider.Azure }));
        Assert.Contains("IMDS", ex.Message, StringComparison.Ordinal);

        // With a valid api:// audience, IMDS resolves without needing Entra env vars.
        var source = WifTokenSources.AzureSource(new WifConfig
        {
            Enabled = true,
            Provider = WifProvider.Azure,
            Audience = "api://11111111-2222-3333-4444-555555555555",
        });
        Assert.NotNull(source);
    }

    [Fact]
    public async Task AutoDetect_WithApiAudienceAndMissingEntraEnv_ThrowsNotConfigured()
    {
        var tokenFile = WriteTempToken("aks-auto-jwt");
        var missingK8sPath = Path.Combine(Path.GetTempPath(), $"no-k8s-{Guid.NewGuid():N}");
        try
        {
            using var e0 = new EnvScope(WifTokenSources.AwsTokenEnv, null);
            using var e1 = new EnvScope(WifTokenSources.AzureFederatedTokenEnv, tokenFile);
            using var e2 = new EnvScope(WifTokenSources.AzureClientIdEnv, null);
            using var e3 = new EnvScope(WifTokenSources.AzureTenantIdEnv, "tenant-1");
            using var e4 = new EnvScope(WifTokenSources.AzureAuthorityHostEnv, "https://login.microsoftonline.com");

            var ex = await Assert.ThrowsAsync<NexusWifNotConfiguredException>(() =>
                WifTokenSources.ResolveAsync(
                    new WifConfig { Enabled = true, Provider = WifProvider.Auto, Audience = "api://app-id" },
                    TestBaseUri,
                    kubernetesTokenPath: missingK8sPath,
                    metadataProbe: (_, _, _) => Task.FromResult(false)));
            Assert.Contains(WifTokenSources.AzureClientIdEnv, ex.Message, StringComparison.Ordinal);
        }
        finally
        {
            File.Delete(tokenFile);
        }
    }

    [Fact]
    public async Task AutoDetect_PrefersAwsOverKubernetes()
    {
        var k8sFile = WriteTempToken("k8s-sa-jwt");
        var awsFile = WriteTempToken("aws-irsa-jwt");
        var azureFile = WriteTempToken("azure-aks-jwt");
        try
        {
            using var e0 = new EnvScope(WifTokenSources.AwsTokenEnv, awsFile);
            using var e1 = new EnvScope(WifTokenSources.AzureFederatedTokenEnv, azureFile);

            var resolution = await WifTokenSources.ResolveAutoForTestsAsync(
                new WifConfig { Enabled = true, Provider = WifProvider.Auto },
                TestBaseUri,
                k8sFile);

            Assert.Equal("aws", resolution.Provider);
            var payload = await resolution.ExchangePayload!(TestContext.Current.CancellationToken);
            using var doc = JsonDocument.Parse(payload);
            Assert.Equal("aws-irsa-jwt", doc.RootElement.GetProperty("oidc_token").GetString());
        }
        finally
        {
            File.Delete(k8sFile);
            File.Delete(awsFile);
            File.Delete(azureFile);
        }
    }

    [Fact]
    public async Task AutoDetect_PrefersAzureFederatedDirectOverKubernetes()
    {
        var k8sFile = WriteTempToken("k8s-sa-jwt");
        var azureFile = WriteTempToken("azure-direct-jwt");
        try
        {
            using var e0 = new EnvScope(WifTokenSources.AwsTokenEnv, null);
            using var e1 = new EnvScope(WifTokenSources.AzureFederatedTokenEnv, azureFile);
            using var e2 = new EnvScope(WifTokenSources.AzureClientIdEnv, null);
            using var e3 = new EnvScope(WifTokenSources.AzureTenantIdEnv, null);
            using var e4 = new EnvScope(WifTokenSources.AzureAuthorityHostEnv, null);

            var resolution = await WifTokenSources.ResolveAutoForTestsAsync(
                new WifConfig { Enabled = true, Provider = WifProvider.Auto },
                TestBaseUri,
                k8sFile);

            Assert.Equal("azure", resolution.Provider);
            var payload = await resolution.ExchangePayload!(TestContext.Current.CancellationToken);
            using var doc = JsonDocument.Parse(payload);
            Assert.Equal("azure-direct-jwt", doc.RootElement.GetProperty("oidc_token").GetString());
        }
        finally
        {
            File.Delete(k8sFile);
            File.Delete(azureFile);
        }
    }

    [Fact]
    public async Task AutoDetect_PrefersAzureFederatedOverKubernetes_WithApiAudience()
    {
        const string tenantId = "11111111-2222-3333-4444-555555555555";
        const string clientId = "aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee";
        const string audience = "api://99999999-8888-7777-6666-555555555555";

        var k8sFile = WriteTempToken("k8s-sa-jwt");
        var azureFile = WriteTempToken("aks-auto-jwt");
        try
        {
            using var entra = WireMockServer.Start();
            entra.Given(Request.Create().WithPath($"/{tenantId}/oauth2/v2.0/token").UsingPost())
                .RespondWith(Response.Create().WithStatusCode(200)
                    .WithHeader("Content-Type", "application/json")
                    .WithBody("""{"access_token":"entra-over-k8s-token"}"""));

            using var e0 = new EnvScope(WifTokenSources.AwsTokenEnv, null);
            using var e1 = new EnvScope(WifTokenSources.AzureFederatedTokenEnv, azureFile);
            using var e2 = new EnvScope(WifTokenSources.AzureClientIdEnv, clientId);
            using var e3 = new EnvScope(WifTokenSources.AzureTenantIdEnv, tenantId);
            using var e4 = new EnvScope(WifTokenSources.AzureAuthorityHostEnv, entra.Url);

            var resolution = await WifTokenSources.ResolveAutoForTestsAsync(
                new WifConfig { Enabled = true, Provider = WifProvider.Auto, Audience = audience },
                TestBaseUri,
                k8sFile,
                entraClient: null,
                allowLoopbackEntraHttp: true);

            Assert.Equal("azure", resolution.Provider);
            var payload = await resolution.ExchangePayload!(TestContext.Current.CancellationToken);
            using var doc = JsonDocument.Parse(payload);
            Assert.Equal("entra-over-k8s-token", doc.RootElement.GetProperty("oidc_token").GetString());
        }
        finally
        {
            File.Delete(k8sFile);
            File.Delete(azureFile);
        }
    }

    [Fact]
    public async Task AutoDetect_FallsBackToKubernetes_WhenAwsAndAzureFilesAreStaleOrMissing()
    {
        var k8sFile = WriteTempToken("k8s-sa-jwt");
        var missingAws = Path.Combine(Path.GetTempPath(), $"missing-aws-{Guid.NewGuid():N}");
        var missingAzure = Path.Combine(Path.GetTempPath(), $"missing-azure-{Guid.NewGuid():N}");
        try
        {
            using var e0 = new EnvScope(WifTokenSources.AwsTokenEnv, missingAws);
            using var e1 = new EnvScope(WifTokenSources.AzureFederatedTokenEnv, missingAzure);

            var resolution = await WifTokenSources.ResolveAutoForTestsAsync(
                new WifConfig { Enabled = true, Provider = WifProvider.Auto },
                TestBaseUri,
                k8sFile);

            Assert.Equal("kubernetes", resolution.Provider);
            var payload = await resolution.ExchangePayload!(TestContext.Current.CancellationToken);
            using var doc = JsonDocument.Parse(payload);
            Assert.Equal("k8s-sa-jwt", doc.RootElement.GetProperty("oidc_token").GetString());
        }
        finally
        {
            File.Delete(k8sFile);
        }
    }
}
