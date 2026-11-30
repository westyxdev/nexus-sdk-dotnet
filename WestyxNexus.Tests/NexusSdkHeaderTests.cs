using System.Net;
using System.Text.Json;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;
using Westyx.Nexus;
using Xunit;

namespace WestyxNexus.Tests;

public sealed class NexusSdkHeaderTests : IDisposable
{
    private readonly WireMockServer _server = WireMockServer.Start();

    public void Dispose() => _server.Stop();

    private sealed class StubOidcSource(string token) : IWifCredentialSource
    {
        public ValueTask<WifCredential> GetCredentialAsync(WifCredentialRequest request, CancellationToken cancellationToken)
            => ValueTask.FromResult(WifCredential.FromOidcToken(token));
    }

    [Theory]
    [InlineData("0.11.0", "dotnet/0.11.0")]
    [InlineData("0.11.0+abc1234", "dotnet/0.11.0")]
    [InlineData("v0.11.0-beta.1+deadbeef", "dotnet/0.11.0-beta.1")]
    [InlineData("V1.2.3", "dotnet/1.2.3")]
    [InlineData("0.0.0-local+abcdef", "dotnet/0.0.0-local")]
    [InlineData("", "dotnet/0.0.0-local")]
    [InlineData("   ", "dotnet/0.0.0-local")]
    [InlineData(null, "dotnet/0.0.0-local")]
    public void FormatSdkHeader_NormalisesInformationalVersion(string? raw, string expected)
    {
        Assert.Equal(expected, NexusClient.FormatSdkHeader(raw));
    }

    [Fact]
    public void SdkHeaderValue_HasExpectedPrefixAndNoBuildMetadata()
    {
        Assert.StartsWith("dotnet/", NexusClient.SdkHeaderValue, StringComparison.Ordinal);
        Assert.DoesNotContain("+", NexusClient.SdkHeaderValue, StringComparison.Ordinal);
        Assert.True(NexusClient.SdkHeaderValue.Length > "dotnet/".Length);
    }

    [Fact]
    public async Task AllNexusEndpoints_SendSdkHeader()
    {
        var ct = TestContext.Current.CancellationToken;
        var expected = NexusClient.SdkHeaderValue;

        _server.Given(Request.Create().WithPath("/v1/sync").UsingGet())
            .RespondWith(Response.Create().WithStatusCode((int)HttpStatusCode.OK)
                .WithHeader("Content-Type", "application/json")
                .WithBody(SyncFixtures.Load("backend-sync-secret-key.json")));

        _server.Given(Request.Create().WithPath("/v1/flags/evaluate-ab").UsingPost())
            .RespondWith(Response.Create().WithStatusCode((int)HttpStatusCode.OK)
                .WithHeader("Content-Type", "application/json")
                .WithBody("""{"results":{}}"""));

        _server.Given(Request.Create().WithPath("/v1/secrets").UsingPost())
            .RespondWith(Response.Create().WithStatusCode((int)HttpStatusCode.Created));

        _server.Given(Request.Create().WithPath("/v1/secrets/my_secret").UsingDelete())
            .RespondWith(Response.Create().WithStatusCode((int)HttpStatusCode.OK));

        using var streamGate = new ManualResetEventSlim(false);
        string? streamSdkHeader = null;
        _server.Given(Request.Create().WithPath("/v1/stream").UsingGet())
            .RespondWith(Response.Create().WithCallback(req =>
            {
                if (req.Headers is not null && req.Headers.TryGetValue(NexusClient.HeaderSdk, out var vals))
                    streamSdkHeader = vals.FirstOrDefault();
                streamGate.Set();
                return new WireMock.ResponseMessage
                {
                    StatusCode = (int)HttpStatusCode.Unauthorized,
                };
            }));

        await using var client = await NexusClient.CreateAsync(new NexusConfig
        {
            BaseUrl = _server.Url!,
            ApiKey  = TestKeys.ServiceKey,
            Ttl     = TimeSpan.FromMinutes(5),
        }, ct);

        await client.EvaluateABAsync(["exp_1"], "user-1", null, ct);
        await client.SetSecretAsync("my_secret", "val", ct);
        await client.DeleteSecretAsync("my_secret", ct);
        await client.DeleteSecretVersionAsync("my_secret", 2, ct);
        client.ConnectStream();

        Assert.True(streamGate.Wait(TimeSpan.FromSeconds(5), ct), "Expected SSE stream request");
        Assert.Equal(expected, streamSdkHeader);

        var entries = _server.LogEntries.ToList();
        AssertHeaderOnPath(entries, "/v1/sync", "GET", expected);
        AssertHeaderOnPath(entries, "/v1/flags/evaluate-ab", "POST", expected);
        AssertHeaderOnPath(entries, "/v1/secrets", "POST", expected);
        var deleteEntries = entries.Where(e =>
            string.Equals(e.RequestMessage?.Path, "/v1/secrets/my_secret", StringComparison.Ordinal)
            && string.Equals(e.RequestMessage?.Method, "DELETE", StringComparison.OrdinalIgnoreCase)).ToList();
        Assert.Equal(2, deleteEntries.Count);
        foreach (var entry in deleteEntries)
        {
            Assert.NotNull(entry.RequestMessage?.Headers);
            Assert.True(entry.RequestMessage.Headers.TryGetValue(NexusClient.HeaderSdk, out var headerValues));
            Assert.Equal(expected, headerValues.Single());
        }
    }

