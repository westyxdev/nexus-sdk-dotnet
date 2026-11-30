using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;
using Westyx.Nexus;
using Xunit;

namespace WestyxNexus.Tests;

/// <summary>
/// Covers the credential extension point: that it can express a NON-OIDC
/// credential, that the SDK supplies the server-id rather than asking the caller
/// to restate it, and that a source takes precedence over provider selection and
/// names itself for the SDK's diagnostics.
/// </summary>
public sealed class NexusWifCredentialSourceTests : IDisposable
{
    private static readonly Uri TestBaseUri = new("https://ultra-mountain-sisrp.westyx.dev");

    private readonly WireMockServer _server = WireMockServer.Start();

    public void Dispose() => _server.Stop();

    private sealed class StubSource : IWifCredentialSource
    {
        private readonly Func<WifCredentialRequest, WifCredential?> _produce;

        internal StubSource(Func<WifCredentialRequest, WifCredential?> produce) => _produce = produce;

        internal int Calls { get; private set; }
        internal WifCredentialRequest? LastRequest { get; private set; }

        public ValueTask<WifCredential> GetCredentialAsync(
            WifCredentialRequest request, CancellationToken cancellationToken)
        {
            Calls++;
            LastRequest = request;
            return ValueTask.FromResult(_produce(request)!);
        }
    }

    private static async Task<JsonDocument> PayloadOf(WifConfig cfg)
    {
        var resolution = await WifTokenSources.ResolveAsync(cfg, TestBaseUri);
        return JsonDocument.Parse(await resolution.ExchangePayload!(CancellationToken.None));
    }

    // ── The two credential shapes ────────────────────────────────────────────

    [Fact]
    public async Task OidcCredential_ProducesTheBearerExchangeBody()
    {
        using var doc = await PayloadOf(new WifConfig
        {
            Enabled          = true,
            CredentialSource = new StubSource(_ => WifCredential.FromOidcToken("t")),
        });

        Assert.Equal("t", doc.RootElement.GetProperty("oidc_token").GetString());
    }

    /// <summary>
    /// The whole point of the change: a consumer-supplied source can express a
    /// signed, server-bound request, which a token-returning delegate cannot.
    /// </summary>
    [Fact]
    public async Task SignedRequestCredential_ProducesTheSignedExchangeBody()
    {
        var headers = new Dictionary<string, string>
        {
            ["Authorization"]     = "AWS4-HMAC-SHA256 Credential=AKIA.../...",
            ["X-Nexus-Server-ID"] = TestBaseUri.Host,
        };

        using var doc = await PayloadOf(new WifConfig
        {
            Enabled          = true,
            CredentialSource = new StubSource(_ =>
                WifCredential.FromSignedRequest("my_provider", headers, "Action=GetCallerIdentity&Version=2011-06-15")),
        });

        var root = doc.RootElement;
        Assert.Equal("my_provider", root.GetProperty("provider").GetString());

        var sts = root.GetProperty("aws_sts_request");
        Assert.Equal("Action=GetCallerIdentity&Version=2011-06-15", sts.GetProperty("body").GetString());
        Assert.Equal(TestBaseUri.Host,
            sts.GetProperty("headers").GetProperty("X-Nexus-Server-ID").GetString());
    }

    // ── The delegate adapters ────────────────────────────────────────────────

    [Fact]
    public async Task FromOidcToken_SingleArgumentOverload_Works()
    {
        using var doc = await PayloadOf(new WifConfig
        {
            Enabled          = true,
            CredentialSource = WifCredentialSource.FromOidcToken(_ => Task.FromResult("one-arg-token")),
        });

        Assert.Equal("one-arg-token", doc.RootElement.GetProperty("oidc_token").GetString());
    }

