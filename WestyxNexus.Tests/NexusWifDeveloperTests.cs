using Microsoft.Extensions.Logging;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;
using Westyx.Nexus;
using Xunit;

namespace WestyxNexus.Tests;

/// <summary>
/// The <c>developer</c> provider: ambient discovery, endpoint matching, expiry,
/// and the two properties that matter most - it is probed last, so a real cloud
/// identity always wins, and it performs no token exchange.
///
/// <para>
/// This class mutates process-wide environment variables, so it joins the shared
/// WIF collection, which xUnit runs sequentially.
/// </para>
/// </summary>
[Collection(WifEnvironmentCollection.Name)]
public sealed class NexusWifDeveloperTests : IDisposable
{
    private const string ServiceAuthority = "svc-a.nexus.westyx.cloud";
    private const string OtherAuthority   = "svc-b.nexus.westyx.cloud";
    private static readonly Uri ServiceUri = new($"https://{ServiceAuthority}");

    private readonly string _dir;
    private readonly List<IDisposable> _scopes = [];

    public NexusWifDeveloperTests()
    {
        _dir = Path.Combine(Path.GetTempPath(), $"nexus-devcreds-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_dir);
        // Every test starts from "no ambient developer token".
        _scopes.Add(new EnvScope(WifDeveloper.TokenEnv, null));
    }

    public void Dispose()
    {
        foreach (var s in _scopes) s.Dispose();
        try { Directory.Delete(_dir, recursive: true); } catch (IOException) { /* best effort */ }
    }

    // ── Helpers ──────────────────────────────────────────────────────────────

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

    private void SetEnv(string name, string? value) => _scopes.Add(new EnvScope(name, value));

    private static string Entry(
        string authority, string token, DateTimeOffset expiresAt, string serviceName = "my-backend-api-1",
        string scheme = "https")
        => $$"""
             {
               "service_id": "c3d4e5f6-a7b8-9012-cdef-123456789012",
               "service_name": "{{serviceName}}",
               "tenant_id": "1a2b3c4d-5e6f-7081-92a3-b4c5d6e7f809",
               "project_id": "9f8e7d6c-5b4a-3928-1706-f5e4d3c2b1a0",
               "endpoint": "{{scheme}}://{{authority}}",
               "token": "{{token}}",
               "expires_at": "{{expiresAt:yyyy-MM-ddTHH:mm:ssZ}}",
               "environments": null
             }
             """;

    private void WriteFile(params string[] entries)
        => File.WriteAllText(
            Path.Combine(_dir, WifDeveloper.FileName),
            $$"""{"version": 1, "credentials": [{{string.Join(",", entries)}}]}""");

    private void WriteRaw(string content)
        => File.WriteAllText(Path.Combine(_dir, WifDeveloper.FileName), content);

    private static DateTimeOffset Future => DateTimeOffset.UtcNow.AddHours(8);
    private static DateTimeOffset Past   => DateTimeOffset.UtcNow.AddHours(-1);

    private bool Probe(out string? reason, Uri? uri = null)
        => WifDeveloper.Probe(uri ?? ServiceUri, _dir, null, TimeProvider.System, out reason);

    /// <summary>
    /// A metadata probe that answers only for the URLs named. Without it the two
    /// live probes sit in the auto-detect chain, and every ordering assertion below
    /// would be measuring whether the machine running the test can reach a metadata
    /// server rather than the ordering itself.
    /// </summary>
    private static WifTokenSources.MetadataProbe ProbeAnswering(params string[] urls)
        => (url, _, _) => Task.FromResult(urls.Contains(url, StringComparer.Ordinal));

    private Task<Session> Acquire(Uri? uri = null)
        => WifDeveloper.AcquireAsync(uri ?? ServiceUri, _dir, TimeProvider.System, CancellationToken.None);

    // ── 1-2: the environment variable ────────────────────────────────────────

    [Fact]
    public async Task EnvironmentToken_IsUsedDirectly()
    {
        SetEnv(WifDeveloper.TokenEnv, "dev-session-jwt");

        Assert.True(Probe(out var reason));
        Assert.Null(reason);

        var session = await Acquire();
        Assert.Equal("dev-session-jwt", session.Token);
        Assert.Equal("developer", session.WifProvider);
    }

    [Fact]
    public async Task EnvironmentToken_IsTrimmed()
    {
        SetEnv(WifDeveloper.TokenEnv, "  dev-session-jwt\n");
        Assert.Equal("dev-session-jwt", (await Acquire()).Token);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\t\n")]
    public void EnvironmentToken_WhitespaceOnly_CountsAsUnset(string value)
    {
        SetEnv(WifDeveloper.TokenEnv, value);
        Assert.False(Probe(out var reason));
        Assert.Null(reason);
    }

    [Fact]
    public async Task EnvironmentToken_JwtExpiry_IsReadFromTheExpClaim()
    {
        var exp = DateTimeOffset.UtcNow.AddMinutes(37).ToUnixTimeSeconds();
        SetEnv(WifDeveloper.TokenEnv, FakeJwt($$"""{"exp":{{exp}}}"""));

        var session = await Acquire();
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(exp), session.Expires);
    }

    [Theory]
    [InlineData("not-a-jwt")]
    [InlineData("only.two")]
    [InlineData("a.b.c.d")]
    public async Task EnvironmentToken_WithoutAReadableExpiry_FallsBackToAnHour(string token)
    {
        SetEnv(WifDeveloper.TokenEnv, token);

        var before  = DateTimeOffset.UtcNow;
        var session = await Acquire();

        Assert.InRange(session.Expires, before.AddMinutes(59), DateTimeOffset.UtcNow.AddMinutes(61));
    }

    private static string FakeJwt(string payloadJson)
    {
        var payload = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(payloadJson))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_');
        return $"header.{payload}.signature";
    }

