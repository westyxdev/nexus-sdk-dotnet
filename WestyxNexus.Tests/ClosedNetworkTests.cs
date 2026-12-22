using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using Microsoft.Extensions.DependencyInjection;
using Westyx.Nexus;
using Westyx.Nexus.DependencyInjection;
using Xunit;

namespace WestyxNexus.Tests;

[Collection(WifEnvironmentCollection.Name)]
public sealed class ClosedNetworkTests : IDisposable
{
    private const string ServerAuthOid = "1.3.6.1.5.5.7.3.1";
    private const string ClientAuthOid = "1.3.6.1.5.5.7.3.2";

    private static readonly string[] EnvVars =
    [
        NexusConfig.ServiceEndpointEnvironmentVariable,
        NexusConfig.ClosedNetworkEnvironmentVariable,
        NexusConfig.ProxyPortEnvironmentVariable,
        NexusConfig.ProxyUrlEnvironmentVariable,
        NexusConfig.CaCertEnvironmentVariable,
    ];

    private readonly Dictionary<string, string?> _savedEnv = new(StringComparer.Ordinal);
    private readonly string _tempDir;

    public ClosedNetworkTests()
    {
        foreach (var name in EnvVars)
        {
            _savedEnv[name] = Environment.GetEnvironmentVariable(name);
            Environment.SetEnvironmentVariable(name, null);
        }

        _tempDir = Directory.CreateTempSubdirectory("westyx-closed-net-").FullName;
    }

    public void Dispose()
    {
        foreach (var (name, value) in _savedEnv)
            Environment.SetEnvironmentVariable(name, value);

        try
        {
            if (Directory.Exists(_tempDir))
                Directory.Delete(_tempDir, recursive: true);
        }
        catch (IOException)
        {
            // Best-effort temp cleanup.
        }
    }

    [Fact]
    public async Task StandaloneClient_SyncAndStream_WorkThroughConnectProxyAndCustomCa()
    {
        using var pki = TestPki.Create();
        using var tlsServer = new LocalTlsNexusServer(pki.ValidServerCert);
        using var proxy = new LocalConnectProxyServer();

        var ct = TestContext.Current.CancellationToken;
        var endpoint = $"https://localhost:{tlsServer.Port}";
        await using var client = await NexusClient.CreateAsync(new NexusConfig
        {
            BaseUrl = endpoint,
            ApiKey = TestKeys.ServiceKey,
            ClosedNetwork = true,
            ProxyPort = proxy.Port,
            CaCertFile = pki.CaCertPath,
        }, ct);

        Assert.Equal("proxied-value", client.GetConfig("greeting").value?.GetString());
        Assert.Contains($"localhost:{tlsServer.Port}", proxy.ConnectTargets);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(TimeSpan.FromSeconds(5));
        client.ConnectStream();

        var deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline && !tlsServer.StreamRequestReceived)
            await Task.Delay(25, cts.Token);

