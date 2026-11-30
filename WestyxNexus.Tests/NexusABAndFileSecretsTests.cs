using System.Net;
using System.Text.Json;
using WireMock.Matchers;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;
using Westyx.Nexus;
using Xunit;

namespace WestyxNexus.Tests;

/// <summary>
/// Tests for two features added in this iteration:
///   1. <see cref="NexusClient.EvaluateABAsync"/> - POST /v1/flags/evaluate-ab
///   2. <c>file</c>-type secret handling - temp-file materialisation,
///      <see cref="NexusClient.GetSecretFilePath"/>, and cleanup on dispose.
/// </summary>
public sealed class NexusABAndFileSecretsTests : IDisposable
{
    private const string TestSKKey = TestKeys.ServiceKey;
    private const string SyncPath = "/v1/sync";
    private const string EvaluateAbPath = "/v1/flags/evaluate-ab";

    private readonly WireMockServer _server;

    public NexusABAndFileSecretsTests() => _server = WireMockServer.Start();
    public void Dispose() => _server.Stop();

    private static object SkSyncPayload(Dictionary<string, object>? secrets = null) => new
    {
        synced_at = "2026-04-26T14:00:00Z",
        key_type = "sk",
        service_kind = "backend",
        configs = new Dictionary<string, object>(),
        secrets = secrets ?? [],
        flags = new Dictionary<string, object>(),
    };

    private void StubSync(object payload)
    {
        _server.Given(Request.Create().WithPath(SyncPath).UsingGet())
               .RespondWith(Response.Create()
                   .WithStatusCode(200)
                   .WithHeader("Content-Type", "application/json")
                   .WithBodyAsJson(payload));
    }

    private Task<NexusClient> CreateClientAsync() =>
        NexusClient.CreateAsync(new NexusConfig
        {
            BaseUrl = _server.Url!,
            ApiKey = TestSKKey,
            Ttl = TimeSpan.FromMinutes(5),
        });

    // ── EvaluateABAsync ──────────────────────────────────────────────────────

    [Fact]
    public async Task EvaluateABAsync_Success_ReturnsResultsDictionary()
    {
        StubSync(SkSyncPayload());
        _server.Given(Request.Create().WithPath(EvaluateAbPath).UsingPost()
                .WithHeader("X-Nexus-API-Key", TestSKKey))
               .RespondWith(Response.Create()
                   .WithStatusCode(200)
                   .WithHeader("Content-Type", "application/json")
                   .WithBodyAsJson(new
                   {
                       results = new Dictionary<string, bool>
                       {
                           ["checkout-v2"] = true,
                           ["dark-mode"] = false,
                       },
                   }));

        await using var client = await CreateClientAsync();

        var results = await client.EvaluateABAsync(
            new[] { "checkout-v2", "dark-mode" },
            "user-abc",
            new Dictionary<string, string> { ["plan"] = "pro", ["country"] = "HU" }, TestContext.Current.CancellationToken);

        Assert.Equal(2, results.Count);
        Assert.True(results["checkout-v2"]);
        Assert.False(results["dark-mode"]);
    }

    [Fact]
    public async Task EvaluateABAsync_SendsExpectedRequestBody()
    {
        StubSync(SkSyncPayload());
        _server.Given(Request.Create().WithPath(EvaluateAbPath).UsingPost())
               .RespondWith(Response.Create()
                   .WithStatusCode(200)
                   .WithHeader("Content-Type", "application/json")
                   .WithBodyAsJson(new { results = new Dictionary<string, bool> { ["k"] = true } }));

        await using var client = await CreateClientAsync();

        _ = await client.EvaluateABAsync(
            new[] { "k" },
            "user-xyz",
            new Dictionary<string, string> { ["plan"] = "pro" }, TestContext.Current.CancellationToken);

        // Locate the recorded POST against /flags/evaluate-ab.
        var entries = _server.LogEntries
            .Where(e => e.RequestMessage!.AbsolutePath == EvaluateAbPath)
            .ToList();
        Assert.Single(entries);

        var body = entries[0].RequestMessage!.Body
                   ?? throw new InvalidOperationException("request body missing");
        using var doc = JsonDocument.Parse(body);
        var root = doc.RootElement;

        // keys must be an array containing "k"
        Assert.Equal(JsonValueKind.Array, root.GetProperty("keys").ValueKind);
        Assert.Equal("k", root.GetProperty("keys")[0].GetString());

        // user_id must match
        Assert.Equal("user-xyz", root.GetProperty("user_id").GetString());

        // attributes.plan must be "pro"
        Assert.Equal("pro", root.GetProperty("attributes").GetProperty("plan").GetString());
    }

