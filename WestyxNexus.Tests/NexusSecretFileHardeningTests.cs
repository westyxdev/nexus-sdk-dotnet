using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;
using Westyx.Nexus;
using Xunit;

namespace WestyxNexus.Tests;

/// <summary>
/// The on-disk contract for materialised file-type secrets: a per-client private
/// <c>0700</c> directory, exclusive <c>0600</c> creation, and removal on both
/// <c>Dispose</c> and process exit.
/// </summary>
public sealed class NexusSecretFileHardeningTests : IDisposable
{
    private const string TestSKKey = TestKeys.ServiceKey;
    private static readonly string CertBody = string.Concat("-----BEGIN ", "PRIVATE KEY-----\nhardening-value\n-----END ", "PRIVATE KEY-----\n");
    private static readonly UnixFileMode OwnerReadWrite = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    private readonly WireMockServer _server;

    public NexusSecretFileHardeningTests() => _server = WireMockServer.Start();

    public void Dispose() => _server.Stop();

    private void StubSync(bool withFileSecret)
    {
        var secrets = withFileSecret
            ? new Dictionary<string, object>
            {
                ["tls.key"] = new { value = CertBody, version = 1, type = "file", source = "service" },
            }
            : [];

        _server
            .Given(Request.Create().WithPath("/v1/sync").UsingGet())
            .RespondWith(Response.Create()
                .WithStatusCode(200)
                .WithHeader("Content-Type", "application/json")
                .WithBodyAsJson(new
                {
                    synced_at = "2026-08-05T10:00:00Z",
                    key_type  = "sk",
                    kind      = "backend",
                    secrets,
                }));
    }

    private Task<NexusClient> CreateClientAsync() => NexusClient.CreateAsync(new NexusConfig
    {
        BaseUrl = _server.Urls[0],
        ApiKey  = TestSKKey,
    });

    [Fact]
    public async Task FileSecret_LandsInsideAPrivatePerClientDirectory()
    {
        StubSync(withFileSecret: true);
        await using var client = await CreateClientAsync();

        var dir = client.SecretDirectoryForTests;
        Assert.NotNull(dir);
        Assert.StartsWith(Path.GetTempPath(), dir!);
        Assert.StartsWith("nexus-secrets-", Path.GetFileName(dir));

        var path = client.GetSecretFilePath("tls.key");
        Assert.NotNull(path);
        Assert.Equal(dir, Path.GetDirectoryName(path));

        if (!OperatingSystem.IsWindows())
            Assert.Equal(OwnerReadWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(dir!));
    }

    [Fact]
    public async Task ClientWithoutFileSecrets_CreatesNoDirectory()
    {
        StubSync(withFileSecret: false);
        await using var client = await CreateClientAsync();

        Assert.Null(client.SecretDirectoryForTests);
    }

    [Fact]
    public async Task Dispose_RemovesTheDirectoryAndItsRegistryEntry()
    {
        StubSync(withFileSecret: true);
        var client = await CreateClientAsync();

        var dir = client.SecretDirectoryForTests;
        Assert.NotNull(dir);
        Assert.True(Directory.Exists(dir));
        Assert.True(SecretDirectoryCleanup.IsRegistered(dir!));

        client.Dispose();

        Assert.False(Directory.Exists(dir));
        Assert.False(SecretDirectoryCleanup.IsRegistered(dir!));

        client.Dispose(); // idempotent
    }

    // The per-directory body, not the hook: draining the whole registry would delete
    // the directories of concurrently running tests.
    [Fact]
    public void ExitHook_RemovesADirectoryDisposeNeverReached()
    {
        var dir = Path.Combine(Path.GetTempPath(), "nexus-secrets-exithook-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "nexus-deadbeef-cafef00d"), "leftover");
        SecretDirectoryCleanup.Register(dir);

        Assert.True(SecretDirectoryCleanup.DeleteRegistered(dir));

        Assert.False(Directory.Exists(dir));
        Assert.False(SecretDirectoryCleanup.IsRegistered(dir));
        Assert.False(SecretDirectoryCleanup.DeleteRegistered(dir));
    }

    // The private directory means nothing can plant these in practice, so these
    // drive WriteSecretFile directly - it is the last line of defence.

    [Fact]
    public void WriteSecretFile_OnAFreshPath_LandsOwnerOnly()
    {
        if (OperatingSystem.IsWindows()) return;

        using var dir = new TempDir("fresh");
        var path = dir.File("nexus-target");

        NexusClient.WriteSecretFile(path, CertBody);

        Assert.Equal(CertBody, File.ReadAllText(path));
        Assert.Equal(OwnerReadWrite, File.GetUnixFileMode(path));
    }

    [Fact]
    public void WriteSecretFile_OverAPlantedWorldReadableFile_LandsOwnerOnly()
    {
        if (OperatingSystem.IsWindows()) return;

        using var dir = new TempDir("planted");
        var path = dir.File("nexus-target");
        File.WriteAllText(path, "attacker content");
        File.SetUnixFileMode(path, (UnixFileMode)Convert.ToInt32("644", 8));

        NexusClient.WriteSecretFile(path, CertBody);

        Assert.Equal(CertBody, File.ReadAllText(path));
        Assert.Equal(OwnerReadWrite, File.GetUnixFileMode(path));
    }

    [Fact]
    public void WriteSecretFile_OverALiveSymlink_DoesNotWriteThroughIt()
    {
        if (OperatingSystem.IsWindows()) return;

        using var dir = new TempDir("symlink");
        var victim = dir.File("victim");
        File.WriteAllText(victim, "victim original");
        var path = dir.File("nexus-target");
        File.CreateSymbolicLink(path, victim);

        NexusClient.WriteSecretFile(path, CertBody);

        Assert.Equal("victim original", File.ReadAllText(victim));
        Assert.Null(new FileInfo(path).LinkTarget);
        Assert.Equal(CertBody, File.ReadAllText(path));
    }

    // The worst shape: following the link would CREATE a file at a path the
    // attacker chose.
    [Fact]
    public void WriteSecretFile_OverADanglingSymlink_NeverMaterialisesTheTarget()
    {
        if (OperatingSystem.IsWindows()) return;

        using var dir = new TempDir("dangling");
        var wouldBeCreated = dir.File("attacker-chosen-destination");
        var path = dir.File("nexus-target");
        File.CreateSymbolicLink(path, wouldBeCreated);

        NexusClient.WriteSecretFile(path, CertBody);

        Assert.False(File.Exists(wouldBeCreated));
        Assert.Null(new FileInfo(path).LinkTarget);
        Assert.Equal(CertBody, File.ReadAllText(path));
        Assert.Equal(OwnerReadWrite, File.GetUnixFileMode(path));
    }

    private sealed class TempDir : IDisposable
    {
        private readonly string _path;
        public TempDir(string label) => _path = Directory.CreateTempSubdirectory($"nexus-test-{label}-").FullName;
        public string File(string name) => Path.Combine(_path, name);
        public void Dispose() => Directory.Delete(_path, recursive: true);
    }
}
