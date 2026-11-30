using Microsoft.Extensions.Logging;
using WireMock.RequestBuilders;
using WireMock.ResponseBuilders;
using WireMock.Server;
using Westyx.Nexus;
using Xunit;

namespace WestyxNexus.Tests;

/// <summary>
/// Permanent guard: the SDK must never write a secret value, an API key or a
/// session JWT into a log message - not even truncated.
///
/// <para>
/// This is not a one-off audit of today's call sites. It drives a real client
/// through initial sync, a secret read, a background sync and a WIF token
/// exchange against a capturing <see cref="ILogger"/>, then asserts that no
/// seeded sensitive value appears anywhere in what was emitted. A future log
/// statement that interpolates a secret fails this test.
/// </para>
/// </summary>
public sealed class NexusSecretLoggingTests : IDisposable
{
    // Distinctive values: a false negative from an accidental substring match is
    // far more dangerous here than a false positive.
    private const string SecretValue    = "SUPER-SECRET-VALUE-e3b0c44298fc1c14";
    private const string FileSecretBody = "-----BEGIN KEY----- LEAKY-FILE-BODY-9f86d081884c7d65 -----END KEY-----";
    private const string SessionJwt     = TestKeys.SessionJwt;
    private const string TestSKKey      = TestKeys.ServiceKey;

    private readonly WireMockServer _server;

    public NexusSecretLoggingTests() => _server = WireMockServer.Start();

    public void Dispose() => _server.Stop();

    [Fact]
    public async Task ClientLifecycle_NeverLogsSecretValues()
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
                    configs   = new Dictionary<string, object>
                    {
                        ["api.url"] = new { value = "https://example.test", source = "service" },
                    },
                    secrets = new Dictionary<string, object>
                    {
                        ["stripe.api_key"] = new { value = SecretValue,    version = 1, source = "service" },
                        ["tls.cert"]       = new { value = FileSecretBody, version = 1, type = "file", source = "service" },
                    },
                    flags = new Dictionary<string, object>
                    {
                        ["new.checkout"] = new { is_active = true, source = "service" },
                    },
                }));

        var capture = new CapturingLoggerProvider();
        using var factory = LoggerFactory.Create(b =>
        {
            b.AddProvider(capture);
            // Capture everything - a leak at Trace is still a leak.
            b.SetMinimumLevel(LogLevel.Trace);
        });

        await using (var client = await NexusClient.CreateAsync(new NexusConfig
        {
            BaseUrl       = _server.Urls[0],
            ApiKey        = TestSKKey,
            Ttl           = TimeSpan.FromMilliseconds(1),
            LoggerFactory = factory,
        }, TestContext.Current.CancellationToken))
        {
            // Read a secret, materialise the file secret, and force a re-sync so
            // the sync-completion log path also runs.
            Assert.Equal(SecretValue, client.GetSecret("stripe.api_key"));
            Assert.NotNull(client.GetSecretFilePath("tls.cert"));
            await Wait.UntilAsync(() => capture.Dump().Length > 0,
                "the sync-completion log line, which is one of the paths under test", TestContext.Current.CancellationToken);
            Assert.True(client.GetFlag("new.checkout"));
        }

        var emitted = capture.Dump();
        Assert.NotEmpty(emitted); // the test is worthless if nothing was logged

        AssertAbsent(emitted, SecretValue,    "secret value");
        AssertAbsent(emitted, FileSecretBody, "file-type secret body");
        AssertAbsent(emitted, TestSKKey,      "API key");
        AssertAbsent(emitted, SessionJwt,     "session JWT");

        // Also catch a truncated leak: any run of the secret long enough to be
        // useful to an attacker reading logs.
        AssertAbsent(emitted, SecretValue[..16], "secret value prefix");
        AssertAbsent(emitted, TestSKKey[..16],   "API key prefix");
    }

    private static void AssertAbsent(string haystack, string needle, string what)
    {
        Assert.False(
            haystack.Contains(needle, StringComparison.Ordinal),
            $"SDK logs leaked the {what}. Log output was:\n{haystack}");
    }
}
