using System.Net;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;
using Westyx.Nexus;
using Xunit;

namespace WestyxNexus.Tests;

/// <summary>
/// Disposal against work that is still running: background syncs, session refreshes
/// and the stream must be cancelled and awaited, and nothing may reach the disk or a
/// disposed primitive after <see cref="NexusClient.DisposeAsync"/> returns.
/// </summary>
public sealed class NexusLifecycleTests : IDisposable
{
    private const string CertV1 = "cert-value-one";
    private const string CertV2 = "cert-value-two";

    private readonly WireMockServer _server = WireMockServer.Start();

    public void Dispose() => _server.Stop();

    private void StubSync(string? fileSecret, TimeSpan? delay = null)
    {
        Dictionary<string, object> secrets = fileSecret is null
            ? []
            : new()
            {
                ["tls.key"] = new { value = fileSecret, version = 1, type = "file", source = "service" },
            };
        var response = Response.Create().WithStatusCode((int)HttpStatusCode.OK)
            .WithHeader("Content-Type", "application/json")
            .WithBodyAsJson(new
            {
                synced_at    = "2026-11-25T10:00:00Z",
                key_type     = "sk",
                service_kind = "backend",
                configs      = new Dictionary<string, object> { ["app.debug"] = new { value = true, source = "service" } },
                secrets,
            });
        if (delay is { } d) response = response.WithDelay(d);
        _server.Given(Request.Create().WithPath("/v1/sync").UsingGet()).RespondWith(response);
    }

    private Task<NexusClient> ClientAsync(TimeProvider? time = null, HttpClient? http = null, ILoggerFactory? logs = null)
        => NexusClient.CreateAsync(new NexusConfig
        {
            BaseUrl       = _server.Url!,
            ApiKey        = TestKeys.ServiceKey,
            Ttl           = TimeSpan.FromMinutes(1),
            TimeProvider  = time,
            HttpClient    = http,
            LoggerFactory = logs,
        }, TestContext.Current.CancellationToken);