    // ── 3-4: file discovery and endpoint matching ────────────────────────────

    [Fact]
    public async Task FileEntry_IsFoundForTheConfiguredEndpoint()
    {
        WriteFile(Entry(ServiceAuthority, "file-token", Future));

        Assert.True(Probe(out _));
        Assert.Equal("file-token", (await Acquire()).Token);
    }

    [Theory]
    [InlineData("https://svc-a.nexus.westyx.cloud/")]
    [InlineData("HTTPS://SVC-A.NEXUS.WESTYX.CLOUD")]
    [InlineData("https://svc-a.nexus.westyx.cloud:443")]
    public async Task EndpointMatching_IsByAuthority(string baseUrl)
    {
        WriteFile(Entry(ServiceAuthority, "file-token", Future));
        Assert.Equal("file-token", (await Acquire(new Uri(baseUrl))).Token);
    }

    [Fact]
    public void EndpointMatching_DoesNotMatchAnotherService()
    {
        WriteFile(Entry(ServiceAuthority, "file-token", Future));

        Assert.False(Probe(out var reason, new Uri($"https://{OtherAuthority}")));
        // Reason null: a file holding entries for other services is a normal state.
        Assert.Null(reason);
    }

    [Fact]
    public void UnparseableEndpoint_IsSkipped()
    {
        WriteFile(
            Entry("not a uri at all", "bad-token", Future),
            Entry(ServiceAuthority, "good-token", Future));

        Assert.True(Probe(out _));
    }

    // ── 5-7: expiry ──────────────────────────────────────────────────────────

    [Fact]
    public void ExpiredEntry_IsSkipped_AndReportsTheRemedy()
    {
        WriteFile(Entry(ServiceAuthority, "stale-token", Past, serviceName: "my-backend-api-1"));

        var capture = new CapturingLoggerProvider();
        using var factory = LoggerFactory.Create(b => { b.AddProvider(capture); b.SetMinimumLevel(LogLevel.Trace); });
        var log = factory.CreateLogger("Westyx.Nexus.Wif");

        Assert.False(WifDeveloper.Probe(ServiceUri, _dir, log, TimeProvider.System, out var reason));
        Assert.NotNull(reason);
        Assert.Contains("westyx dev setup --service=my-backend-api-1", reason, StringComparison.Ordinal);
        Assert.Contains(ServiceAuthority, reason, StringComparison.Ordinal);

        var expiredEvents = capture.Records.Where(r => r.EventId == 33).ToList();
        Assert.Single(expiredEvents);
        Assert.Equal(LogLevel.Warning, expiredEvents[0].Level);
    }

