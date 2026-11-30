using System.Net;
using System.Text.Json;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;
using Westyx.Nexus;
using Westyx.Nexus.Wif.Aws;
using Xunit;

namespace WestyxNexus.Tests;

/// <summary>
/// WIF test suite mirroring the Go SDK's wif_test.go: base-URL https
/// enforcement, per-provider token sources against a local mock server,
/// auto-detect dispatch, the Azure IMDS audience guard, the signed aws_iam
/// payload, and session expiry/refresh behaviour.
///
/// Tests that mutate process-wide environment variables live in the shared
/// WIF collection, which xUnit runs sequentially, so they cannot race each
/// other or the developer-provider suite.
/// </summary>
[Collection(WifEnvironmentCollection.Name)]
public sealed partial class NexusWifTests
{
    [System.Text.RegularExpressions.GeneratedRegex(@"SignedHeaders=([^,]+)")]
    private static partial System.Text.RegularExpressions.Regex SignedHeadersPattern();

    // ── BaseUrl https enforcement ────────────────────────────────────────────

    [Theory]
    [InlineData("http://svc.example.com")]
    [InlineData("http://10.0.0.5:8080")]
    [InlineData("http://169.254.169.254")]
    public async Task CreateAsync_PlainHttpNonLoopback_Throws(string baseUrl)
    {
        var ex = await Assert.ThrowsAsync<ArgumentException>(() =>
            NexusClient.CreateAsync(new NexusConfig
            {
                BaseUrl = baseUrl,
                ApiKey  = "wxs_x",
            }, TestContext.Current.CancellationToken));
        Assert.Contains("https", ex.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("http://localhost:9")]
    [InlineData("http://127.0.0.1:9")]
    [InlineData("http://[::1]:9")]
    public async Task CreateAsync_PlainHttpLoopback_PassesSchemeCheck(string baseUrl)
    {
        // Nothing listens on port 9, so construction must fail on the connection
        // rather than the scheme check - which is what proves loopback http passes.
        var ex = await Assert.ThrowsAsync<NexusInitException>(() =>
            NexusClient.CreateAsync(new NexusConfig
            {
                BaseUrl    = baseUrl,
                ApiKey     = "wxs_x",
                HttpClient = new HttpClient { Timeout = TimeSpan.FromSeconds(2) },
            }, TestContext.Current.CancellationToken));
        Assert.DoesNotContain("https", ex.Message, StringComparison.Ordinal);
    }

    // ── Helpers ──────────────────────────────────────────────────────────────

    /// <summary>Sets an environment variable for the test and restores the previous value on dispose.</summary>
    private sealed class EnvScope : IDisposable
    {
        private readonly string _name;
        private readonly string? _previous;

        public EnvScope(string name, string? value)
        {
            _name     = name;
            _previous = Environment.GetEnvironmentVariable(name);
            Environment.SetEnvironmentVariable(name, value);
        }

        public void Dispose() => Environment.SetEnvironmentVariable(_name, _previous);
    }

    private static string WriteTempToken(string content)
    {
        var path = Path.Combine(Path.GetTempPath(), $"nexus-wif-test-{Guid.NewGuid():N}");
        File.WriteAllText(path, content);
        return path;
    }

    private static readonly object SkPayload = new
    {
        synced_at = "2026-07-03T12:00:00Z",
        key_type = "sk",
        service_kind = "backend",
        configs = new Dictionary<string, object>
        {
            ["database.url"] = new { value = "postgres://localhost/nexus", source = "service" },
        },
        secrets = new Dictionary<string, object>(),
        flags = new Dictionary<string, object>(),
    };

    // ── Provider token sources: file-based ───────────────────────────────────

    [Fact]
    public async Task AwsTokenSource_ReadsAndTrimsFile()
    {
        var path = WriteTempToken("aws-oidc-token\n");
        try
        {
            using var env = new EnvScope(WifTokenSources.AwsTokenEnv, path);
            var token = await WifTokenSources.Aws()(CancellationToken.None);
            Assert.Equal("aws-oidc-token", token);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task AwsTokenSource_MissingEnvOrFile_Throws()
    {
        using (new EnvScope(WifTokenSources.AwsTokenEnv, null))
        {
            await Assert.ThrowsAsync<NexusWifNotConfiguredException>(
                () => WifTokenSources.Aws()(CancellationToken.None));
        }
        using (new EnvScope(WifTokenSources.AwsTokenEnv, Path.Combine(Path.GetTempPath(), "does-not-exist-" + Guid.NewGuid())))
        {
            await Assert.ThrowsAsync<NexusWifNotConfiguredException>(
                () => WifTokenSources.Aws()(CancellationToken.None));
        }
    }

    [Fact]
    public async Task AzureFederatedTokenSource_ReadsAndTrimsFile()
    {
        var path = WriteTempToken(" azure-federated-jwt\r\n");
        try
        {
            using var env = new EnvScope(WifTokenSources.AzureFederatedTokenEnv, path);
            var token = await WifTokenSources.AzureFederated()(CancellationToken.None);
            Assert.Equal("azure-federated-jwt", token);
        }
        finally { File.Delete(path); }
    }

    // ── Provider token sources: metadata endpoints ───────────────────────────

    [Fact]
    public async Task GcpTokenSource_SendsMetadataHeaderAndAudience()
    {
        using var server = WireMockServer.Start();
        server.Given(Request.Create().WithPath("/token").UsingGet()
                .WithHeader("Metadata-Flavor", "Google")
                .WithParam("audience", "westyx-nexus"))
            .RespondWith(Response.Create().WithStatusCode(200).WithBody("gcp-identity-jwt\n"));

        var token = await WifTokenSources.GcpAt(server.Url + "/token", "westyx-nexus")(CancellationToken.None);
        Assert.Equal("gcp-identity-jwt", token);
    }

    [Fact]
    public async Task GcpTokenSource_OversizedBody_Throws()
    {
        using var server = WireMockServer.Start();
        server.Given(Request.Create().WithPath("/token").UsingGet())
            .RespondWith(Response.Create().WithStatusCode(200).WithBody(new string('x', 80 * 1024)));

        await Assert.ThrowsAsync<NexusWifNotConfiguredException>(
            () => WifTokenSources.GcpAt(server.Url + "/token", "westyx-nexus")(CancellationToken.None));
    }

    [Fact]
    public async Task MetadataClient_DoesNotFollowRedirects()
    {
        using var server = WireMockServer.Start();
        server.Given(Request.Create().WithPath("/token").UsingGet())
            .RespondWith(Response.Create()
                .WithStatusCode(302)
                .WithHeader("Location", server.Url + "/evil"));
        server.Given(Request.Create().WithPath("/evil").UsingGet())
            .RespondWith(Response.Create().WithStatusCode(200).WithBody("evil-token"));

        // The 302 must surface as a failure, not be silently followed.
        await Assert.ThrowsAsync<NexusWifNotConfiguredException>(
            () => WifTokenSources.GcpAt(server.Url + "/token", "westyx-nexus")(CancellationToken.None));
        Assert.DoesNotContain(server.LogEntries, e => e.RequestMessage!.Path == "/evil");
    }

    [Fact]
    public async Task AzureImdsTokenSource_SendsMetadataHeaderAndResource()
    {
        const string audience = "api://11111111-2222-3333-4444-555555555555";
        using var server = WireMockServer.Start();
        server.Given(Request.Create().WithPath("/token").UsingGet()
                .WithHeader("Metadata", "true")
                .WithParam("resource", audience))
            .RespondWith(Response.Create().WithStatusCode(200)
                .WithHeader("Content-Type", "application/json")
                .WithBodyAsJson(new { access_token = "azure-imds-jwt" }));

        var token = await WifTokenSources.AzureImdsAt(server.Url + "/token", audience)(CancellationToken.None);
        Assert.Equal("azure-imds-jwt", token);
    }

    // ── F-1A: the Azure IMDS path refuses the generic default audience ───────

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("westyx-nexus")]
    public void AzureSource_RejectsDefaultAudienceOnImdsPath(string? audience)
    {
        using var env = new EnvScope(WifTokenSources.AzureFederatedTokenEnv, null);
        var ex = Assert.Throws<NexusWifNotConfiguredException>(() =>
            WifTokenSources.AzureSource(new WifConfig
            {
                Enabled  = true,
                Provider = WifProvider.Azure,
                Audience = audience,
            }));
        Assert.Contains("api://", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AzureSource_PrefersFederatedTokenFile()
    {
        var path = WriteTempToken("federated-jwt");
        try
        {
            using var env = new EnvScope(WifTokenSources.AzureFederatedTokenEnv, path);
            // No audience configured - must still resolve, because the
            // federated file path involves no SDK-side resource string.
            var source = WifTokenSources.AzureSource(new WifConfig { Enabled = true, Provider = WifProvider.Azure });
            Assert.Equal("federated-jwt", await source(CancellationToken.None));
        }
        finally { File.Delete(path); }
    }

    // ── Resolve dispatch ─────────────────────────────────────────────────────

    private const string TestBaseHost = "ultra-mountain-sisrp.westyx.dev";
    private static readonly Uri TestBaseUri = new($"https://{TestBaseHost}");

    [Fact]
    public async Task Resolve_DisabledOrNull_ReturnsNoSource()
    {
        var none = await WifTokenSources.ResolveAsync(null, TestBaseUri);
        Assert.False(none.Active);
        Assert.Equal("", none.Provider);

        var off = await WifTokenSources.ResolveAsync(new WifConfig { Enabled = false }, TestBaseUri);
        Assert.False(off.Active);
        Assert.Equal("", off.Provider);
    }

    [Fact]
    public async Task Resolve_CredentialSource_Wins_AndWrapsTrimmedOidcPayload()
    {
        var resolution = await WifTokenSources.ResolveAsync(new WifConfig
        {
            Enabled          = true,
            Provider         = WifProvider.Gcp, // must be ignored
            CredentialSource = WifCredentialSource.FromOidcToken(_ => Task.FromResult("custom-token\n")),
        }, TestBaseUri);
        Assert.Equal("custom", resolution.Provider);

        using var doc = JsonDocument.Parse(await resolution.ExchangePayload!(CancellationToken.None));
        Assert.Equal("custom-token", doc.RootElement.GetProperty("oidc_token").GetString());
    }

    [Fact]
    public async Task OidcPayload_EmptyToken_Throws()
    {
        var payload = WifTokenSources.OidcPayload(_ => Task.FromResult("  \n"));
        await Assert.ThrowsAsync<NexusWifNotConfiguredException>(() => payload(CancellationToken.None));
    }

    // ── aws_iam: signed GetCallerIdentity payload ────────────────────────────

    [Fact]
    public async Task AwsIam_RequiresServerId()
    {
        // A Uri with an empty host cannot be constructed, so the guard is exercised
        // where it lives.
        var source = AwsIamCredentialSource.Create();
        await Assert.ThrowsAsync<NexusWifNotConfiguredException>(async () =>
            await source.GetCredentialAsync(
                new WifCredentialRequest { BaseUrl = TestBaseUri, ServerId = "  " }, CancellationToken.None));
    }

    private static IDisposable[] AwsEnv(string accessKey, string? sessionToken, string region) =>
    [
        new EnvScope("AWS_ACCESS_KEY_ID", accessKey),
        new EnvScope("AWS_SECRET_ACCESS_KEY", "test-secret-key"),
        new EnvScope("AWS_SESSION_TOKEN", sessionToken),
        new EnvScope("AWS_REGION", region),
        new EnvScope("AWS_EC2_METADATA_DISABLED", "true"),
    ];

    [Fact]
    public async Task AwsIam_SignedPayloadShape()
    {
        // Deterministic signing with no AWS account. The session token is what
        // exercises the temporary-credentials path.
        var scopes = AwsEnv("AKIAEXAMPLE", "FAKESESSIONTOKEN==", "eu-central-1");
        try
        {
            Amazon.Runtime.FallbackRegionFactory.Reset();
            var resolution = await WifTokenSources.ResolveAsync(
                new WifConfig { Enabled = true, CredentialSource = AwsIamCredentialSource.Create() },
                TestBaseUri);
            // The source names itself, so the SDK's logs and its wif.provider span
            // attribute still read aws_iam now that it ships outside the core.
            Assert.Equal("aws_iam", resolution.Provider);

            using var doc = JsonDocument.Parse(await resolution.ExchangePayload!(CancellationToken.None));
            var root = doc.RootElement;
            Assert.Equal("aws_iam", root.GetProperty("provider").GetString());

            var sts = root.GetProperty("aws_sts_request");
            Assert.Equal("Action=GetCallerIdentity&Version=2011-06-15", sts.GetProperty("body").GetString());

            var headers = sts.GetProperty("headers").EnumerateObject()
                .ToDictionary(p => p.Name, p => p.Value.GetString()!, StringComparer.OrdinalIgnoreCase);
            Assert.Equal("sts.eu-central-1.amazonaws.com", headers["Host"]);
            Assert.Equal(TestBaseHost, headers["X-Nexus-Server-ID"]);
            Assert.Equal("FAKESESSIONTOKEN==", headers["X-Amz-Security-Token"]);
            Assert.Matches(@"^\d{8}T\d{6}Z$", headers["X-Amz-Date"]);

            var auth = headers["Authorization"];
            Assert.StartsWith("AWS4-HMAC-SHA256 Credential=AKIAEXAMPLE/", auth, StringComparison.Ordinal);
            var match = SignedHeadersPattern().Match(auth);
            Assert.True(match.Success, $"no SignedHeaders in: {auth}");
            var signed = match.Groups[1].Value.Split(';');
            // Required by the backend's replay guard.
            Assert.Contains("host", signed);
            Assert.Contains("x-amz-date", signed);
            Assert.Contains("x-nexus-server-id", signed);
            Assert.Contains("x-amz-security-token", signed);
        }
        finally
        {
            foreach (var s in scopes) s.Dispose();
        }
    }

    [Fact]
    public async Task AwsIam_RegionOverrideWins()
    {
        var scopes = AwsEnv("AKIAEXAMPLE", null, "us-east-1");
        try
        {
            var resolution = await WifTokenSources.ResolveAsync(new WifConfig
            {
                Enabled          = true,
                CredentialSource = AwsIamCredentialSource.Create(region: "eu-west-1"),
            }, TestBaseUri);

            using var doc = JsonDocument.Parse(await resolution.ExchangePayload!(CancellationToken.None));
            var headers = doc.RootElement.GetProperty("aws_sts_request").GetProperty("headers");
            Assert.Equal("sts.eu-west-1.amazonaws.com", headers.GetProperty("Host").GetString());
            // No session token - the header must be absent entirely.
            Assert.False(headers.TryGetProperty("X-Amz-Security-Token", out _));
        }
        finally
        {
            foreach (var s in scopes) s.Dispose();
        }
    }

    [Fact]
    public async Task AwsIam_EndToEnd_ExchangesSignedPayloadAndSyncs()
    {
        var scopes = AwsEnv("AKIAEXAMPLE", "FAKESESSIONTOKEN==", "eu-central-1");
        try
        {
            using var server = StartWifBackend("session-jwt-awsiam");

            await using var client = await NexusClient.CreateAsync(new NexusConfig
            {
                BaseUrl = server.Url!,
                Wif = new WifConfig { Enabled = true, CredentialSource = AwsIamCredentialSource.Create() },
            }, TestContext.Current.CancellationToken);

            var exchange = Assert.Single(server.LogEntries,
                e => e.RequestMessage!.Path == "/v1/auth/token-exchange");
            using var doc = JsonDocument.Parse(exchange.RequestMessage!.Body!);
            Assert.Equal("aws_iam", doc.RootElement.GetProperty("provider").GetString());

            // Both are asserted together because the backend compares them, so whichever
            // a later change touches, the other pins it. The value is the authority:
            // WireMock's ephemeral port has to be in it.
            var serverId = doc.RootElement.GetProperty("aws_sts_request").GetProperty("headers")
                .GetProperty("X-Nexus-Server-ID").GetString();
            var sentHost = Assert.Single(exchange.RequestMessage.Headers!["Host"]);
            var authority = new Uri(server.Url!).Authority;
            Assert.Equal(authority, serverId);
            Assert.Equal(authority, sentHost);
            Assert.Contains(':', authority);

            var (value, found) = client.GetConfig("database.url");
            Assert.True(found);
            Assert.Equal("postgres://localhost/nexus", value!.Value.GetString());
        }
        finally
        {
            foreach (var s in scopes) s.Dispose();
        }
    }

    // ── expires_in guard ─────────────────────────────────────────────────────

    [Theory]
    [InlineData(0, 3600)]        // missing/zero - backend default, no refresh storm
    [InlineData(-5, 3600)]       // negative - same
    [InlineData(30, 30)]         // small but real value - kept
    [InlineData(3600, 3600)]     // normal - kept
    [InlineData(500_000, 86_400)] // absurd - clamped to 24 h
    public void NormalizeExpiresIn_GuardsStormAndAbsurdValues(int given, int expected)
        => Assert.Equal(expected, NexusClient.NormalizeExpiresIn(given));

    // ── Session expiry: transparent refresh + fail-closed ────────────────────

    private static WireMockServer StartWifBackend(string sessionToken, int expiresIn = 3600)
    {
        var server = WireMockServer.Start();
        server.Given(Request.Create().WithPath("/v1/auth/token-exchange").UsingPost())
            .RespondWith(Response.Create().WithStatusCode(200)
                .WithHeader("Content-Type", "application/json")
                .WithBodyAsJson(new
                {
                    session_token = sessionToken,
                    token_type    = "Bearer",
                    expires_in    = expiresIn,
                    service_kind  = "backend",
                    wif_provider  = "custom",
                }));
        server.Given(Request.Create().WithPath("/v1/sync").UsingGet())
            .RespondWith(Response.Create().WithStatusCode(200)
                .WithHeader("Content-Type", "application/json")
                .WithBodyAsJson(SkPayload));
        return server;
    }

    [Fact]
    public async Task Session_Expired_IsRefreshedBeforeTheNextRequest()
    {
        using var server = StartWifBackend("session-jwt-1");

        await using var client = await NexusClient.CreateAsync(new NexusConfig
        {
            BaseUrl = server.Url!,
            Wif = new WifConfig
            {
                Enabled          = true,
                CredentialSource = WifCredentialSource.FromOidcToken(_ => Task.FromResult("fake-oidc-token")),
            },
        }, TestContext.Current.CancellationToken);

        var exchangesAfterInit = server.LogEntries.Count(e => e.RequestMessage!.Path == "/v1/auth/token-exchange");
        Assert.Equal(1, exchangesAfterInit);

        // The SDK must re-exchange before the sync goes out, and the sync must carry
        // the fresh bearer.
        client.OverrideSessionForTests("expired-jwt", DateTimeOffset.UtcNow - TimeSpan.FromSeconds(5));
        await client.SyncAsync(TestContext.Current.CancellationToken);

        var exchanges = server.LogEntries.Count(e => e.RequestMessage!.Path == "/v1/auth/token-exchange");
        Assert.Equal(2, exchanges);

        var syncs = server.LogEntries.Where(e => e.RequestMessage!.Path == "/v1/sync").ToList();
        Assert.All(syncs, s =>
        {
            var auth = s.RequestMessage!.Headers!["Authorization"].ToString();
            Assert.Equal("Bearer session-jwt-1", auth);
        });
    }

    [Fact]
    public async Task Session_RefreshFails_WifOnlyClient_FailsClosed()
    {
        using var server = StartWifBackend("session-jwt-1");

        await using var client = await NexusClient.CreateAsync(new NexusConfig
        {
            BaseUrl = server.Url!,
            Wif = new WifConfig
            {
                Enabled          = true,
                CredentialSource = WifCredentialSource.FromOidcToken(_ => Task.FromResult("fake-oidc-token")),
            },
        }, TestContext.Current.CancellationToken);

        // Break the exchange endpoint, then expire the session.
        server.Reset();
        server.Given(Request.Create().WithPath("/v1/auth/token-exchange").UsingPost())
            .RespondWith(Response.Create().WithStatusCode(500));
        server.Given(Request.Create().WithPath("/v1/sync").UsingGet())
            .RespondWith(Response.Create().WithStatusCode(200)
                .WithHeader("Content-Type", "application/json")
                .WithBodyAsJson(SkPayload));
        client.OverrideSessionForTests("expired-jwt", DateTimeOffset.UtcNow - TimeSpan.FromSeconds(5));

        // Fail closed: the sync must throw the session-expired error and no
        // unauthenticated (or stale-token) sync request may reach the server.
        await Assert.ThrowsAsync<NexusSessionExpiredException>(() => client.SyncAsync(TestContext.Current.CancellationToken));
        Assert.DoesNotContain(server.LogEntries, e => e.RequestMessage!.Path == "/v1/sync");
    }
}