    [Fact]
    public async Task EvaluateABAsync_403_ThrowsAddonNotAvailable()
    {
        StubSync(SkSyncPayload());
        _server.Given(Request.Create().WithPath(EvaluateAbPath).UsingPost())
               .RespondWith(Response.Create()
                   .WithStatusCode(403)
                   .WithHeader("Content-Type", "application/json")
                   .WithBody("{\"error\":\"ab_testing add-on not active\"}"));

        await using var client = await CreateClientAsync();

        await Assert.ThrowsAsync<NexusAbAddonNotAvailableException>(() =>
            client.EvaluateABAsync(
                new[] { "checkout-v2" },
                "user-abc",
                new Dictionary<string, string>(), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task EvaluateABAsync_401_ThrowsUnauthorized()
    {
        StubSync(SkSyncPayload());
        _server.Given(Request.Create().WithPath(EvaluateAbPath).UsingPost())
               .RespondWith(Response.Create().WithStatusCode(401));

        await using var client = await CreateClientAsync();

        await Assert.ThrowsAsync<NexusUnauthorizedException>(() =>
            client.EvaluateABAsync(
                new[] { "k" }, "u", new Dictionary<string, string>(), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task EvaluateABAsync_EmptyAttributes_AllowsNullDictionary()
    {
        StubSync(SkSyncPayload());
        _server.Given(Request.Create().WithPath(EvaluateAbPath).UsingPost())
               .RespondWith(Response.Create()
                   .WithStatusCode(200)
                   .WithHeader("Content-Type", "application/json")
                   .WithBodyAsJson(new { results = new Dictionary<string, bool> { ["k"] = false } }));

        await using var client = await CreateClientAsync();

        // attributes=null must be tolerated and serialised as {} (or omitted/empty).
        var results = await client.EvaluateABAsync(new[] { "k" }, "u", attributes: null!, TestContext.Current.CancellationToken);

        Assert.False(results["k"]);
    }

    // ── file-type secrets ────────────────────────────────────────────────────

    [Fact]
    public async Task GetSecretFilePath_FileSecret_WritesToTempFile()
    {
        const string fileSecretValue = "-----BEGIN CERT-----\nMIID...\n-----END CERT-----\n";
        var secrets = new Dictionary<string, object>
        {
            ["tls.cert"] = new { value = fileSecretValue, version = 1, type = "file", source = "service" },
            ["api.token"] = new { value = "plain-text-secret",     version = 2, type = "text", source = "service" },
        };
        StubSync(SkSyncPayload(secrets));

        await using var client = await CreateClientAsync();

        var path = client.GetSecretFilePath("tls.cert");
        Assert.NotNull(path);
        Assert.True(File.Exists(path));

        var contentOnDisk = await File.ReadAllTextAsync(path!, TestContext.Current.CancellationToken);
        Assert.Equal(fileSecretValue, contentOnDisk);

        // The key name is hashed, never in the path: a secret's name must not be
        // readable from a directory listing.
        Assert.StartsWith(Path.GetTempPath(), path);
        Assert.StartsWith("nexus-", Path.GetFileName(path));
        Assert.DoesNotContain("tls.cert", Path.GetFileName(path));
    }

    [Fact]
    public async Task GetSecretFilePath_TextSecret_ReturnsNull()
    {
        var secrets = new Dictionary<string, object>
        {
            ["api.token"] = new { value = "plain-text-secret", version = 1, type = "text", source = "service" },
        };
        StubSync(SkSyncPayload(secrets));

        await using var client = await CreateClientAsync();

        Assert.Null(client.GetSecretFilePath("api.token"));
    }

    [Fact]
    public async Task GetSecretFilePath_MissingKey_ReturnsNull()
    {
        StubSync(SkSyncPayload());

        await using var client = await CreateClientAsync();

        Assert.Null(client.GetSecretFilePath("does.not.exist"));
    }

    [Fact]
    public async Task GetSecret_FileSecret_StillReturnsRawValue()
    {
        const string fileSecretValue = "raw-file-bytes";
        var secrets = new Dictionary<string, object>
        {
            ["tls.cert"] = new { value = fileSecretValue, version = 1, type = "file", source = "service" },
        };
        StubSync(SkSyncPayload(secrets));

        await using var client = await CreateClientAsync();

        var value = client.GetSecret("tls.cert");
        Assert.Equal(fileSecretValue, value);
    }

    [Fact]
    public async Task FileSecret_ChangedValue_RewritesAndOldFileDeleted()
    {
        // Initial sync: tls.cert = "v1".
        var first = new Dictionary<string, object>
        {
            ["tls.cert"] = new { value = "v1-content", version = 1, type = "file", source = "service" },
        };
        StubSync(SkSyncPayload(first));

        await using var client = await CreateClientAsync();
        var oldPath = client.GetSecretFilePath("tls.cert");
        Assert.NotNull(oldPath);
        Assert.True(File.Exists(oldPath));
        Assert.Equal("v1-content", await File.ReadAllTextAsync(oldPath!, TestContext.Current.CancellationToken));

        // Server now returns a new value - explicit sync.
        _server.Reset();
        var second = new Dictionary<string, object>
        {
            ["tls.cert"] = new { value = "v2-content", version = 2, type = "file", source = "service" },
        };
        StubSync(SkSyncPayload(second));

        await client.SyncAsync(TestContext.Current.CancellationToken);

        var newPath = client.GetSecretFilePath("tls.cert");
        Assert.NotNull(newPath);
        Assert.NotEqual(oldPath, newPath); // hash differs → new path
        Assert.True(File.Exists(newPath));
        Assert.Equal("v2-content", await File.ReadAllTextAsync(newPath!, TestContext.Current.CancellationToken));

        // The old hash-named file must be cleaned up.
        Assert.False(File.Exists(oldPath), "old hashed temp file should be removed after value change");
    }

    [Fact]
    public async Task FileSecret_UnchangedValue_PathStableNoRewrite()
    {
        var secrets = new Dictionary<string, object>
        {
            ["tls.cert"] = new { value = "stable-content", version = 1, type = "file", source = "service" },
        };
        StubSync(SkSyncPayload(secrets));

        await using var client = await CreateClientAsync();

        var pathBefore = client.GetSecretFilePath("tls.cert");
        Assert.NotNull(pathBefore);
        var mtimeBefore = File.GetLastWriteTimeUtc(pathBefore!);

        await Task.Delay(50, TestContext.Current.CancellationToken); // ensure mtime resolution distinguishes a rewrite

        // Same payload - another explicit sync must NOT re-write the file.
        await client.SyncAsync(TestContext.Current.CancellationToken);

        var pathAfter = client.GetSecretFilePath("tls.cert");
        Assert.Equal(pathBefore, pathAfter);
        Assert.Equal(mtimeBefore, File.GetLastWriteTimeUtc(pathAfter!));
    }

    [Fact]
    public async Task FileSecret_Dispose_DeletesAllTempFiles()
    {
        var secrets = new Dictionary<string, object>
        {
            ["tls.cert"]  = new { value = "cert-bytes", version = 1, type = "file", source = "service" },
            ["api.key"]   = new { value = "key-bytes",  version = 1, type = "file", source = "service" },
            ["api.token"] = new { value = "plain",      version = 1, type = "text", source = "service" },
        };
        StubSync(SkSyncPayload(secrets));

        string? p1, p2;
        await using (var client = await CreateClientAsync())
        {
            p1 = client.GetSecretFilePath("tls.cert");
            p2 = client.GetSecretFilePath("api.key");
            Assert.True(File.Exists(p1));
            Assert.True(File.Exists(p2));
        }

        Assert.False(File.Exists(p1), "tls.cert temp file should be deleted on dispose");
        Assert.False(File.Exists(p2), "api.key temp file should be deleted on dispose");
    }
}