    /// <summary>
    /// An entry that outlives <c>now</c> but not the refresh window is refused, with
    /// the renew command. Accepting it installs a session the next request already
    /// considers expiring-soon, so every request re-reads the file and runs the whole
    /// refresh path, and the developer is told nothing.
    /// </summary>
    [Fact]
    public void EntryExpiringInsideTheRefreshWindow_IsRefused_WithTheRemedy()
    {
        var inside = DateTimeOffset.UtcNow + NexusClient.SessionRefreshWindow - TimeSpan.FromSeconds(30);
        WriteFile(Entry(ServiceAuthority, "about-to-expire", inside, serviceName: "my-backend-api-1"));

        Assert.False(Probe(out var reason));
        Assert.NotNull(reason);
        Assert.Contains("westyx dev setup --service=my-backend-api-1", reason, StringComparison.Ordinal);
        Assert.Contains(ServiceAuthority, reason, StringComparison.Ordinal);

        Assert.Throws<NexusWifNotConfiguredException>(() => Acquire().GetAwaiter().GetResult());
    }

    /// <summary>
    /// An entry just outside the window is still usable - the cutoff is a boundary,
    /// not a blanket refusal of anything short-lived.
    /// </summary>
    [Fact]
    public async Task EntryOutlivingTheRefreshWindow_IsStillUsable()
    {
        var outside = DateTimeOffset.UtcNow + NexusClient.SessionRefreshWindow + TimeSpan.FromMinutes(5);
        WriteFile(Entry(ServiceAuthority, "still-good", outside));

        Assert.True(Probe(out _));
        Assert.Equal("still-good", (await Acquire()).Token);
    }

    /// <summary>
    /// The environment-variable half of the same rule. The probe and the acquire
    /// path must agree about it, or auto-detection would select the developer
    /// provider and then fail when the session is actually requested.
    /// </summary>
    [Fact]
    public void EnvTokenExpiringInsideTheRefreshWindow_IsRefusedByBothPaths()
    {
        var inside = DateTimeOffset.UtcNow + NexusClient.SessionRefreshWindow - TimeSpan.FromSeconds(30);
        SetEnv(WifDeveloper.TokenEnv, JwtExpiringAt(inside));

        Assert.False(Probe(out var reason));
        Assert.NotNull(reason);
        Assert.Contains(WifDeveloper.TokenEnv, reason, StringComparison.Ordinal);

        var ex = Assert.Throws<NexusWifNotConfiguredException>(() => Acquire().GetAwaiter().GetResult());
        Assert.Contains(WifDeveloper.TokenEnv, ex.Message, StringComparison.Ordinal);
    }

    /// <summary>An unsigned JWT carrying only the <c>exp</c> claim the SDK reads.</summary>
    private static string JwtExpiringAt(DateTimeOffset expires)
    {
        static string Segment(string json) =>
            Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(json))
                .TrimEnd('=').Replace('+', '-').Replace('/', '_');

