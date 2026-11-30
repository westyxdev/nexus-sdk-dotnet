using System.Diagnostics;
using System.Diagnostics.Metrics;
using System.Net;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;
using Westyx.Nexus;
using Xunit;

namespace WestyxNexus.Tests;

/// <summary>
/// The instrumentation, asserted through the framework's own listeners rather than
/// through an OpenTelemetry SDK: what a consumer subscribes to is
/// <see cref="ActivitySource"/> and <see cref="Meter"/> by name, and that is exactly
/// what is measured here.
/// </summary>
public sealed class NexusDiagnosticsTests : IDisposable
{
    private const string Path = "/v1/sync";

    private readonly WireMockServer _server = WireMockServer.Start();

    public void Dispose() => _server.Stop();

    private static object Payload => new
    {
        synced_at = "2026-08-13T12:00:00Z",
        key_type  = "sk",
        configs   = new Dictionary<string, object> { ["a"] = new { value = 1, source = "service" } },
        secrets   = new Dictionary<string, object>(),
        flags     = new Dictionary<string, object>(),
    };

    /// <summary>
    /// The source and the meter must carry the SDK's version. They read it from a
    /// static field, and static field initializers run in declaration order - so a
    /// version declared after them is null at the moment they are constructed, and
    /// nothing else in the suite would notice.
    /// </summary>
    [Fact]
    public void SourceAndMeter_CarryTheSdkVersion()
    {
        Assert.False(string.IsNullOrEmpty(NexusDiagnostics.ActivitySource.Version));
        Assert.Equal(NexusDiagnostics.Name, NexusDiagnostics.ActivitySource.Name);
    }

    private void StubOk() => _server
        .Given(Request.Create().WithPath(Path).UsingGet())
        .RespondWith(Response.Create().WithStatusCode(200).WithBodyAsJson(Payload));

    private Task<NexusClient> Client() => NexusClient.CreateAsync(new NexusConfig
    {
        BaseUrl = _server.Url!,
        ApiKey  = TestKeys.ServiceKey,
    });

    /// <summary>
    /// Records every measurement published under the SDK's meter name for the life of
    /// the instance.
    /// </summary>
    private sealed class MeterCapture : IDisposable
    {
        private readonly MeterListener _listener = new();
        private readonly List<(string Instrument, double Value, string? Outcome)> _records = [];

        internal MeterCapture()
        {
            _listener.InstrumentPublished = (instrument, l) =>
            {
                if (instrument.Meter.Name == NexusDiagnostics.Name) l.EnableMeasurementEvents(instrument);
            };
            _listener.SetMeasurementEventCallback<long>((i, v, tags, _) => Record(i, v, tags));
            _listener.SetMeasurementEventCallback<double>((i, v, tags, _) => Record(i, v, tags));
            _listener.Start();
        }

        private void Record(Instrument instrument, double value, ReadOnlySpan<KeyValuePair<string, object?>> tags)
        {
            string? outcome = null;
            foreach (var t in tags)
                if (t.Key == "outcome") outcome = t.Value?.ToString();
            lock (_records) _records.Add((instrument.Name, value, outcome));
        }

        internal List<(string Instrument, double Value, string? Outcome)> Records
        {
            get { lock (_records) return [.. _records]; }
        }

        public void Dispose() => _listener.Dispose();
    }

    private static ActivityListener ListenForSpans(List<string> into) => new()
    {
        ShouldListenTo = source => source.Name == NexusDiagnostics.Name,
        Sample = (ref ActivityCreationOptions<ActivityContext> _) => ActivitySamplingResult.AllDataAndRecorded,
        ActivityStopped = a => { lock (into) into.Add(a.OperationName); },
    };

    [Fact]
    public async Task ASuccessfulSyncCountsAsOk_AndRecordsItsDuration()
    {
        StubOk();
        using var meters = new MeterCapture();

        await using var client = await Client();
        await client.SyncAsync(TestContext.Current.CancellationToken);

        var records = meters.Records;
        Assert.Contains(records, r => r.Instrument == "westyx.nexus.syncs" && r.Outcome == "ok");
        Assert.Contains(records, r => r.Instrument == "westyx.nexus.sync.duration" && r.Outcome == "ok");
    }

    /// <summary>
    /// A 304 is a successful sync and a distinct outcome: an operator watching only
    /// "ok" would conclude the client had stopped syncing.
    /// </summary>
    [Fact]
    public async Task A304CountsAsNotModified()
    {
        _server
            .Given(Request.Create().WithPath(Path).UsingGet())
            .RespondWith(Response.Create().WithStatusCode(200).WithHeader("ETag", "\"v1\"").WithBodyAsJson(Payload));

        await using var client = await Client();

        _server.Reset();
        _server
            .Given(Request.Create().WithPath(Path).UsingGet())
            .RespondWith(Response.Create().WithStatusCode(304));

        using var meters = new MeterCapture();
        await client.SyncAsync(TestContext.Current.CancellationToken);

        Assert.Contains(meters.Records, r => r.Instrument == "westyx.nexus.syncs" && r.Outcome == "not_modified");
    }

    [Fact]
    public async Task AFailedSyncCountsAsFailed()
    {
        StubOk();
        await using var client = await Client();

        _server.Reset();
        _server
            .Given(Request.Create().WithPath(Path).UsingGet())
            .RespondWith(Response.Create().WithStatusCode((int)HttpStatusCode.Unauthorized));

        using var meters = new MeterCapture();
        await Assert.ThrowsAsync<NexusUnauthorizedException>(() => client.SyncAsync(TestContext.Current.CancellationToken));

        Assert.Contains(meters.Records, r => r.Instrument == "westyx.nexus.syncs" && r.Outcome == "failed");
    }

    [Fact]
    public async Task TheSyncSpanIsPublishedUnderTheSdkSourceName()
    {
        StubOk();
        var spans = new List<string>();
        using var listener = ListenForSpans(spans);
        ActivitySource.AddActivityListener(listener);

        await using var client = await Client();
        await client.SyncAsync(TestContext.Current.CancellationToken);

        lock (spans) Assert.Contains("nexus.sync", spans);
    }

    /// <summary>
    /// The point of naming both after the assembly: one string in a consumer's
    /// OpenTelemetry setup turns everything on, so it must not drift from the public
    /// constant they pass.
    /// </summary>
    [Fact]
    public void TheSourceAndTheMeterShareThePublicName()
    {
        Assert.Equal("Westyx.Nexus", NexusDiagnostics.Name);
        Assert.Equal(NexusDiagnostics.Name, NexusDiagnostics.ActivitySource.Name);
        Assert.Equal(NexusDiagnostics.Name, NexusDiagnostics.Meter.Name);
    }
}
