using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;
using Westyx.Nexus;
using Xunit;

namespace WestyxNexus.Tests;

/// <summary>
/// Regressions for two defects in how file-type secrets are materialised on disk.
/// Both were found by the multi-target build: running the net8 and net10 test
/// legs concurrently made an existing test fail intermittently, because the two
/// processes were fighting over the same temp file.
/// </summary>
public sealed class NexusFileSecretIsolationTests : IDisposable
{
    private const string TestSKKey = TestKeys.ServiceKey;
    private const string CertBody  = "-----BEGIN CERT-----\nshared-value\n-----END CERT-----\n";

    private readonly WireMockServer _server;

    public NexusFileSecretIsolationTests() => _server = WireMockServer.Start();

    public void Dispose() => _server.Stop();

    private void StubCert()
    {
        _server
            .Given(Request.Create().WithPath("/v1/sync").UsingGet())
            .RespondWith(Response.Create()
                .WithStatusCode(200)
                .WithHeader("Content-Type", "application/json")
                .WithBodyAsJson(new
                {
                    synced_at = "2026-07-27T10:00:00Z",
                    key_type  = "sk",
                    kind      = "backend",
                    secrets   = new Dictionary<string, object>
                    {
                        ["tls.cert"] = new { value = CertBody, version = 1, type = "file", source = "service" },
                    },
                }));
    }

    private Task<NexusClient> CreateClientAsync() => NexusClient.CreateAsync(new NexusConfig
    {
        BaseUrl = _server.Urls[0],
        ApiKey  = TestSKKey,
    });

    // A path derived only from key and value would collide between two clients
    // holding the same secret, and the first disposed would delete the other's file.
    [Fact]
    public async Task TwoClients_SameSecret_DoNotShareOrDeleteEachOthersFile()
    {
        StubCert();

        var first  = await CreateClientAsync();
        await using var second = await CreateClientAsync();

        var firstPath  = first.GetSecretFilePath("tls.cert");
        var secondPath = second.GetSecretFilePath("tls.cert");

        Assert.NotNull(firstPath);
        Assert.NotNull(secondPath);
        Assert.NotEqual(firstPath, secondPath);
        Assert.True(File.Exists(firstPath));
        Assert.True(File.Exists(secondPath));

        // Disposing one must leave the other's file intact.
        await first.DisposeAsync();

        Assert.False(File.Exists(firstPath), "the disposed client must clean up its own file");
        Assert.True(File.Exists(secondPath), "a live client's secret file must survive another client's disposal");
        Assert.Equal(CertBody, await File.ReadAllTextAsync(secondPath!, TestContext.Current.CancellationToken));
    }

    // A file-type secret written with the default umask lands as 0644 in a shared
    // temp directory, i.e. readable by every local user on the machine.
    [Fact]
    public async Task FileSecret_IsWrittenOwnerReadableOnly()
    {
        if (OperatingSystem.IsWindows()) return; // no Unix mode to assert

        StubCert();
        await using var client = await CreateClientAsync();

        var path = client.GetSecretFilePath("tls.cert");
        Assert.NotNull(path);

        var mode = File.GetUnixFileMode(path!);

        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, mode);
        Assert.False(mode.HasFlag(UnixFileMode.GroupRead), "group must not be able to read a secret");
        Assert.False(mode.HasFlag(UnixFileMode.OtherRead), "other users must not be able to read a secret");
    }
}