    [Fact]
    public async Task TokenExchange_SendsSdkHeader_AndImdsDoesNot()
    {
        var ct = TestContext.Current.CancellationToken;
        var expected = NexusClient.SdkHeaderValue;

        using var imdsServer = WireMockServer.Start();
        imdsServer.Given(Request.Create().WithPath("/metadata/identity/oauth2/token").UsingGet())
            .RespondWith(Response.Create().WithStatusCode((int)HttpStatusCode.OK)
                .WithHeader("Content-Type", "application/json")
                .WithBody("""{"access_token":"imds-test-token"}"""));

        _server.Given(Request.Create().WithPath("/v1/auth/token-exchange").UsingPost())
            .RespondWith(Response.Create().WithStatusCode((int)HttpStatusCode.OK)
                .WithHeader("Content-Type", "application/json")
                .WithBody(JsonSerializer.Serialize(new
                {
                    session_token = "sess-1",
                    token_type    = "Bearer",
                    expires_in    = 3600,
                    service_kind  = "backend",
                    wif_provider  = "custom",
                })));

        _server.Given(Request.Create().WithPath("/v1/sync").UsingGet())
            .RespondWith(Response.Create().WithStatusCode((int)HttpStatusCode.OK)
                .WithHeader("Content-Type", "application/json")
                .WithBody(SyncFixtures.Load("backend-sync-secret-key.json")));

        await using var client = await NexusClient.CreateAsync(new NexusConfig
        {
            BaseUrl = _server.Url!,
            Ttl     = TimeSpan.FromMinutes(5),
            Wif     = new WifConfig
            {
                Enabled          = true,
                CredentialSource = new StubOidcSource("test-oidc-jwt"),
            },
        }, ct);

        AssertHeaderOnPath(_server.LogEntries.ToList(), "/v1/auth/token-exchange", "POST", expected);

        // Verify WifTokenSources IMDS call does not carry X-Nexus-SDK.
        var fetchAzureToken = WifTokenSources.AzureImdsAt(
            imdsServer.Url + "/metadata/identity/oauth2/token",
            "api://westyx-nexus");
        var azureToken = await fetchAzureToken(ct);
        Assert.False(string.IsNullOrEmpty(azureToken));
        var imdsEntry = Assert.Single(imdsServer.LogEntries);
        Assert.False(imdsEntry.RequestMessage?.Headers?.ContainsKey(NexusClient.HeaderSdk) ?? false);
    }

    private static void AssertHeaderOnPath(
        IReadOnlyList<WireMock.Logging.ILogEntry> entries,
        string path,
        string method,
        string expected)
    {
        var entry = entries.FirstOrDefault(e =>
            string.Equals(e.RequestMessage?.Path, path, StringComparison.Ordinal)
            && string.Equals(e.RequestMessage?.Method, method, StringComparison.OrdinalIgnoreCase));
        Assert.NotNull(entry?.RequestMessage?.Headers);
        Assert.True(entry.RequestMessage.Headers.TryGetValue(NexusClient.HeaderSdk, out var values));
        Assert.Equal(expected, values.Single());
    }
}
