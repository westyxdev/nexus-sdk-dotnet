using System.Diagnostics;
using Westyx.Nexus;
using Xunit;

namespace WestyxNexus.Tests;

/// <summary>
/// Token and credential files are read once, from one handle, up to a cap: no
/// length-then-read race, no unbounded read from a FIFO or a growing file, and no
/// path that resolves against the working directory.
/// </summary>
public sealed class BoundedFileReaderTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"nexus-bounded-{Guid.NewGuid():N}");

    public BoundedFileReaderTests() => Directory.CreateDirectory(_dir);

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public async Task AFileGrowingPastTheCapIsRefused()
    {
        var path = Path.Combine(_dir, "token");
        await File.WriteAllTextAsync(path, new string('a', 70 * 1024), TestContext.Current.CancellationToken);

        var ex = await Assert.ThrowsAsync<NexusWifNotConfiguredException>(
            () => WifTokenSources.Kubernetes(path)(TestContext.Current.CancellationToken));

        Assert.Contains("65536", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ATokenWithinTheCapIsReadAndTrimmed()
    {
        var path = Path.Combine(_dir, "token");
        await File.WriteAllTextAsync(path, "﻿eyJ.token.sig\n", TestContext.Current.CancellationToken);

        Assert.Equal("eyJ.token.sig", await WifTokenSources.Kubernetes(path)(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ARelativeTokenPathIsRefused()
    {
        var ex = await Assert.ThrowsAsync<NexusWifNotConfiguredException>(
            () => WifTokenSources.Kubernetes("relative/token")(TestContext.Current.CancellationToken));

        Assert.Contains("fully qualified", ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void ADevCredentialsPathWithAnotherFileNameIsRefused()
    {
        var path = Path.Combine(_dir, "other.json");
        File.WriteAllText(path, """{"version":1,"credentials":[]}""");

        var ex = Assert.Throws<NexusWifNotConfiguredException>(() => DevCredentialsFile.Read(path));

        Assert.Contains(WifDeveloper.FileName, ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void AnOversizedDevCredentialsFileIsRefused()
    {
        var path = Path.Combine(_dir, WifDeveloper.FileName);
        File.WriteAllText(path, "{\"version\":1,\"pad\":\"" + new string('x', 1024 * 1024 + 10) + "\"}");

        Assert.Throws<NexusWifNotConfiguredException>(() => DevCredentialsFile.Read(path));
    }

    [Fact]
    public async Task AFifoTokenPathDoesNotHangPastTheCap()
    {
        if (OperatingSystem.IsWindows()) return;
        var ct = TestContext.Current.CancellationToken;
        var fifo = Path.Combine(_dir, "fifo");
        using (var mkfifo = Process.Start("mkfifo", fifo))
            await mkfifo.WaitForExitAsync(ct);

        using var writerStop = new CancellationTokenSource();
        var writer = Task.Run(async () =>
        {
            try
            {
                await using var w = new FileStream(fifo, FileMode.Open, FileAccess.Write);
                var chunk = new byte[16 * 1024];
                Array.Fill(chunk, (byte)'a');
                while (!writerStop.IsCancellationRequested)
                    await w.WriteAsync(chunk, writerStop.Token);
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException) { /* the reader closing is the expected end */ }
        }, ct);

        var read = WifTokenSources.Kubernetes(fifo)(ct);
        var finished = await Task.WhenAny(read, Task.Delay(TimeSpan.FromSeconds(2), ct));
        await writerStop.CancelAsync();

        Assert.Same(read, finished);
        await Assert.ThrowsAsync<NexusWifNotConfiguredException>(() => read);
        await writer.WaitAsync(TimeSpan.FromSeconds(5), ct);
    }
}
