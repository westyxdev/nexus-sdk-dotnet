using System.Text.Json;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;
using Westyx.Nexus;
using Xunit;

namespace WestyxNexus.Tests;

/// <summary>
/// HTTP-level tests for the three secret-write methods - <see cref="NexusClient.SetSecretAsync"/>,
/// <see cref="NexusClient.DeleteSecretAsync"/> and <see cref="NexusClient.DeleteSecretVersionAsync"/> -
/// covering request construction and the full status-to-exception mapping. A public
/// key never reaches the code under test here - the guard throws before the request
/// body is built - which is why these tests use a service key.
/// </summary>
public sealed class NexusSecretWriteTests : IDisposable
{
    private const string SyncPath = "/v1/sync";
    private const string SecretsPath = "/v1/secrets";

    private readonly WireMockServer _server = WireMockServer.Start();

    public void Dispose() => _server.Stop();

    // A wxs_ service key syncs as a non-public "sk" key, so the public-key guard
    // at the top of each write method is not tripped and the request is sent.
    private static object SkSyncPayload() => new
    {
        synced_at = "2026-04-26T14:00:00Z",
        key_type = "sk",
        service_kind = "backend",
        configs = new Dictionary<string, object>(),
        secrets = new Dictionary<string, object>(),
        flags = new Dictionary<string, object>(),
    };

    private void StubSync() =>
        _server.Given(Request.Create().WithPath(SyncPath).UsingGet())
               .RespondWith(Response.Create()
                   .WithStatusCode(200)
                   .WithHeader("Content-Type", "application/json")
                   .WithBodyAsJson(SkSyncPayload()));

    private Task<NexusClient> CreateSecretClientAsync()
    {
        StubSync();
        return NexusClient.CreateAsync(new NexusConfig
        {
            BaseUrl = _server.Url!,
            ApiKey = TestKeys.ServiceKey,
            Ttl = TimeSpan.FromMinutes(5),
        });
    }

    // ── SetSecretAsync ───────────────────────────────────────────────────────

    [Fact]
    public async Task SetSecret_Success_PostsKeyValueAndAuthHeader()
    {
        // The stub only matches when the auth header is present, so a match is
        // itself the proof that ApplyAuth ran - a missing header would fall
        // through to WireMock's default 404 and surface as NexusNotFoundException.
        _server.Given(Request.Create().WithPath(SecretsPath).UsingPost()
                .WithHeader("X-Nexus-API-Key", TestKeys.ServiceKey))
               .RespondWith(Response.Create().WithStatusCode(201)); // 201 Created is the success status

        await using var client = await CreateSecretClientAsync();

        await client.SetSecretAsync("db-password", "s3cr3t", TestContext.Current.CancellationToken);

        var entries = _server.LogEntries
            .Where(e => e.RequestMessage!.AbsolutePath == SecretsPath && e.RequestMessage!.Method == "POST")
            .ToList();
        Assert.Single(entries);

        var body = entries[0].RequestMessage!.Body
                   ?? throw new InvalidOperationException("request body missing");
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;
        Assert.Equal("db-password", root.GetProperty("key").GetString());
        Assert.Equal("s3cr3t", root.GetProperty("value").GetString());
        // The SDK always writes text secrets; file secrets are written by the console.
        Assert.Equal("text", root.GetProperty("type").GetString());
    }

    [Theory]
    [InlineData(401, typeof(NexusUnauthorizedException))]
    [InlineData(402, typeof(NexusBillingException))]
    [InlineData(404, typeof(NexusNotFoundException))]
    [InlineData(429, typeof(NexusRateLimitedException))]
    [InlineData(500, typeof(NexusApiException))]
    public async Task SetSecret_MapsStatusToException(int status, Type expected)
    {
        _server.Given(Request.Create().WithPath(SecretsPath).UsingPost())
               .RespondWith(Response.Create().WithStatusCode(status));

        await using var client = await CreateSecretClientAsync();

        var ex = await Assert.ThrowsAsync(expected,
            () => client.SetSecretAsync("k", "v", TestContext.Current.CancellationToken));

        // The catch-all NexusApiException names the offending status in its message.
        if (status == 500)
            Assert.Contains("500", ex.Message);
    }