    /// <summary>
    /// The context is supplied by the SDK - a caller must never have to restate
    /// the host a signed request is bound to.
    /// </summary>
    [Fact]
    public async Task FromOidcToken_ContextOverload_ReceivesTheServerIdAndBaseUrl()
    {
        WifCredentialRequest? seen = null;

        using var doc = await PayloadOf(new WifConfig
        {
            Enabled  = true,
            Audience = "api://an-audience",
            CredentialSource = WifCredentialSource.FromOidcToken((request, _) =>
            {
                seen = request;
                return Task.FromResult("two-arg-token");
            }),
        });

        Assert.Equal("two-arg-token", doc.RootElement.GetProperty("oidc_token").GetString());
        Assert.NotNull(seen);
        Assert.Equal(TestBaseUri.Host, seen!.ServerId);
        Assert.Equal(TestBaseUri, seen.BaseUrl);
        Assert.Equal("api://an-audience", seen.Audience);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\n")]
    public async Task EmptyToken_Throws(string token)
    {
        var cfg = new WifConfig
        {
            Enabled          = true,
            CredentialSource = WifCredentialSource.FromOidcToken(_ => Task.FromResult(token)),
        };

        await Assert.ThrowsAsync<NexusWifNotConfiguredException>(() => PayloadOf(cfg));
    }

    [Fact]
    public async Task NullCredential_ThrowsNexusException_NotNullReference()
    {
        var cfg = new WifConfig
        {
            Enabled          = true,
            CredentialSource = new StubSource(_ => null),
        };

        await Assert.ThrowsAsync<NexusWifNotConfiguredException>(() => PayloadOf(cfg));
    }

    // ── Precedence ───────────────────────────────────────────────────────────

    /// <summary>
    /// A credential source bypasses provider selection, so it must win over a
    /// Provider set alongside it rather than being silently ignored - the two are
    /// routinely combined once the source comes from a package the core cannot see.
    /// </summary>
    [Fact]
    public async Task CredentialSource_WinsOverProvider()
    {
        var cfg = new WifConfig
        {
            Enabled          = true,
            Provider         = WifProvider.Kubernetes,
            CredentialSource = new StubSource(_ => WifCredential.FromOidcToken("from-the-source")),
        };

        var resolution = await WifTokenSources.ResolveAsync(cfg, TestBaseUri);
        using var doc = JsonDocument.Parse(await resolution.ExchangePayload!(CancellationToken.None));
        Assert.Equal("from-the-source", doc.RootElement.GetProperty("oidc_token").GetString());
    }

    /// <summary>
    /// The source names itself in the logs and in the wif.provider span attribute;
    /// one that does not gets the neutral default.
    /// </summary>
    [Fact]
    public async Task CredentialSource_NamesItself_ForDiagnostics()
    {
        var unnamed = new WifConfig
        {
            Enabled          = true,
            CredentialSource = new StubSource(_ => WifCredential.FromOidcToken("t")),
        };
        Assert.Equal("custom", (await WifTokenSources.ResolveAsync(unnamed, TestBaseUri)).Provider);

        var named = new WifConfig
        {
            Enabled          = true,
            CredentialSource = new NamedStubSource("vault"),
        };
        Assert.Equal("vault", (await WifTokenSources.ResolveAsync(named, TestBaseUri)).Provider);
    }

    private sealed class NamedStubSource(string name) : IWifCredentialSource
    {
        public string Name => name;

        public ValueTask<WifCredential> GetCredentialAsync(
            WifCredentialRequest request, CancellationToken cancellationToken)
            => ValueTask.FromResult(WifCredential.FromOidcToken("t"));
    }

    // ── Invocation cadence ───────────────────────────────────────────────────

    /// <summary>
    /// Once per session refresh, not once per request - a source that signs or
    /// calls out to a provider must not be dragged onto the read path.
    /// </summary>
    [Fact]
    public async Task CredentialSource_IsCalledOncePerRefresh_NotPerRequest()
    {
        StubBackend("session-jwt-1");
        var source = new StubSource(_ => WifCredential.FromOidcToken("oidc-token"));

        await using var client = await NexusClient.CreateAsync(new NexusConfig
        {
            BaseUrl = _server.Url!,
            Wif     = new WifConfig { Enabled = true, CredentialSource = source },
        }, TestContext.Current.CancellationToken);

        Assert.Equal(1, source.Calls);

        client.GetConfig("database.url");
        client.GetConfig("database.url");
        await client.SyncAsync(TestContext.Current.CancellationToken);
        Assert.Equal(1, source.Calls);

        client.OverrideSessionForTests("expired-jwt", DateTimeOffset.UtcNow - TimeSpan.FromSeconds(5));
        await client.SyncAsync(TestContext.Current.CancellationToken);
        Assert.Equal(2, source.Calls);
    }

    // ── The dependency-injection path ────────────────────────────────────────

    [Fact]
    public async Task ContainerRegisteredSource_IsUsed()
    {
        StubBackend("session-jwt-di");
        var fromContainer = new StubSource(_ => WifCredential.FromOidcToken("container-token"));

        var services = new ServiceCollection();
        services.AddSingleton<IWifCredentialSource>(fromContainer);
        services.AddWestyxNexus(o =>
        {
            o.BaseUrl = _server.Url!;
            o.Wif     = new Westyx.Nexus.DependencyInjection.WifOptions { Enabled = true };
        });

        await using var sp = services.BuildServiceProvider();
        _ = sp.GetRequiredService<NexusClient>();

        Assert.Equal(1, fromContainer.Calls);
        Assert.Equal("container-token", ExchangedOidcToken());
    }

    // ── The hierarchy is closed ──────────────────────────────────────────────

    [Fact]
    public void WifCredential_HierarchyIsClosed()
    {
        var subtypes = typeof(WifCredential).Assembly.GetTypes()
            .Where(t => t.IsSubclassOf(typeof(WifCredential)))
            .ToList();

        Assert.Equal(2, subtypes.Count);
        Assert.All(subtypes, t =>
        {
            Assert.True(t.IsSealed, $"{t.Name} is not sealed");
            Assert.Equal(typeof(WifCredential), t.DeclaringType);
        });
    }

    // ── Helpers ──────────────────────────────────────────────────────────────

    private void StubBackend(string sessionToken)
    {
        _server.Given(Request.Create().WithPath("/v1/auth/token-exchange").UsingPost())
            .RespondWith(Response.Create().WithStatusCode(200)
                .WithHeader("Content-Type", "application/json")
                .WithBodyAsJson(new
                {
                    session_token = sessionToken,
                    token_type    = "Bearer",
                    expires_in    = 3600,
                    service_kind  = "backend",
                    wif_provider  = "custom",
                }));
        _server.Given(Request.Create().WithPath("/v1/sync").UsingGet())
            .RespondWith(Response.Create().WithStatusCode(200)
                .WithHeader("Content-Type", "application/json")
                .WithBodyAsJson(new
                {
                    synced_at    = "2026-08-07T12:00:00Z",
                    key_type     = "sk",
                    service_kind = "backend",
                    configs      = new Dictionary<string, object>
                    {
                        ["database.url"] = new { value = "postgres://localhost/nexus", source = "service" },
                    },
                    secrets = new Dictionary<string, object>(),
                    flags   = new Dictionary<string, object>(),
                }));
    }

    private string? ExchangedOidcToken()
    {
        var exchange = Assert.Single(_server.LogEntries,
            e => e.RequestMessage!.Path == "/v1/auth/token-exchange");
        using var doc = JsonDocument.Parse(exchange.RequestMessage!.Body!);
        return doc.RootElement.GetProperty("oidc_token").GetString();
    }
}
