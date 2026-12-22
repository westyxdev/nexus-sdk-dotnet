using System.Globalization;
using System.Net;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;

namespace Westyx.Nexus;

/// <summary>
/// Resolved closed-network proxy and custom Root CA settings applied exclusively to
/// Nexus API and SSE handlers. Custom CA certificates are retained as immutable DER
/// byte arrays so they survive <c>IHttpClientFactory</c> handler rotation without
/// retaining disposable certificate handles.
/// </summary>
internal sealed class ClosedNetworkSettings
{
    private const int MaxCaCertFileBytes = 2 * 1024 * 1024;
    private const string ServerAuthEkuOid = "1.3.6.1.5.5.7.3.1";

    internal static readonly ClosedNetworkSettings None = new(proxyUri: null, customCaDerCerts: []);

    internal Uri? ProxyUri { get; }

    internal byte[][] CustomCaDerCerts { get; }

    internal bool IsActive => ProxyUri is not null || CustomCaDerCerts.Length > 0;

    private ClosedNetworkSettings(Uri? proxyUri, byte[][] customCaDerCerts)
    {
        ProxyUri = proxyUri;
        CustomCaDerCerts = customCaDerCerts;
    }

    internal static ClosedNetworkSettings Resolve(NexusConfig config, Uri? baseUri, string? baseUrlSource = null)
    {
        ArgumentNullException.ThrowIfNull(config);
        return Resolve(config.ClosedNetwork, config.ProxyPort, config.ProxyUrl, config.CaCertFile, baseUri, baseUrlSource);
    }

    internal static ClosedNetworkSettings Resolve(
        bool? closedNetwork,
        int? proxyPort,
        string? proxyUrl,
        string? caCertFile,
        Uri? baseUri,
        string? baseUrlSource = null)
    {
        var effectiveProxyPort = ResolveProxyPort(proxyPort);
        var effectiveClosedNetwork = ResolveClosedNetworkFlag(closedNetwork);
        var explicitProxyUrl = Normalize(proxyUrl);

        if (explicitProxyUrl is not null && closedNetwork == false)
        {
            throw new NexusConfigException(
                nameof(NexusConfig.ProxyUrl),
                "cannot be set when ClosedNetwork is explicitly false.");
        }

        var resolvedProxyUri = ResolveProxyUri(closedNetwork, effectiveClosedNetwork, effectiveProxyPort, explicitProxyUrl);

        if (resolvedProxyUri is not null && baseUri is not null && baseUri.Scheme != Uri.UriSchemeHttps)
        {
            var endpointSource = baseUrlSource ?? nameof(NexusConfig.BaseUrl);
            throw new NexusConfigException(
                nameof(NexusConfig.BaseUrl),
                $"must use https:// when closed-network proxy is active (from {endpointSource}).");
        }

        var customCaDerCerts = ResolveCustomCaCerts(caCertFile);

        if (resolvedProxyUri is null && customCaDerCerts.Length == 0)
            return None;

        return new ClosedNetworkSettings(resolvedProxyUri, customCaDerCerts);
    }

    private static Uri? ResolveProxyUri(
        bool? closedNetwork,
        bool effectiveClosedNetwork,
        int effectiveProxyPort,
        string? explicitProxyUrl)
    {
        if (closedNetwork == false)
            return null;

        var effectiveProxyUrl = explicitProxyUrl ?? ReadEnv(NexusConfig.ProxyUrlEnvironmentVariable);
        if (effectiveProxyUrl is not null)
        {
            var source = explicitProxyUrl is not null
                ? nameof(NexusConfig.ProxyUrl)
                : NexusConfig.ProxyUrlEnvironmentVariable;
            return ValidateProxyUrl(effectiveProxyUrl, source);
        }

        return effectiveClosedNetwork
            ? new Uri($"http://127.0.0.1:{effectiveProxyPort}")
            : null;
    }

    private static byte[][] ResolveCustomCaCerts(string? caCertFile)
    {
        var explicitCaCertFile = Normalize(caCertFile);
        var effectiveCaCertFile = explicitCaCertFile ?? ReadEnv(NexusConfig.CaCertEnvironmentVariable);
        if (effectiveCaCertFile is null)
            return [];

        var source = explicitCaCertFile is not null
            ? nameof(NexusConfig.CaCertFile)
            : NexusConfig.CaCertEnvironmentVariable;
        return LoadCustomCaDerCerts(effectiveCaCertFile, source);
    }

    internal void ApplyTo(SocketsHttpHandler handler)
    {
        ArgumentNullException.ThrowIfNull(handler);

        if (ProxyUri is not null)
        {
            handler.Proxy = new WebProxy(ProxyUri);
            handler.UseProxy = true;
        }

        if (CustomCaDerCerts.Length > 0)
        {
            var derCerts = CustomCaDerCerts;
            handler.SslOptions.RemoteCertificateValidationCallback =
                (_, certificate, chain, sslPolicyErrors) =>
                    ValidateServerCertificate(certificate, chain, sslPolicyErrors, derCerts);
        }
    }