        return $"{Segment("""{"alg":"none"}""")}." +
               $"{Segment($$"""{"exp":{{expires.ToUnixTimeSeconds()}}}""")}.sig";
    }

    /// <summary>A missing expiry never makes an entry valid - the SDK fails closed.</summary>
    [Fact]
    public void NullExpiry_MakesTheEntryExpired_NeverValid()
    {
        WriteRaw($$"""
            {"version": 1, "credentials": [{
              "service_name": "my-backend-api-1",
              "endpoint": "https://{{ServiceAuthority}}",
              "token": "stale-token",
              "expires_at": null
            }]}
            """);

        Assert.False(Probe(out var reason));
        Assert.NotNull(reason);
        Assert.Contains("westyx dev setup", reason, StringComparison.Ordinal);
    }

    /// <summary>
    /// A timestamp System.Text.Json cannot read is a malformed file, not a usable
    /// credential - either way no credential is ever produced.
    /// </summary>
    [Fact]
    public void MalformedExpiry_NeverYieldsACredential()
    {
        WriteRaw($$"""
            {"version": 1, "credentials": [{
              "endpoint": "https://{{ServiceAuthority}}",
              "token": "stale-token",
              "expires_at": "the-day-after-tomorrow"
            }]}
            """);

        Assert.False(Probe(out var reason));
        Assert.NotNull(reason);
        Assert.Throws<NexusWifNotConfiguredException>(() => Acquire().GetAwaiter().GetResult());
    }

    [Fact]
    public async Task LiveEntry_WinsOverAnExpiredOneForTheSameService()
    {
        WriteFile(
            Entry(ServiceAuthority, "stale-token", Past),
            Entry(ServiceAuthority, "live-token", Future));

        Assert.True(Probe(out _));
        Assert.Equal("live-token", (await Acquire()).Token);
    }

    [Fact]
    public void EntriesForOtherServicesOnly_AreNotPresent_WithNoReason()
    {
        WriteFile(Entry(OtherAuthority, "other-token", Future));

        Assert.False(Probe(out var reason));
        Assert.Null(reason);
    }

    // ── 9: developer is LAST in the auto-detect chain ────────────────────────

    /// <summary>
    /// The security-relevant ordering test. On a real cloud host a real cloud
    /// identity must win; a stale laptop credential must never shadow it.
    /// </summary>
    [Fact]
    public async Task AutoDetect_Kubernetes_WinsOverDeveloper()
    {
        SetEnv(WifTokenSources.AwsTokenEnv, null);
        SetEnv(WifTokenSources.AzureFederatedTokenEnv, null);
        SetEnv(WifDeveloper.TokenEnv, "dev-session-jwt");
        var k8s = WriteTempToken("k8s-projected-token");
        try
        {
            var resolution = await WifTokenSources.ResolveAsync(
                new WifConfig { Enabled = true }, ServiceUri,
                log: null, developerDirectory: _dir, kubernetesTokenPath: k8s);

            Assert.Equal("kubernetes", resolution.Provider);
        }
        finally { File.Delete(k8s); }
    }

    [Theory]
    [InlineData(WifTokenSources.AwsTokenEnv, "aws")]
    [InlineData(WifTokenSources.AzureFederatedTokenEnv, "azure")]
    public async Task AutoDetect_FileBasedCloudProviders_WinOverDeveloper(string envName, string expected)
    {
        SetEnv(WifDeveloper.TokenEnv, "dev-session-jwt");
        var path = WriteTempToken("cloud-projected-token");
        try
        {
            SetEnv(envName, path);

            var resolution = await WifTokenSources.ResolveAsync(
                new WifConfig { Enabled = true }, ServiceUri,
                log: null, developerDirectory: _dir,
                kubernetesTokenPath: Path.Combine(_dir, "no-such-k8s-token"));

            Assert.Equal(expected, resolution.Provider);
        }
        finally { File.Delete(path); }
    }

    [Fact]
    public async Task AutoDetect_FallsThroughToDeveloper_WhenNoCloudIdentityIsPresent()
    {
        SetEnv(WifTokenSources.AwsTokenEnv, null);
        SetEnv(WifTokenSources.AzureFederatedTokenEnv, null);
        WriteFile(Entry(ServiceAuthority, "file-token", Future));

        var resolution = await WifTokenSources.ResolveAsync(
            new WifConfig { Enabled = true }, ServiceUri,
            log: null, developerDirectory: _dir,
            kubernetesTokenPath: Path.Combine(_dir, "no-such-k8s-token"),
            metadataProbe: ProbeAnswering());

        Assert.Equal("developer", resolution.Provider);
        Assert.NotNull(resolution.DirectSession);
        Assert.Null(resolution.ExchangePayload);
    }

    /// <summary>
    /// The GCP half of the ordering guarantee: on a GCE instance a real workload
    /// identity outranks a valid developer credential on the same disk. Decided by a
    /// network probe rather than a file, so it is only testable through the seam.
    /// </summary>
    [Fact]
    public async Task AutoDetect_GcpMetadata_WinsOverDeveloper()
    {
        SetEnv(WifTokenSources.AwsTokenEnv, null);
        SetEnv(WifTokenSources.AzureFederatedTokenEnv, null);
        WriteFile(Entry(ServiceAuthority, "file-token", Future));

        var resolution = await WifTokenSources.ResolveAsync(
            new WifConfig { Enabled = true }, ServiceUri,
            log: null, developerDirectory: _dir,
            kubernetesTokenPath: Path.Combine(_dir, "no-such-k8s-token"),
            metadataProbe: ProbeAnswering(WifTokenSources.GcpProbeUrl));

        Assert.Equal("gcp", resolution.Provider);
        Assert.Null(resolution.DirectSession);
    }

    /// <summary>
    /// The Azure IMDS half of the same guarantee. The audience must be a real
    /// Application ID URI: the IMDS path refuses the generic default, which is a
    /// separate guarantee with its own test.
    /// </summary>
    [Fact]
    public async Task AutoDetect_AzureImds_WinsOverDeveloper()
    {
        SetEnv(WifTokenSources.AwsTokenEnv, null);
        SetEnv(WifTokenSources.AzureFederatedTokenEnv, null);
        WriteFile(Entry(ServiceAuthority, "file-token", Future));

        var resolution = await WifTokenSources.ResolveAsync(
            new WifConfig
            {
                Enabled  = true,
                Audience = "api://11111111-2222-3333-4444-555555555555",
            },
            ServiceUri,
            log: null, developerDirectory: _dir,
            kubernetesTokenPath: Path.Combine(_dir, "no-such-k8s-token"),
            metadataProbe: ProbeAnswering(WifTokenSources.AzureProbeUrl));

        Assert.Equal("azure", resolution.Provider);
        Assert.Null(resolution.DirectSession);
    }

    private static string WriteTempToken(string content)
    {
        var path = Path.Combine(Path.GetTempPath(), $"nexus-wif-test-{Guid.NewGuid():N}");
        File.WriteAllText(path, content);
        return path;
    }

    // ── 10: explicit selection ───────────────────────────────────────────────

    [Fact]
    public void ExplicitSelection_WithNothingPresent_Throws()
    {
        var ex = Assert.Throws<NexusWifNotConfiguredException>(
            () => WifDeveloper.RequireSessionSource(ServiceUri, _dir, null, TimeProvider.System));

        Assert.Contains("westyx dev setup", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ExplicitSelection_DoesNotFallThroughToAnotherProvider()
    {
        var k8s = WriteTempToken("k8s-projected-token");
        try
        {
            var cfg = new WifConfig { Enabled = true, Provider = WifProvider.Developer };
            await Assert.ThrowsAsync<NexusWifNotConfiguredException>(
                () => WifTokenSources.ResolveAsync(cfg, ServiceUri, null, _dir, k8s));
        }
        finally { File.Delete(k8s); }
    }

    // ── 11-13: end to end ────────────────────────────────────────────────────

    [Fact]
    public async Task EndToEnd_NoTokenExchange_AndTheFileTokenIsTheBearer()
    {
        using var server = StartBackend();
        var uri = new Uri(server.Url!);
        WriteFile(Entry(uri.Authority, "file-session-token", Future, scheme: uri.Scheme));

        await using var client = await NexusClient.CreateAsync(
            new NexusConfig
            {
                BaseUrl = server.Url!,
                Wif     = new WifConfig { Enabled = true, Provider = WifProvider.Developer },
            },
            developerCredentialsDirectory: _dir, TestContext.Current.CancellationToken);

        Assert.DoesNotContain(server.LogEntries, e => e.RequestMessage!.Path == "/v1/auth/token-exchange");

        var syncs = server.LogEntries.Where(e => e.RequestMessage!.Path == "/v1/sync").ToList();
        Assert.NotEmpty(syncs);
        Assert.All(syncs, s =>
            Assert.Equal("Bearer file-session-token", s.RequestMessage!.Headers!["Authorization"].ToString()));
    }

    [Fact]
    public async Task EndToEnd_AnEndpointFromTheEnvironmentFindsTheSameCredential()
    {
        using var server = StartBackend();
        var uri = new Uri(server.Url!);
        WriteFile(Entry(uri.Authority, "file-session-token", Future, scheme: uri.Scheme));
        SetEnv(NexusConfig.ServiceEndpointEnvironmentVariable, $" {server.Url}/ ");

        await using var client = await NexusClient.CreateAsync(
            new NexusConfig { Wif = new WifConfig { Enabled = true, Provider = WifProvider.Developer } },
            developerCredentialsDirectory: _dir, TestContext.Current.CancellationToken);

        var sync = Assert.Single(server.LogEntries, e => e.RequestMessage!.Path == "/v1/sync");
        Assert.Equal("Bearer file-session-token", sync.RequestMessage!.Headers!["Authorization"].ToString());
    }

    /// <summary>
    /// Proves a <c>westyx dev setup</c> run while the process is alive is picked
    /// up on the next refresh - the credential is re-read, never cached.
    /// </summary>
    [Fact]
    public async Task RewrittenFile_IsPickedUpOnTheNextRefresh()
    {
        using var server = StartBackend();
        var uri = new Uri(server.Url!);
        WriteFile(Entry(uri.Authority, "first-token", Future, scheme: uri.Scheme));

        await using var client = await NexusClient.CreateAsync(
            new NexusConfig
            {
                BaseUrl = server.Url!,
                Wif     = new WifConfig { Enabled = true, Provider = WifProvider.Developer },
            },
            developerCredentialsDirectory: _dir, TestContext.Current.CancellationToken);

        WriteFile(Entry(uri.Authority, "second-token", Future, scheme: uri.Scheme));
        client.OverrideSessionForTests("first-token", DateTimeOffset.UtcNow - TimeSpan.FromSeconds(5));
        await client.SyncAsync(TestContext.Current.CancellationToken);

        var last = server.LogEntries.Last(e => e.RequestMessage!.Path == "/v1/sync");
        Assert.Equal("Bearer second-token", last.RequestMessage!.Headers!["Authorization"].ToString());
    }

    [Fact]
    public async Task ExpiredCredential_FailsClosed_AndTheRemedyReachesTheCaller()
    {
        using var server = StartBackend();
        var uri = new Uri(server.Url!);
        WriteFile(Entry(uri.Authority, "live-token", Future, scheme: uri.Scheme));

        await using var client = await NexusClient.CreateAsync(
            new NexusConfig
            {
                BaseUrl = server.Url!,
                Wif     = new WifConfig { Enabled = true, Provider = WifProvider.Developer },
            },
            developerCredentialsDirectory: _dir, TestContext.Current.CancellationToken);

        var syncsBefore = server.LogEntries.Count(e => e.RequestMessage!.Path == "/v1/sync");

        WriteFile(Entry(uri.Authority, "stale-token", Past, scheme: uri.Scheme));
        client.OverrideSessionForTests("live-token", DateTimeOffset.UtcNow - TimeSpan.FromSeconds(5));

        var ex = await Assert.ThrowsAsync<NexusSessionExpiredException>(() => client.SyncAsync(TestContext.Current.CancellationToken));
        Assert.Contains("westyx dev setup", ex.Message, StringComparison.Ordinal);

        // No unauthenticated or stale-token request may reach the server.
        Assert.Equal(syncsBefore, server.LogEntries.Count(e => e.RequestMessage!.Path == "/v1/sync"));
    }

    // ── 14: malformed file ───────────────────────────────────────────────────

    [Fact]
    public void MalformedFile_ThrowsNamingThePath()
    {
        WriteRaw("{ this is not json");

        Assert.False(Probe(out var reason));
        Assert.NotNull(reason);
        Assert.Contains(Path.Combine(_dir, WifDeveloper.FileName), reason, StringComparison.Ordinal);
    }

    // ── 15: no token in any message or log record ────────────────────────────

    [Fact]
    public async Task NoErrorPath_EverRevealsTheToken()
    {
        const string sentinel = "SENTINEL-DEV-TOKEN-9f86d081884c7d65";

        var capture = new CapturingLoggerProvider();
        using var factory = LoggerFactory.Create(b => { b.AddProvider(capture); b.SetMinimumLevel(LogLevel.Trace); });
        var log = factory.CreateLogger("Westyx.Nexus.Wif");
        var messages = new List<string>();

        // Expired entry.
        WriteFile(Entry(ServiceAuthority, sentinel, Past));
        WifDeveloper.Probe(ServiceUri, _dir, log, TimeProvider.System, out var expiredReason);
        messages.Add(expiredReason ?? "");
        messages.Add(Assert.Throws<NexusWifNotConfiguredException>(
            () => Acquire().GetAwaiter().GetResult()).Message);

        // Unsupported version.
        WriteRaw($$"""{"version": 2, "credentials": [{{Entry(ServiceAuthority, sentinel, Future)}}]}""");
        WifDeveloper.Probe(ServiceUri, _dir, log, TimeProvider.System, out var versionReason);
        messages.Add(versionReason ?? "");

        // Malformed document, sentinel still inside it.
        WriteRaw($$"""{"version": 1, "credentials": [{"token": "{{sentinel}}" """);
        WifDeveloper.Probe(ServiceUri, _dir, log, TimeProvider.System, out var malformedReason);
        messages.Add(malformedReason ?? "");

        // A live credential, so the success path's logging is exercised too.
        WriteFile(Entry(ServiceAuthority, sentinel, Future));
        Assert.Equal(sentinel, (await Acquire()).Token);

        var haystack = string.Join("\n", messages) + "\n" + capture.Dump();
        Assert.DoesNotContain(sentinel, haystack, StringComparison.Ordinal);
        Assert.DoesNotContain(sentinel[..16], haystack, StringComparison.Ordinal);
    }

    // ── 16: directory resolution per platform ────────────────────────────────

    [Fact]
    public void DefaultDirectory_FollowsTheCliRulePerPlatform()
    {
        if (OperatingSystem.IsWindows())
        {
            using var appData = new EnvScope("AppData", @"C:\Users\dev\AppData\Roaming");
            Assert.Equal(Path.Combine(@"C:\Users\dev\AppData\Roaming", "westyx"), WifDeveloper.DefaultDirectory());
        }
        else if (OperatingSystem.IsMacOS())
        {
            using var home = new EnvScope("HOME", "/Users/dev");
            Assert.Equal("/Users/dev/Library/Application Support/westyx", WifDeveloper.DefaultDirectory());
        }
        else
        {
            using (new EnvScope("XDG_CONFIG_HOME", "/tmp/x"))
            {
                Assert.Equal("/tmp/x/westyx", WifDeveloper.DefaultDirectory());
            }
            using (new EnvScope("XDG_CONFIG_HOME", null))
            using (new EnvScope("HOME", "/tmp/h"))
            {
                Assert.Equal("/tmp/h/.config/westyx", WifDeveloper.DefaultDirectory());
            }
        }
    }

    // ── 17-19: the file format ───────────────────────────────────────────────

    /// <summary>
    /// The DTOs are a hand-maintained copy of a cross-repo contract. This fixture
    /// was produced by the CLI's own writer, so it is what catches a renamed key.
    /// </summary>
    [Fact]
    public void GoldenFile_FromTheCli_DeserialisesEveryFieldTheSdkReads()
    {
        var golden = Path.Combine(AppContext.BaseDirectory, "testdata", "dev-credentials.golden.json");
        Assert.True(File.Exists(golden), $"fixture missing at {golden}");

        var entry = Assert.Single(DevCredentialsFile.Parse(File.ReadAllBytes(golden), golden));

        Assert.Equal("c3d4e5f6-a7b8-9012-cdef-123456789012", entry.ServiceId);
        Assert.Equal("my-backend-api-1", entry.ServiceName);
        Assert.Equal("https://swift-ocean-a5rx7.nexus.westyx.cloud", entry.Endpoint);
        Assert.Equal("FAKE.DEVELOPER.SESSION-TOKEN-NOT-A-REAL-CREDENTIAL", entry.Token);
        Assert.Equal(new DateTimeOffset(2030, 6, 1, 12, 30, 45, TimeSpan.Zero), entry.ExpiresAt);
    }

    /// <summary>
    /// Go marshals time.Time as RFC 3339 Nano without normalising to UTC, so the
    /// offset form is as valid as the Z form and up to nine fractional digits can
    /// appear. All of them must read into the same instant.
    /// </summary>
    [Theory]
    [InlineData("2030-06-01T12:30:45Z",              "2030-06-01T12:30:45+00:00")]
    [InlineData("2030-06-01T14:30:45+02:00",         "2030-06-01T12:30:45+00:00")]
    [InlineData("2030-06-01T12:30:45.1234567Z",      "2030-06-01T12:30:45.1234567+00:00")]
    [InlineData("2030-06-01T14:30:45.123456789+02:00", "2030-06-01T12:30:45.1234567+00:00")]
    [InlineData("2030-06-01T12:30:45.5Z",            "2030-06-01T12:30:45.5+00:00")]
    public void ExpiresAt_ReadsEveryFormTheCliCanWrite(string written, string expectedUtc)
    {
        WriteRaw($$"""
            {"version": 1, "credentials": [{
              "endpoint": "https://{{ServiceAuthority}}",
              "token": "t",
              "expires_at": "{{written}}"
            }]}
            """);

        var entry = Assert.Single(DevCredentialsFile.Read(Path.Combine(_dir, WifDeveloper.FileName)));
        Assert.Equal(DateTimeOffset.Parse(expectedUtc, System.Globalization.CultureInfo.InvariantCulture).UtcDateTime,
            entry.ExpiresAt!.Value.UtcDateTime);
    }

    [Fact]
    public void UnsupportedVersion_IsRejectedNamingThePathAndTheVersion()
    {
        WriteRaw("""{"version": 2, "credentials": []}""");
        var path = Path.Combine(_dir, WifDeveloper.FileName);

        var ex = Assert.Throws<NexusWifNotConfiguredException>(() => DevCredentialsFile.Read(path));

        Assert.Contains(path, ex.Message, StringComparison.Ordinal);
        Assert.Contains("2", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void EmptyCredentialList_IsNotAnError()
    {
        WriteRaw("""{"version": 1, "credentials": []}""");
        Assert.Empty(DevCredentialsFile.Read(Path.Combine(_dir, WifDeveloper.FileName)));
    }

    [Fact]
    public void MissingFile_IsAnEmptyList_NotAnError()
        => Assert.Empty(DevCredentialsFile.Read(Path.Combine(_dir, "missing", WifDeveloper.FileName)));

    /// <summary>
    /// A field a newer CLI adds must not break an older SDK, so unknown keys are
    /// ignored deliberately. Do not add UnmappedMemberHandling.Disallow.
    /// </summary>
    [Fact]
    public void UnknownKeys_AreIgnored()
    {
        WriteRaw($$"""
            {"version": 1, "future_top_level": 7, "credentials": [{
              "endpoint": "https://{{ServiceAuthority}}",
              "token": "t",
              "expires_at": "2030-06-01T12:30:45Z",
              "a_field_a_newer_cli_added": {"nested": true}
            }]}
            """);

        Assert.Equal("t", Assert.Single(DevCredentialsFile.Read(Path.Combine(_dir, WifDeveloper.FileName))).Token);
    }

    // ── Backend stub ─────────────────────────────────────────────────────────

    private static WireMockServer StartBackend()
    {
        var server = WireMockServer.Start();
        // Deliberately stubbed: the test asserts it is NEVER called.
        server.Given(Request.Create().WithPath("/v1/auth/token-exchange").UsingPost())
            .RespondWith(Response.Create().WithStatusCode(200)
                .WithHeader("Content-Type", "application/json")
                .WithBodyAsJson(new
                {
                    session_token = "exchanged-token",
                    token_type    = "Bearer",
                    expires_in    = 3600,
                    service_kind  = "backend",
                    wif_provider  = "developer",
                }));
        server.Given(Request.Create().WithPath("/v1/sync").UsingGet())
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
        return server;
    }
}