    private static string Hash16(string value)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value)))[..16].ToLowerInvariant();

    [Fact]
    public async Task DisposeAsyncDuringAnInFlightSyncLeavesNoSecretOnDisk()
    {
        var ct = TestContext.Current.CancellationToken;
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        StubSync(fileSecret: null);
        var client = await ClientAsync(time);

        _server.ResetMappings();
        StubSync(CertV1);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.BeforeMaterialiseForTests = async _ =>
        {
            entered.TrySetResult();
            await release.Task.ConfigureAwait(false);
        };

        time.Advance(TimeSpan.FromMinutes(2));
        client.GetConfig("app.debug");
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);

        var disposing = client.DisposeAsync().AsTask();
        release.TrySetResult();
        await disposing.WaitAsync(TimeSpan.FromSeconds(5), ct);

        Assert.Null(client.SecretDirectoryForTests);
        Assert.Equal(0, client.SecretDirectoriesCreatedForTests);
    }

    [Fact]
    public async Task DisposeAsyncCancelsAPendingBackgroundSyncOnAConsumerHttpClient()
    {
        var ct = TestContext.Current.CancellationToken;
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        using var http = new HttpClient();
        StubSync(fileSecret: null);
        var client = await ClientAsync(time, http);

        _server.ResetMappings();
        StubSync(CertV1, delay: TimeSpan.FromSeconds(2));
        time.Advance(TimeSpan.FromMinutes(2));
        client.GetConfig("app.debug");
        // WireMock logs a request only after its delayed response, so this cannot poll the log.
        await Task.Delay(TimeSpan.FromMilliseconds(300), ct);

        var started = DateTimeOffset.UtcNow;
        await client.DisposeAsync();
        Assert.True(DateTimeOffset.UtcNow - started < TimeSpan.FromSeconds(1.5), "DisposeAsync waited for the delayed response");

        await Task.Delay(TimeSpan.FromSeconds(2.5), ct);
        Assert.Equal(0, client.SecretDirectoriesCreatedForTests);
    }

    [Fact]
    public async Task DisposeAsyncThatOutlivesItsBoundDisposesNothingShared()
    {
        var ct = TestContext.Current.CancellationToken;
        var time = new FakeTimeProvider(DateTimeOffset.UtcNow);
        var logs = new CapturingLoggerProvider();
        using var factory = LoggerFactory.Create(b => b.AddProvider(logs).SetMinimumLevel(LogLevel.Trace));
        StubSync(fileSecret: null);
        var client = await ClientAsync(time, logs: factory);
        client.DisposeDrainTimeout = TimeSpan.FromMilliseconds(100);

        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        client.BeforeMaterialiseForTests = async _ =>
        {
            entered.TrySetResult();
            await release.Task.ConfigureAwait(false);
        };
        time.Advance(TimeSpan.FromMinutes(2));
        client.GetConfig("app.debug");
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(5), ct);

        await client.DisposeAsync();
        Assert.True(client.ActiveOperationsForTests > 0, "the drain completed while the sync was still blocked");

        release.TrySetResult();
        await Wait.UntilAsync(() => client.ActiveOperationsForTests == 0, "the outliving sync to finish", ct);
        Assert.DoesNotContain(logs.Records, r => r.Exception is ObjectDisposedException);
    }

    [Fact]
    public async Task PublicMethodsThrowObjectDisposedAfterDispose()
    {
        var ct = TestContext.Current.CancellationToken;
        StubSync(fileSecret: null);
        var client = await ClientAsync();
        await client.DisposeAsync();
        var requests = _server.LogEntries.Count();

        await Assert.ThrowsAsync<ObjectDisposedException>(() => client.SyncAsync(ct));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => client.EvaluateABAsync(["f"], "u", null, ct));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => client.SetSecretAsync("k", "v", ct));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => client.DeleteSecretAsync("k", ct));
        await Assert.ThrowsAsync<ObjectDisposedException>(() => client.DeleteSecretVersionAsync("k", 1, ct));
        Assert.Throws<ObjectDisposedException>(client.ConnectStream);

        Assert.True(client.GetConfig("app.debug").found);
        Assert.False(client.GetFlag("nope"));
        Assert.Equal(requests, _server.LogEntries.Count());
    }

    [Fact]
    public async Task RotatingAFileSecretKeepsTheOldFileWhenTheNewWriteFails()
    {
        var ct = TestContext.Current.CancellationToken;
        StubSync(CertV1);
        await using var client = await ClientAsync();
        var oldPath = client.GetSecretFilePath("tls.key");
        Assert.NotNull(oldPath);

        // A directory at the next path makes the exclusive create fail.
        var newPath = Path.Combine(client.SecretDirectoryForTests!, $"nexus-{Hash16("tls.key")}-{Hash16(CertV2)}");
        Directory.CreateDirectory(newPath);
        _server.ResetMappings();
        StubSync(CertV2);
        await client.SyncAsync(ct);

        Assert.True(File.Exists(oldPath), "the previous file was deleted before its replacement existed");
        Assert.Equal(oldPath, client.GetSecretFilePath("tls.key"));
        Assert.Equal(CertV1, await File.ReadAllTextAsync(oldPath, ct));
    }

    [Fact]
    public async Task APrunedSecretDirectoryIsRecreatedWith0700()
    {
        var ct = TestContext.Current.CancellationToken;
        StubSync(CertV1);
        await using var client = await ClientAsync();
        var firstDir = client.SecretDirectoryForTests!;
        Directory.Delete(firstDir, recursive: true);

        _server.ResetMappings();
        StubSync(CertV2);
        await client.SyncAsync(ct);

        var path = client.GetSecretFilePath("tls.key");
        Assert.NotNull(path);
        Assert.True(File.Exists(path), "the file secret was not rewritten after its directory was pruned");
        Assert.Equal(CertV2, await File.ReadAllTextAsync(path, ct));
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
                File.GetUnixFileMode(Path.GetDirectoryName(path)!));
    }

    [Fact]
    public async Task DisposeWhileTheStreamIsConnectingDoesNotThrow()
    {
        StubSync(fileSecret: null);
        _server.Given(Request.Create().WithPath("/v1/stream").UsingGet())
            .RespondWith(Response.Create().WithStatusCode(200)
                .WithHeader("Content-Type", "text/event-stream")
                .WithBody(": keepalive\n\n").WithDelay(TimeSpan.FromMilliseconds(20)));

        var unobserved = 0;
        void OnUnobserved(object? s, UnobservedTaskExceptionEventArgs e) => Interlocked.Increment(ref unobserved);
        TaskScheduler.UnobservedTaskException += OnUnobserved;
        try
        {
            for (var i = 0; i < 50; i++)
            {
                var client = await ClientAsync();
                client.ConnectStream();
                if (i % 2 == 0) client.Dispose();
                else await client.DisposeAsync();
            }
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
        }
        finally
        {
            TaskScheduler.UnobservedTaskException -= OnUnobserved;
        }

        Assert.Equal(0, unobserved);
    }
}
