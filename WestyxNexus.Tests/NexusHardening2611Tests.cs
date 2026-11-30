using System.Text.Json;
using Microsoft.Extensions.Time.Testing;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;
using Westyx.Nexus;
using Westyx.Nexus.Wif.Aws;
using Xunit;

namespace WestyxNexus.Tests;

/// <summary>
/// Input and transport guards: only https (or http on loopback) without userinfo, no
/// cookie replay, developer credentials matched by scheme and never read from the
/// working directory, WIF and SigV4 inputs validated, credentials that never print
/// or serialise their secret.
/// </summary>
[Collection(WifEnvironmentCollection.Name)]
public sealed class NexusHardening2611Tests : IDisposable
{
    private readonly WireMockServer _server = WireMockServer.Start();
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"nexus-hardening-{Guid.NewGuid():N}");

    public NexusHardening2611Tests() => Directory.CreateDirectory(_dir);

    public void Dispose()
    {
        _server.Stop();
        Directory.Delete(_dir, recursive: true);
    }

    private static Task<NexusClient> Create(string baseUrl) => NexusClient.CreateAsync(new NexusConfig
    {
        BaseUrl = baseUrl,
        ApiKey  = TestKeys.ServiceKey,
    }, TestContext.Current.CancellationToken);

    [Theory]
    [InlineData("file://localhost/etc")]
    [InlineData("ftp://127.0.0.1:21")]
    [InlineData("ws://localhost:8080")]
    public async Task ANonHttpSchemeOnLoopbackIsRefused(string baseUrl)
        => await Assert.ThrowsAsync<ArgumentException>(() => Create(baseUrl));

    [Fact]
    public async Task UserInfoInTheBaseUrlIsRefusedWithoutEchoingIt()
    {
        var ex = await Assert.ThrowsAsync<ArgumentException>(() => Create("https://svc:s3cr3t-pass@example.com"));

        Assert.DoesNotContain("s3cr3t-pass", ex.Message, StringComparison.Ordinal);
        Assert.Contains("user", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ASetCookieIsNotReplayed()
    {
        var ct = TestContext.Current.CancellationToken;
        _server.Given(Request.Create().WithPath("/v1/sync").UsingGet())
            .RespondWith(Response.Create().WithStatusCode(200).WithHeader("Content-Type", "application/json")
                .WithHeader("Set-Cookie", "tracker=abc; Path=/")
                .WithBody("""{"synced_at":"2026-11-25T08:00:00Z","key_type":"sk","service_kind":"backend"}"""));
        await using var client = await Create(_server.Url!);

        await client.SyncAsync(ct);

        Assert.All(_server.LogEntries, e => Assert.False(e.RequestMessage?.Headers?.ContainsKey("Cookie") ?? false));
    }

    [Fact]
    public void NoConfigDirectoryMeansNoDeveloperCredentialNotAPathError()
    {
        Assert.Equal(string.Empty, WifDeveloper.CredentialsPath(string.Empty));

        var found = WifDeveloper.Probe(new Uri("https://svc.example.com"), string.Empty, null, TimeProvider.System, out var reason);

        Assert.False(found);
        Assert.Null(reason);
    }

    [Fact]
    public void AnHttpEntryDoesNotMatchAnHttpsBaseUrl()
    {
        File.WriteAllText(Path.Combine(_dir, WifDeveloper.FileName), $$"""
            {"version":1,"credentials":[{"endpoint":"http://svc.example.com","token":"t","expires_at":"{{DateTimeOffset.UtcNow.AddDays(1):O}}"}]}
            """);

        var found = WifDeveloper.Probe(new Uri("https://svc.example.com"), _dir, null, TimeProvider.System, out var reason);

        Assert.False(found);
        Assert.Null(reason);
    }

    [Theory]
    [InlineData("https://management.azure.com")]
    [InlineData(" api://x")]
    [InlineData("api://x ")]
    [InlineData("api://x y")]
    [InlineData("api://")]
    public void AzureImdsRefusesANonApiAudience(string audience)
    {
        var previous = Environment.GetEnvironmentVariable(WifTokenSources.AzureFederatedTokenEnv);
        Environment.SetEnvironmentVariable(WifTokenSources.AzureFederatedTokenEnv, null);
        try
        {
            Assert.Throws<NexusWifNotConfiguredException>(() => WifTokenSources.AzureSource(new WifConfig { Audience = audience }));
            Assert.NotNull(WifTokenSources.AzureSource(new WifConfig { Audience = "api://00000000-0000-0000-0000-000000000000" }));
        }
        finally
        {
            Environment.SetEnvironmentVariable(WifTokenSources.AzureFederatedTokenEnv, previous);
        }
    }

    [Fact]
    public async Task AMetadataTimeoutIsNotConfiguredRatherThanCancellation()
    {
        var ct = TestContext.Current.CancellationToken;
        _server.Given(Request.Create().WithPath("/meta"))
            .RespondWith(Response.Create().WithStatusCode(200).WithDelay(TimeSpan.FromSeconds(4)).WithBody("x"));

        var gcp = await Assert.ThrowsAsync<NexusWifNotConfiguredException>(() => WifTokenSources.GcpAt(_server.Url + "/meta", "aud")(ct));
        var azure = await Assert.ThrowsAsync<NexusWifNotConfiguredException>(() => WifTokenSources.AzureImdsAt(_server.Url + "/meta", "api://x")(ct));

        Assert.Contains("timed out", gcp.Message, StringComparison.Ordinal);
        Assert.Contains("timed out", azure.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("us-east-1\r\nX: y", "AKIDEXAMPLE", "server", null)]
    [InlineData("US-EAST-1", "AKIDEXAMPLE", "server", null)]
    [InlineData("us-east-1/../x", "AKIDEXAMPLE", "server", null)]
    [InlineData("us-east-1", "AKID\r\nX: y", "server", null)]
    [InlineData("us-east-1", "AKID/x", "server", null)]
    [InlineData("us-east-1", "AKIDEXAMPLE", "server\nX: y", null)]
    [InlineData("us-east-1", "AKIDEXAMPLE", "server", "token\r\nX: y")]
    public void SigV4RefusesInjectedInputs(string region, string accessKeyId, string serverId, string? sessionToken)
        => Assert.Throws<ArgumentException>(() => AwsSigV4Signer.SignGetCallerIdentity(
            accessKeyId, "secret", sessionToken, region, serverId, "Action=GetCallerIdentity&Version=2011-06-15",
            DateTimeOffset.UtcNow));

    [Fact]
    public void WifCredentialsDoNotSerialiseOrPrintTheirSecret()
    {
        var oidc = WifCredential.FromOidcToken("oidc-SECRET-token");
        var signed = WifCredential.FromSignedRequest("aws_iam",
            new Dictionary<string, string> { ["Authorization"] = "AWS4 SECRET-SIG" }, "SECRET-BODY");

        foreach (var credential in new WifCredential[] { oidc, signed })
        {
            Assert.DoesNotContain("SECRET", JsonSerializer.Serialize(credential, credential.GetType()), StringComparison.Ordinal);
            Assert.DoesNotContain("SECRET", Newtonsoft.Json.JsonConvert.SerializeObject(credential), StringComparison.Ordinal);
            Assert.DoesNotContain("SECRET", credential.ToString(), StringComparison.Ordinal);
        }
        Assert.Equal("SignedRequestCredential(aws_iam, redacted)", signed.ToString());
    }
}