    private static int ResolveProxyPort(int? configured)
    {
        if (configured is { } port)
        {
            return ValidatePortRange(port, nameof(NexusConfig.ProxyPort));
        }

        var rawEnv = ReadEnv(NexusConfig.ProxyPortEnvironmentVariable);
        if (rawEnv is null)
            return NexusConfig.DefaultProxyPort;

        if (!int.TryParse(rawEnv, NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed))
        {
            throw new NexusConfigException(
                nameof(NexusConfig.ProxyPort),
                $"must be an integer in 1..65535 (from {NexusConfig.ProxyPortEnvironmentVariable}).");
        }

        return ValidatePortRange(parsed, NexusConfig.ProxyPortEnvironmentVariable);
    }

    private static int ValidatePortRange(int port, string source)
    {
        if (port is < 1 or > 65535)
        {
            throw new NexusConfigException(
                nameof(NexusConfig.ProxyPort),
                $"must be between 1 and 65535, got {port} (from {source}).");
        }

        return port;
    }

    private static bool ResolveClosedNetworkFlag(bool? configured)
    {
        if (configured is { } flag)
            return flag;

        var rawEnv = ReadEnv(NexusConfig.ClosedNetworkEnvironmentVariable);
        if (rawEnv is null)
            return false;

        if (string.Equals(rawEnv, "true", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(rawEnv, "1", StringComparison.Ordinal))
            return true;

        if (string.Equals(rawEnv, "false", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(rawEnv, "0", StringComparison.Ordinal))
            return false;

        throw new NexusConfigException(
            nameof(NexusConfig.ClosedNetwork),
            $"must be a boolean (true/false/1/0) in {NexusConfig.ClosedNetworkEnvironmentVariable}.");
    }

    private static Uri ValidateProxyUrl(string rawUrl, string source)
    {
        // Reject userinfo, query, and fragment characters before parsing and never echo rawUrl.
        if (rawUrl.Contains('@', StringComparison.Ordinal))
        {
            throw new NexusConfigException(
                nameof(NexusConfig.ProxyUrl),
                $"must not contain userinfo (user:pass@); credentials redacted (from {source}).");
        }

        if (rawUrl.Contains('?', StringComparison.Ordinal) || rawUrl.Contains('#', StringComparison.Ordinal))
        {
            throw new NexusConfigException(
                nameof(NexusConfig.ProxyUrl),
                $"must not contain a query string or fragment (from {source}).");
        }

        if (!Uri.TryCreate(rawUrl, UriKind.Absolute, out var uri))
        {
            throw new NexusConfigException(
                nameof(NexusConfig.ProxyUrl),
                $"must be a valid absolute http:// URL (from {source}).");
        }

        if (!string.Equals(uri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase))
        {
            throw new NexusConfigException(
                nameof(NexusConfig.ProxyUrl),
                $"must use http:// scheme (got '{uri.Scheme}', from {source}).");
        }

        if (!string.IsNullOrEmpty(uri.UserInfo))
        {
            throw new NexusConfigException(
                nameof(NexusConfig.ProxyUrl),
                $"must not contain userinfo (user:pass@); credentials redacted (from {source}).");
        }

        if (string.IsNullOrEmpty(uri.Host))
        {
            throw new NexusConfigException(
                nameof(NexusConfig.ProxyUrl),
                $"must include a non-empty host (from {source}).");
        }

        if (uri.Port is < 1 or > 65535)
        {
            throw new NexusConfigException(
                nameof(NexusConfig.ProxyUrl),
                $"port must be between 1 and 65535, got {uri.Port} (from {source}).");
        }

        if (!string.IsNullOrEmpty(uri.Query) || !string.IsNullOrEmpty(uri.Fragment))
        {
            throw new NexusConfigException(
                nameof(NexusConfig.ProxyUrl),
                $"must not contain a query string or fragment (from {source}).");
        }

        if (!string.Equals(uri.AbsolutePath, "/", StringComparison.Ordinal))
        {
            throw new NexusConfigException(
                nameof(NexusConfig.ProxyUrl),
                $"must not contain a path other than '/' (from {source}).");
        }

        return uri;
    }

    private static byte[][] LoadCustomCaDerCerts(string path, string source)
    {
        string pemText;
        try
        {
            var fullPath = Path.GetFullPath(path);
            using var stream = new FileStream(fullPath, new FileStreamOptions
            {
                Mode = FileMode.Open,
                Access = FileAccess.Read,
                Share = FileShare.ReadWrite | FileShare.Delete,
                Options = FileOptions.SequentialScan,
            });

            var buffer = new byte[MaxCaCertFileBytes + 1];
            var total = 0;
            int read;
            while (total < buffer.Length && (read = stream.Read(buffer.AsSpan(total))) > 0)
                total += read;

            if (total > MaxCaCertFileBytes)
            {
                throw new NexusConfigException(
                    nameof(NexusConfig.CaCertFile),
                    $"exceeds the {MaxCaCertFileBytes}-byte limit (from {source}).");
            }

            ReadOnlySpan<byte> span = buffer.AsSpan(0, total);
            ReadOnlySpan<byte> utf8Bom = [0xEF, 0xBB, 0xBF];
            if (span.StartsWith(utf8Bom))
                span = span[utf8Bom.Length..];

            pemText = Encoding.UTF8.GetString(span);
        }
        catch (NexusConfigException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            throw new NexusConfigException(
                nameof(NexusConfig.CaCertFile),
                $"could not be read (from {source}): {ex.Message}");
        }

        var expectedCertCount = CountPemCertificateBlocks(pemText);
        var certs = new X509Certificate2Collection();
        try
        {
            certs.ImportFromPem(pemText);
            if (certs.Count == 0)
            {
                throw new NexusConfigException(
                    nameof(NexusConfig.CaCertFile),
                    $"must contain at least one valid PEM X.509 certificate (from {source}).");
            }

            // ImportFromPem skips corrupted blocks when another block succeeds; reject partial bundles.
            if (expectedCertCount != certs.Count)
            {
                throw new NexusConfigException(
                    nameof(NexusConfig.CaCertFile),
                    $"contains {expectedCertCount} CERTIFICATE blocks but only {certs.Count} valid certificate(s) (from {source}).");
            }

            var derCerts = new byte[certs.Count][];
            for (var i = 0; i < certs.Count; i++)
                derCerts[i] = certs[i].RawData;

            return derCerts;
        }
        catch (NexusConfigException)
        {
            throw;
        }
        catch (Exception ex) when (ex is CryptographicException or ArgumentException)
        {
            throw new NexusConfigException(
                nameof(NexusConfig.CaCertFile),
                $"does not contain valid PEM X.509 certificates (from {source}): {ex.Message}");
        }
        finally
        {
            foreach (var cert in certs)
                cert.Dispose();
        }
    }

    private static int CountPemCertificateBlocks(string pemText)
    {
        var count = 0;
        foreach (var line in pemText.AsSpan().EnumerateLines())
        {
            if (line.Trim().SequenceEqual("-----BEGIN CERTIFICATE-----"))
                count++;
        }

        return count;
    }

    private static bool ValidateServerCertificate(
        X509Certificate? certificate,
        X509Chain? presentedChain,
        SslPolicyErrors sslPolicyErrors,
        byte[][] customCaDerCerts)
    {
        if (sslPolicyErrors == SslPolicyErrors.None)
            return true;

        // Immediately reject missing certificates and hostname mismatches before custom root checks.
        if ((sslPolicyErrors & (SslPolicyErrors.RemoteCertificateNotAvailable | SslPolicyErrors.RemoteCertificateNameMismatch)) != 0)
            return false;

        if (certificate is null)
            return false;

        using var leaf = X509CertificateLoader.LoadCertificate(certificate.GetRawCertData());
        using var customChain = new X509Chain();
        var roots = new List<X509Certificate2>(customCaDerCerts.Length);
        try
        {
            foreach (var der in customCaDerCerts)
            {
                var root = X509CertificateLoader.LoadCertificate(der);
                roots.Add(root);
                customChain.ChainPolicy.CustomTrustStore.Add(root);
            }

            customChain.ChainPolicy.TrustMode = X509ChainTrustMode.CustomRootTrust;
            customChain.ChainPolicy.RevocationMode = X509RevocationMode.NoCheck;
            customChain.ChainPolicy.VerificationFlags = X509VerificationFlags.NoFlag;
            customChain.ChainPolicy.ApplicationPolicy.Add(new Oid(ServerAuthEkuOid));

            if (presentedChain is not null)
            {
                foreach (var element in presentedChain.ChainElements)
                    AddIntermediate(customChain.ChainPolicy.ExtraStore, element.Certificate, leaf);

                // Include the full server-sent set so cross-signed intermediates are not dropped.
                foreach (var cert in presentedChain.ChainPolicy.ExtraStore)
                    AddIntermediate(customChain.ChainPolicy.ExtraStore, cert, leaf);
            }

            return customChain.Build(leaf);
        }
        finally
        {
            foreach (var root in roots)
                root.Dispose();
        }
    }

    private static void AddIntermediate(X509Certificate2Collection target, X509Certificate2? candidate, X509Certificate2 leaf)
    {
        if (candidate is null || candidate.RawDataMemory.Span.SequenceEqual(leaf.RawDataMemory.Span))
            return;

        foreach (var existing in target)
        {
            if (existing.RawDataMemory.Span.SequenceEqual(candidate.RawDataMemory.Span))
                return;
        }

        target.Add(candidate);
    }

    private static string? Normalize(string? value)
    {
        if (value is null)
            return null;
        var trimmed = value.Trim();
        return trimmed.Length == 0 ? null : trimmed;
    }

    private static string? ReadEnv(string variableName)
        => Normalize(Environment.GetEnvironmentVariable(variableName));
}