        Assert.True(tlsServer.StreamRequestReceived, "SSE /v1/stream request should arrive through the CONNECT proxy");
    }

    [Fact]
    public async Task DependencyInjection_OptionsOverload_WorksThroughConnectProxyAndCustomCa()
    {
        using var pki = TestPki.Create();
        using var tlsServer = new LocalTlsNexusServer(pki.ValidServerCert);
        using var proxy = new LocalConnectProxyServer();

        var services = new ServiceCollection();
        services.AddWestyxNexus(o =>
        {
            o.BaseUrl = $"https://localhost:{tlsServer.Port}";
            o.ApiKey = TestKeys.ServiceKey;
            o.ClosedNetwork = true;
            o.ProxyPort = proxy.Port;
            o.CaCertFile = pki.CaCertPath;
            o.EnableStream = false;
        });

        await using var sp = services.BuildServiceProvider();
        var client = sp.GetRequiredService<NexusClient>();

        Assert.Equal("proxied-value", client.GetConfig("greeting").value?.GetString());
        Assert.Contains($"localhost:{tlsServer.Port}", proxy.ConnectTargets);

        // Verify handler rotation safety: creating a second handler via the factory still validates custom CA.
        var factory = sp.GetRequiredService<IHttpClientFactory>();
        using var rotatedClient = factory.CreateClient(NexusHttpClientNames.Sync);
        using var response = await rotatedClient.GetAsync(
            new Uri($"https://localhost:{tlsServer.Port}/v1/sync"),
            TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task DependencyInjection_NexusConfigOverload_CarriesClosedNetworkSettings()
    {
        using var pki = TestPki.Create();
        using var tlsServer = new LocalTlsNexusServer(pki.ValidServerCert);
        using var proxy = new LocalConnectProxyServer();

        var services = new ServiceCollection();
        services.AddWestyxNexus(new NexusConfig
        {
            BaseUrl = $"https://localhost:{tlsServer.Port}",
            ApiKey = TestKeys.ServiceKey,
            ProxyUrl = $"http://127.0.0.1:{proxy.Port}/",
            CaCertFile = pki.CaCertPath,
        });

        await using var sp = services.BuildServiceProvider();
        var client = sp.GetRequiredService<NexusClient>();

        Assert.Equal("proxied-value", client.GetConfig("greeting").value?.GetString());
        Assert.Contains($"localhost:{tlsServer.Port}", proxy.ConnectTargets);
    }

    [Fact]
    public async Task DependencyInjection_SecondRegistration_DoesNotOverrideFirstClientProxyOrCa()
    {
        using var pki = TestPki.Create();
        using var tlsServer = new LocalTlsNexusServer(pki.ValidServerCert);
        using var proxy = new LocalConnectProxyServer();

        var services = new ServiceCollection();
        services.AddWestyxNexus(o =>
        {
            o.BaseUrl = $"https://localhost:{tlsServer.Port}";
            o.ApiKey = TestKeys.ServiceKey;
            o.ClosedNetwork = true;
            o.ProxyPort = proxy.Port;
            o.CaCertFile = pki.CaCertPath;
            o.EnableStream = false;
        });
        // Second registration without proxy or custom CA must not replace the first handler settings.
        services.AddWestyxNexus(o =>
        {
            o.BaseUrl = $"https://localhost:{tlsServer.Port}";
            o.ApiKey = TestKeys.ServiceKey;
            o.EnableStream = false;
        });

        await using var sp = services.BuildServiceProvider();
        var client = sp.GetRequiredService<NexusClient>();

        Assert.Equal("proxied-value", client.GetConfig("greeting").value?.GetString());
        Assert.Contains($"localhost:{tlsServer.Port}", proxy.ConnectTargets);
    }

    [Fact]
    public async Task CustomCa_RejectsWrongHostnameCertificate()
    {
        using var pki = TestPki.Create();
        using var tlsServer = new LocalTlsNexusServer(pki.WrongHostServerCert);

        var ex = await Assert.ThrowsAsync<NexusInitException>(() => NexusClient.CreateAsync(new NexusConfig
        {
            BaseUrl = $"https://localhost:{tlsServer.Port}",
            ApiKey = TestKeys.ServiceKey,
            CaCertFile = pki.CaCertPath,
        }, TestContext.Current.CancellationToken));

        Assert.True(HasInnerException<AuthenticationException>(ex), $"Expected AuthenticationException in inner chain, got: {ex}");
    }

    [Fact]
    public async Task CustomCa_RejectsClientAuthOnlyCertificate()
    {
        using var pki = TestPki.Create();
        using var tlsServer = new LocalTlsNexusServer(pki.ClientAuthOnlyCert);

        var ex = await Assert.ThrowsAsync<NexusInitException>(() => NexusClient.CreateAsync(new NexusConfig
        {
            BaseUrl = $"https://localhost:{tlsServer.Port}",
            ApiKey = TestKeys.ServiceKey,
            CaCertFile = pki.CaCertPath,
        }, TestContext.Current.CancellationToken));

        Assert.True(HasInnerException<AuthenticationException>(ex), $"Expected AuthenticationException in inner chain, got: {ex}");
    }

    private static bool HasInnerException<T>(Exception? ex) where T : Exception
    {
        for (var current = ex; current is not null; current = current.InnerException)
        {
            if (current is T)
                return true;
        }

        return false;
    }

    [Fact]
    public async Task CustomCaOnly_WithoutProxy_ConnectsDirectly()
    {
        using var pki = TestPki.Create();
        using var tlsServer = new LocalTlsNexusServer(pki.ValidServerCert);

        Environment.SetEnvironmentVariable(NexusConfig.CaCertEnvironmentVariable, pki.CaCertPath);

        await using var client = await NexusClient.CreateAsync(new NexusConfig
        {
            BaseUrl = $"https://localhost:{tlsServer.Port}",
            ApiKey = TestKeys.ServiceKey,
        }, TestContext.Current.CancellationToken);

        Assert.Equal("proxied-value", client.GetConfig("greeting").value?.GetString());
    }

    [Fact]
    public void HttpBaseUrl_WithActiveProxy_FailsClosed()
    {
        var ex = Assert.Throws<NexusConfigException>(() =>
            ClosedNetworkSettings.Resolve(
                closedNetwork: true,
                proxyPort: null,
                proxyUrl: null,
                caCertFile: null,
                baseUri: new Uri("http://127.0.0.1:8080")));

        Assert.Equal(nameof(NexusConfig.BaseUrl), ex.Option);
    }

    [Theory]
    [InlineData("https://127.0.0.1:24790")]
    [InlineData("http://wxnet-sidecar:0")]
    [InlineData("http://alice:supersecret@127.0.0.1:24790")]
    [InlineData("http://@127.0.0.1:24790")]
    [InlineData("http://127.0.0.1:24790?foo=bar")]
    [InlineData("http://127.0.0.1:24790#frag")]
    [InlineData("http://127.0.0.1:24790/prefix")]
    [InlineData("not-a-url")]
    public void InvalidProxyUrl_IsRejectedAndRedactsUserinfo(string badUrl)
    {
        var ex = Assert.Throws<NexusConfigException>(() =>
            ClosedNetworkSettings.Resolve(
                closedNetwork: null,
                proxyPort: null,
                proxyUrl: badUrl,
                caCertFile: null,
                baseUri: new Uri("https://example.nexus.internal")));

        Assert.Equal(nameof(NexusConfig.ProxyUrl), ex.Option);
        Assert.DoesNotContain("alice", ex.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("supersecret", ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ProxyUrl_WithTrailingSlashAndWhitespace_IsAccepted()
    {
        var resolved = ClosedNetworkSettings.Resolve(
            closedNetwork: null,
            proxyPort: null,
            proxyUrl: "  http://wxnet-sidecar:24790/  ",
            caCertFile: null,
            baseUri: new Uri("https://example.nexus.internal"));

        Assert.True(resolved.IsActive);
        Assert.Equal(new Uri("http://wxnet-sidecar:24790/"), resolved.ProxyUri);
    }

    [Fact]
    public void Precedence_ExplicitProxyUrlAndClosedNetworkFalse_FailsClosed()
    {
        var ex = Assert.Throws<NexusConfigException>(() =>
            ClosedNetworkSettings.Resolve(
                closedNetwork: false,
                proxyPort: null,
                proxyUrl: "http://127.0.0.1:24790",
                caCertFile: null,
                baseUri: new Uri("https://example.nexus.internal")));

        Assert.Equal(nameof(NexusConfig.ProxyUrl), ex.Option);
    }

    [Fact]
    public void Precedence_ExplicitClosedNetworkFalse_OverridesEnvVars()
    {
        Environment.SetEnvironmentVariable(NexusConfig.ClosedNetworkEnvironmentVariable, "true");
        Environment.SetEnvironmentVariable(NexusConfig.ProxyUrlEnvironmentVariable, "http://wxnet-sidecar:24790");

        var resolved = ClosedNetworkSettings.Resolve(
            closedNetwork: false,
            proxyPort: null,
            proxyUrl: null,
            caCertFile: null,
            baseUri: new Uri("https://example.nexus.internal"));

        Assert.False(resolved.IsActive);
        Assert.Null(resolved.ProxyUri);
    }

    [Fact]
    public void Precedence_ExplicitClosedNetworkTrue_HonorsEnvProxyUrl()
    {
        Environment.SetEnvironmentVariable(NexusConfig.ProxyUrlEnvironmentVariable, "http://wxnet-sidecar:24790");

        var resolved = ClosedNetworkSettings.Resolve(
            closedNetwork: true,
            proxyPort: 19999,
            proxyUrl: null,
            caCertFile: null,
            baseUri: new Uri("https://example.nexus.internal"));

        Assert.Equal(new Uri("http://wxnet-sidecar:24790/"), resolved.ProxyUri);
    }

    [Fact]
    public void Precedence_EnvClosedNetworkAndProxyPort_UsesLoopbackProxy()
    {
        Environment.SetEnvironmentVariable(NexusConfig.ClosedNetworkEnvironmentVariable, " true ");
        Environment.SetEnvironmentVariable(NexusConfig.ProxyPortEnvironmentVariable, " 12345 ");

        var resolved = ClosedNetworkSettings.Resolve(
            closedNetwork: null,
            proxyPort: null,
            proxyUrl: null,
            caCertFile: null,
            baseUri: new Uri("https://example.nexus.internal"));

        Assert.Equal(new Uri("http://127.0.0.1:12345/"), resolved.ProxyUri);
    }

    [Fact]
    public void Precedence_InvalidEnvClosedNetwork_Throws()
    {
        Environment.SetEnvironmentVariable(NexusConfig.ClosedNetworkEnvironmentVariable, "maybe");

        var ex = Assert.Throws<NexusConfigException>(() =>
            ClosedNetworkSettings.Resolve(
                closedNetwork: null,
                proxyPort: null,
                proxyUrl: null,
                caCertFile: null,
                baseUri: new Uri("https://example.nexus.internal")));

        Assert.Equal(nameof(NexusConfig.ClosedNetwork), ex.Option);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(65536)]
    public void InvalidProxyPort_IsRejectedEvenWhenProxyDisabled(int badPort)
    {
        var ex = Assert.Throws<NexusConfigException>(() =>
            ClosedNetworkSettings.Resolve(
                closedNetwork: false,
                proxyPort: badPort,
                proxyUrl: null,
                caCertFile: null,
                baseUri: new Uri("https://example.nexus.internal")));

        Assert.Equal(nameof(NexusConfig.ProxyPort), ex.Option);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("65536")]
    [InlineData("abc")]
    public void InvalidEnvProxyPort_IsRejectedEvenWhenProxyUrlSet(string badEnvPort)
    {
        Environment.SetEnvironmentVariable(NexusConfig.ProxyPortEnvironmentVariable, badEnvPort);

        var ex = Assert.Throws<NexusConfigException>(() =>
            ClosedNetworkSettings.Resolve(
                closedNetwork: null,
                proxyPort: null,
                proxyUrl: "http://wxnet-sidecar:24790",
                caCertFile: null,
                baseUri: new Uri("https://example.nexus.internal")));

        Assert.Equal(nameof(NexusConfig.ProxyPort), ex.Option);
        Assert.Contains(NexusConfig.ProxyPortEnvironmentVariable, ex.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void InvalidEnvSources_NameEnvironmentVariableInError()
    {
        Environment.SetEnvironmentVariable(NexusConfig.ProxyUrlEnvironmentVariable, "https://wxnet-sidecar:24790");
        var proxyEx = Assert.Throws<NexusConfigException>(() =>
            ClosedNetworkSettings.Resolve(null, null, null, null, new Uri("https://example.nexus.internal")));
        Assert.Contains(NexusConfig.ProxyUrlEnvironmentVariable, proxyEx.Message, StringComparison.Ordinal);

        Environment.SetEnvironmentVariable(NexusConfig.ProxyUrlEnvironmentVariable, null);
        Environment.SetEnvironmentVariable(NexusConfig.CaCertEnvironmentVariable, Path.Combine(_tempDir, "nope.pem"));
        var caEx = Assert.Throws<NexusConfigException>(() =>
            ClosedNetworkSettings.Resolve(null, null, null, null, new Uri("https://example.nexus.internal")));
        Assert.Contains(NexusConfig.CaCertEnvironmentVariable, caEx.Message, StringComparison.Ordinal);

        Environment.SetEnvironmentVariable(NexusConfig.CaCertEnvironmentVariable, null);
        var endpointEx = Assert.Throws<NexusConfigException>(() =>
            ClosedNetworkSettings.Resolve(true, null, null, null, new Uri("http://127.0.0.1:8080"), NexusConfig.ServiceEndpointEnvironmentVariable));
        Assert.Contains(NexusConfig.ServiceEndpointEnvironmentVariable, endpointEx.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void InvalidCaCertFile_MissingEmptyCommentOnlyMalformed_Throw()
    {
        var missing = Path.Combine(_tempDir, "missing.pem");
        Assert.Throws<NexusConfigException>(() =>
            ClosedNetworkSettings.Resolve(null, null, null, missing, new Uri("https://example.nexus.internal")));

        var empty = Path.Combine(_tempDir, "empty.pem");
        File.WriteAllText(empty, "   \n");
        Assert.Throws<NexusConfigException>(() =>
            ClosedNetworkSettings.Resolve(null, null, null, empty, new Uri("https://example.nexus.internal")));

        var commentOnly = Path.Combine(_tempDir, "comment.pem");
        File.WriteAllText(commentOnly, "# just a comment\n");
        Assert.Throws<NexusConfigException>(() =>
            ClosedNetworkSettings.Resolve(null, null, null, commentOnly, new Uri("https://example.nexus.internal")));

        var malformed = Path.Combine(_tempDir, "bad.pem");
        File.WriteAllText(malformed, "-----BEGIN CERTIFICATE-----\nnot-valid-base64\n-----END CERTIFICATE-----\n");
        Assert.Throws<NexusConfigException>(() =>
            ClosedNetworkSettings.Resolve(null, null, null, malformed, new Uri("https://example.nexus.internal")));

        using var pki = TestPki.Create();
        var partial = Path.Combine(_tempDir, "partial.pem");
        File.WriteAllText(partial, File.ReadAllText(pki.CaCertPath) + "\n-----BEGIN CERTIFICATE-----\ncorrupt\n-----END CERTIFICATE-----\n");
        var partialEx = Assert.Throws<NexusConfigException>(() =>
            ClosedNetworkSettings.Resolve(null, null, null, partial, new Uri("https://example.nexus.internal")));
        Assert.Equal(nameof(NexusConfig.CaCertFile), partialEx.Option);
        Assert.Contains("2 CERTIFICATE blocks", partialEx.Message, StringComparison.Ordinal);

        // UTF-8 BOM (e.g. PowerShell 5.1) must not break or silently drop the first certificate.
        var singleBom = Path.Combine(_tempDir, "single-bom.pem");
        var caPem = File.ReadAllText(pki.CaCertPath);
        File.WriteAllText(singleBom, caPem, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        var singleBomResolved = ClosedNetworkSettings.Resolve(null, null, null, singleBom, new Uri("https://example.nexus.internal"));
        Assert.Single(singleBomResolved.CustomCaDerCerts);

        var bundleBom = Path.Combine(_tempDir, "bundle-bom.pem");
        File.WriteAllText(bundleBom, caPem + "\n" + pki.ValidServerCert.ExportCertificatePem(), new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        var bundleBomResolved = ClosedNetworkSettings.Resolve(null, null, null, bundleBom, new Uri("https://example.nexus.internal"));
        Assert.Equal(2, bundleBomResolved.CustomCaDerCerts.Length);
    }

    [Fact]
    public async Task InjectedHttpClientOrStreamHandler_WithActiveProxyOrCa_FailsClosed()
    {
        using var pki = TestPki.Create();
        using var customClient = new HttpClient();
        using var customHandler = new SocketsHttpHandler();

        var ct = TestContext.Current.CancellationToken;
        var ex1 = await Assert.ThrowsAsync<NexusConfigException>(() => NexusClient.CreateAsync(new NexusConfig
        {
            BaseUrl = "https://example.nexus.internal",
            ApiKey = TestKeys.ServiceKey,
            ClosedNetwork = true,
            HttpClient = customClient,
        }, ct));
        Assert.Equal(nameof(NexusConfig.HttpClient), ex1.Option);

        var ex2 = await Assert.ThrowsAsync<NexusConfigException>(() => NexusClient.CreateAsync(new NexusConfig
        {
            BaseUrl = "https://example.nexus.internal",
            ApiKey = TestKeys.ServiceKey,
            CaCertFile = pki.CaCertPath,
            StreamHandler = customHandler,
        }, ct));
        Assert.Equal(nameof(NexusConfig.StreamHandler), ex2.Option);

        // Inactive settings (ClosedNetwork=false or ProxyPort alone) must not trip the guard.
        using var okHandler = new SocketsHttpHandler();
        var inactive = ClosedNetworkSettings.Resolve(
            closedNetwork: false,
            proxyPort: 24791,
            proxyUrl: null,
            caCertFile: null,
            baseUri: new Uri("https://example.nexus.internal"));
        Assert.False(inactive.IsActive);
    }

    [Fact]
    public async Task WifClients_DoNotInheritNexusProxyOrCustomCa()
    {
        using var pki = TestPki.Create();
        using var proxy = new LocalConnectProxyServer();
        Environment.SetEnvironmentVariable(NexusConfig.ClosedNetworkEnvironmentVariable, "true");
        Environment.SetEnvironmentVariable(NexusConfig.ProxyPortEnvironmentVariable, proxy.Port.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Environment.SetEnvironmentVariable(NexusConfig.CaCertEnvironmentVariable, pki.CaCertPath);

        // Resolving closed-network settings must not mutate WIF static clients.
        var resolved = ClosedNetworkSettings.Resolve(null, null, null, null, new Uri("https://example.nexus.internal"));
        Assert.True(resolved.IsActive);

        var ct = TestContext.Current.CancellationToken;
        using var tlsServer = new LocalTlsNexusServer(pki.ValidServerCert);
        await Assert.ThrowsAnyAsync<HttpRequestException>(() =>
            WifTokenSources.MetadataClient.GetAsync(new Uri($"https://localhost:{tlsServer.Port}/metadata"), ct));
        await Assert.ThrowsAnyAsync<HttpRequestException>(() =>
            WifTokenSources.EntraTokenClient.GetAsync(new Uri($"https://localhost:{tlsServer.Port}/oauth2/v2.0/token"), ct));

        Assert.Empty(proxy.ConnectTargets);
    }

    private sealed class TestPki : IDisposable
    {
        private readonly X509Certificate2 _caCert;
        private readonly string _pkiDir;
        public X509Certificate2 ValidServerCert { get; }
        public X509Certificate2 WrongHostServerCert { get; }
        public X509Certificate2 ClientAuthOnlyCert { get; }
        public string CaCertPath { get; }

        private TestPki(
            X509Certificate2 caCert,
            string pkiDir,
            X509Certificate2 validServerCert,
            X509Certificate2 wrongHostServerCert,
            X509Certificate2 clientAuthOnlyCert,
            string caCertPath)
        {
            _caCert = caCert;
            _pkiDir = pkiDir;
            ValidServerCert = validServerCert;
            WrongHostServerCert = wrongHostServerCert;
            ClientAuthOnlyCert = clientAuthOnlyCert;
            CaCertPath = caCertPath;
        }

        public static TestPki Create()
        {
            using var caKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var caReq = new CertificateRequest("CN=Westyx Test Root CA", caKey, HashAlgorithmName.SHA256);
            caReq.CertificateExtensions.Add(new X509BasicConstraintsExtension(true, false, 0, true));
            caReq.CertificateExtensions.Add(new X509KeyUsageExtension(
                X509KeyUsageFlags.KeyCertSign | X509KeyUsageFlags.CrlSign, true));
            caReq.CertificateExtensions.Add(new X509SubjectKeyIdentifierExtension(caReq.PublicKey, false));
            var now = DateTimeOffset.UtcNow;
            var caCert = caReq.CreateSelfSigned(now.AddMinutes(-5), now.AddDays(1));

            var pkiDir = Directory.CreateTempSubdirectory("westyx-test-pki-").FullName;
            var caCertPath = Path.Combine(pkiDir, "ca.pem");
            File.WriteAllText(caCertPath, caCert.ExportCertificatePem());

            var valid = IssueLeaf(caCert, "localhost", ["localhost"], [IPAddress.Loopback], ServerAuthOid);
            var wrongHost = IssueLeaf(caCert, "wrong.example.internal", ["wrong.example.internal"], [], ServerAuthOid);
            var clientOnly = IssueLeaf(caCert, "localhost", ["localhost"], [IPAddress.Loopback], ClientAuthOid);

            return new TestPki(caCert, pkiDir, valid, wrongHost, clientOnly, caCertPath);
        }

        private static X509Certificate2 IssueLeaf(
            X509Certificate2 caCert,
            string cn,
            string[] dnsNames,
            IPAddress[] ipAddresses,
            string ekuOid)
        {
            using var leafKey = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var req = new CertificateRequest($"CN={cn}", leafKey, HashAlgorithmName.SHA256);
            req.CertificateExtensions.Add(new X509BasicConstraintsExtension(false, false, 0, true));
            req.CertificateExtensions.Add(new X509KeyUsageExtension(X509KeyUsageFlags.DigitalSignature, true));
            req.CertificateExtensions.Add(new X509EnhancedKeyUsageExtension([new Oid(ekuOid)], false));

            var san = new SubjectAlternativeNameBuilder();
            foreach (var dns in dnsNames) san.AddDnsName(dns);
            foreach (var ip in ipAddresses) san.AddIpAddress(ip);
            req.CertificateExtensions.Add(san.Build());

            var serial = new byte[16];
            RandomNumberGenerator.Fill(serial);
            serial[0] &= 0x7F;
            var now = DateTimeOffset.UtcNow;
            using var certWithoutKey = req.Create(caCert, now.AddMinutes(-5), now.AddHours(1), serial);
            return certWithoutKey.CopyWithPrivateKey(leafKey);
        }

        public void Dispose()
        {
            ValidServerCert.Dispose();
            WrongHostServerCert.Dispose();
            ClientAuthOnlyCert.Dispose();
            _caCert.Dispose();
            try
            {
                if (Directory.Exists(_pkiDir))
                    Directory.Delete(_pkiDir, recursive: true);
            }
            catch (IOException)
            {
                // Best-effort temp cleanup.
            }
        }
    }

    private sealed class LocalConnectProxyServer : IDisposable
    {
        private readonly TcpListener _listener;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _acceptLoop;
        private readonly Lock _targetsLock = new();
        private readonly List<string> _targets = [];

        public int Port { get; }

        public IReadOnlyList<string> ConnectTargets
        {
            get
            {
                lock (_targetsLock) return [.. _targets];
            }
        }

        public LocalConnectProxyServer()
        {
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _acceptLoop = Task.Run(() => AcceptAsync(_cts.Token));
        }

        private async Task AcceptAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    var client = await _listener.AcceptTcpClientAsync(ct);
                    _ = Task.Run(() => HandleClientAsync(client, ct), ct);
                }
                catch (OperationCanceledException) { break; }
                catch (ObjectDisposedException) { break; }
                catch (SocketException) { break; }
            }
        }

        private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
        {
            using (client)
            {
                var clientStream = client.GetStream();
                var header = await ReadHttpHeaderAsync(clientStream, ct);
                if (header is null) return;

                var firstLine = header.Split("\r\n", 2)[0];
                var parts = firstLine.Split(' ');
                if (parts.Length < 2 || !string.Equals(parts[0], "CONNECT", StringComparison.OrdinalIgnoreCase))
                {
                    await clientStream.WriteAsync("HTTP/1.1 405 Method Not Allowed\r\n\r\n"u8.ToArray(), ct);
                    return;
                }

                var authority = parts[1];
                lock (_targetsLock) _targets.Add(authority);

                var colon = authority.LastIndexOf(':');
                var host = authority[..colon];
                var port = int.Parse(authority[(colon + 1)..], System.Globalization.CultureInfo.InvariantCulture);

                using var upstream = new TcpClient();
                await upstream.ConnectAsync(host, port, ct);
                var upstreamStream = upstream.GetStream();

                await clientStream.WriteAsync("HTTP/1.1 200 Connection Established\r\n\r\n"u8.ToArray(), ct);
                await Task.WhenAny(
                    clientStream.CopyToAsync(upstreamStream, ct),
                    upstreamStream.CopyToAsync(clientStream, ct));
            }
        }

        public void Dispose()
        {
            _cts.Cancel();
            _listener.Stop();
            try { _acceptLoop.Wait(TimeSpan.FromSeconds(2)); } catch (AggregateException) { }
            _cts.Dispose();
        }
    }

    private sealed class LocalTlsNexusServer : IDisposable
    {
        private readonly TcpListener _listener;
        private readonly X509Certificate2 _serverCert;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _acceptLoop;
        private int _streamReceived;

        public int Port { get; }
        public bool StreamRequestReceived => Volatile.Read(ref _streamReceived) == 1;

        public LocalTlsNexusServer(X509Certificate2 serverCert)
        {
            _serverCert = serverCert;
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            _acceptLoop = Task.Run(() => AcceptAsync(_cts.Token));
        }

        private async Task AcceptAsync(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    var client = await _listener.AcceptTcpClientAsync(ct);
                    _ = Task.Run(() => HandleClientAsync(client, ct), ct);
                }
                catch (OperationCanceledException) { break; }
                catch (ObjectDisposedException) { break; }
                catch (SocketException) { break; }
            }
        }

        private async Task HandleClientAsync(TcpClient client, CancellationToken ct)
        {
            using (client)
            using (var ssl = new SslStream(client.GetStream(), leaveInnerStreamOpen: false))
            {
                try
                {
                    await ssl.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                    {
                        ServerCertificate = _serverCert,
                        ClientCertificateRequired = false,
                        EnabledSslProtocols = SslProtocols.Tls12 | SslProtocols.Tls13,
                    }, ct);

                    while (!ct.IsCancellationRequested)
                    {
                        var header = await ReadHttpHeaderAsync(ssl, ct);
                        if (header is null) return;

                        var firstLine = header.Split("\r\n", 2)[0];
                        if (firstLine.Contains("/v1/stream", StringComparison.Ordinal))
                        {
                            Volatile.Write(ref _streamReceived, 1);
                            var sseHead = "HTTP/1.1 200 OK\r\nContent-Type: text/event-stream\r\nCache-Control: no-cache\r\nConnection: close\r\n\r\n: ping\n\n";
                            await ssl.WriteAsync(Encoding.UTF8.GetBytes(sseHead), ct);
                            await ssl.FlushAsync(ct);
                            await Task.Delay(TimeSpan.FromSeconds(5), ct);
                            return;
                        }

                        const string body = """{"synced_at":"2026-12-22T12:00:00Z","key_type":"sk","kind":"backend","configs":{"greeting":{"value":"proxied-value","source":"service"}},"secrets":{},"flags":{}}""";
                        var bodyBytes = Encoding.UTF8.GetBytes(body);
                        var response = Encoding.UTF8.GetBytes(
                            $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {bodyBytes.Length}\r\n\r\n");
                        await ssl.WriteAsync(response, ct);
                        await ssl.WriteAsync(bodyBytes, ct);
                        await ssl.FlushAsync(ct);
                    }
                }
                catch (Exception ex) when (ex is AuthenticationException or IOException or OperationCanceledException or SocketException or ObjectDisposedException)
                {
                    // Handshake failures are expected for negative TLS tests.
                }
            }
        }

        public void Dispose()
        {
            _cts.Cancel();
            _listener.Stop();
            try { _acceptLoop.Wait(TimeSpan.FromSeconds(2)); } catch (AggregateException) { }
            _cts.Dispose();
        }
    }

    private static async Task<string?> ReadHttpHeaderAsync(Stream stream, CancellationToken ct)
    {
        var buffer = new byte[8192];
        var total = 0;
        while (total < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(total, buffer.Length - total), ct);
            if (read == 0) return null;
            total += read;
            var text = Encoding.ASCII.GetString(buffer, 0, total);
            var end = text.IndexOf("\r\n\r\n", StringComparison.Ordinal);
            if (end >= 0) return text[..end];
        }

        return null;
    }
}