    // ── DeleteSecretAsync ────────────────────────────────────────────────────

    [Fact]
    public async Task DeleteSecret_Success_EncodesKeyInPath()
    {
        _server.Given(Request.Create().WithPath($"{SecretsPath}/*").UsingDelete())
               .RespondWith(Response.Create().WithStatusCode(200)); // 200 OK is success

        await using var client = await CreateSecretClientAsync();

        await client.DeleteSecretAsync("a/b c", TestContext.Current.CancellationToken);

        var entry = Assert.Single(_server.LogEntries, e => e.RequestMessage!.Method == "DELETE");
        var rm = entry.RequestMessage!;
        // The '/' in the key is percent-encoded on the wire, so a key can never be
        // split into extra path segments (no traversal / segment injection).
        Assert.Contains("a%2Fb", rm.Url);
        // ...and the encoded segment decodes back to exactly the requested key.
        Assert.Equal($"{SecretsPath}/a/b c", rm.AbsolutePath);
    }

    [Theory]
    [InlineData(401, typeof(NexusUnauthorizedException))]
    [InlineData(402, typeof(NexusBillingException))]
    [InlineData(404, typeof(NexusNotFoundException))]
    [InlineData(429, typeof(NexusRateLimitedException))]
    [InlineData(500, typeof(NexusApiException))]
    public async Task DeleteSecret_MapsStatusToException(int status, Type expected)
    {
        _server.Given(Request.Create().WithPath($"{SecretsPath}/*").UsingDelete())
               .RespondWith(Response.Create().WithStatusCode(status));

        await using var client = await CreateSecretClientAsync();

        var ex = await Assert.ThrowsAsync(expected,
            () => client.DeleteSecretAsync("k", TestContext.Current.CancellationToken));

        if (status == 500)
            Assert.Contains("500", ex.Message);
    }

    // ── DeleteSecretVersionAsync ─────────────────────────────────────────────

    [Fact]
    public async Task DeleteSecretVersion_Success_EncodesKeyAndCarriesVersion()
    {
        _server.Given(Request.Create().WithPath($"{SecretsPath}/*").UsingDelete())
               .RespondWith(Response.Create().WithStatusCode(200)); // 200 OK is success

        await using var client = await CreateSecretClientAsync();

        await client.DeleteSecretVersionAsync("a/b c", 7, TestContext.Current.CancellationToken);

        var entry = Assert.Single(_server.LogEntries, e => e.RequestMessage!.Method == "DELETE");
        var rm = entry.RequestMessage!;
        // Same key encoding as DeleteSecretAsync: the '/' is percent-encoded on the
        // wire and decodes back to the requested key server-side.
        Assert.Contains("a%2Fb", rm.Url);
        Assert.Equal($"{SecretsPath}/a/b c", rm.AbsolutePath);
        // The version travels as the ?version=N query parameter.
        Assert.Contains("version=7", rm.RawQuery);
    }

    [Theory]
    [InlineData(401, typeof(NexusUnauthorizedException))]
    [InlineData(402, typeof(NexusBillingException))]
    [InlineData(404, typeof(NexusNotFoundException))]
    [InlineData(429, typeof(NexusRateLimitedException))]
    [InlineData(500, typeof(NexusApiException))]
    public async Task DeleteSecretVersion_MapsStatusToException(int status, Type expected)
    {
        _server.Given(Request.Create().WithPath($"{SecretsPath}/*").UsingDelete())
               .RespondWith(Response.Create().WithStatusCode(status));

        await using var client = await CreateSecretClientAsync();

        var ex = await Assert.ThrowsAsync(expected,
            () => client.DeleteSecretVersionAsync("k", 1, TestContext.Current.CancellationToken));

        if (status == 500)
            Assert.Contains("500", ex.Message);
    }
}
