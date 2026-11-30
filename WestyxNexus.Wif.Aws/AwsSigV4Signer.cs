using System.Text.RegularExpressions;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Westyx.Nexus.Wif.Aws;

/// <summary>
/// A minimal AWS Signature Version 4 signer for the one request the aws_iam WIF
/// provider needs: <c>POST https://sts.&lt;region&gt;.amazonaws.com/</c> with the
/// <c>GetCallerIdentity</c> form body.
/// <para>
/// Hand-rolled because AWSSDK.Core's <c>AWS4Signer</c> sits in
/// <c>Amazon.Runtime.Internal.Auth</c>, which AWS does not treat as stable public
/// API, and signs its own request type rather than an arbitrary header set. The math
/// is pinned by known-answer vectors from the Go reference signer.
/// </para>
/// </summary>
internal static partial class AwsSigV4Signer
{
    private const string Algorithm   = "AWS4-HMAC-SHA256";
    private const string Service     = "sts";
    private const string ContentType = "application/x-www-form-urlencoded";

    /// <summary>
    /// Returns the complete header map to embed in the token-exchange payload; the
    /// request itself is never sent to AWS. <paramref name="serverId"/> is inside the
    /// signature, so a captured request cannot be replayed against a different Nexus
    /// deployment.
    /// </summary>
    public static Dictionary<string, string> SignGetCallerIdentity(
        string accessKeyId,
        string secretAccessKey,
        string? sessionToken,
        string region,
        string serverId,
        string body,
        DateTimeOffset signedAt)
    {
        // The region names a host and every value lands in a header: refuse what could
        // redirect the request or split a header.
        if (!RegionPattern().IsMatch(region))
            throw new ArgumentException("The AWS region must be a lowercase region name such as us-east-1.", nameof(region));
        RejectLineBreaks(serverId, nameof(serverId));
        RejectLineBreaks(sessionToken, nameof(sessionToken));
        RejectLineBreaks(accessKeyId, nameof(accessKeyId));
        if (accessKeyId.Contains('/', StringComparison.Ordinal))
            throw new ArgumentException("The AWS access key id must not contain '/'.", nameof(accessKeyId));

        var host      = $"sts.{region}.amazonaws.com";
        var utc       = signedAt.UtcDateTime;
        var amzDate   = utc.ToString("yyyyMMdd'T'HHmmss'Z'", CultureInfo.InvariantCulture);
        var dateStamp = utc.ToString("yyyyMMdd", CultureInfo.InvariantCulture);
        var bodyBytes = Encoding.UTF8.GetBytes(body);

        // Canonical headers are lowercase and sorted; a SortedDictionary with an
        // ordinal comparer gives both at once.
        var canonical = new SortedDictionary<string, string>(StringComparer.Ordinal)
        {
            ["content-length"]    = bodyBytes.Length.ToString(CultureInfo.InvariantCulture),
            ["content-type"]      = ContentType,
            ["host"]              = host,
            ["x-amz-date"]        = amzDate,
            ["x-nexus-server-id"] = serverId,
        };
        if (!string.IsNullOrEmpty(sessionToken))
            canonical["x-amz-security-token"] = sessionToken;

        var signedHeaders    = string.Join(';', canonical.Keys);
        var canonicalHeaders = string.Concat(canonical.Select(kv => $"{kv.Key}:{kv.Value}\n"));
        var payloadHash      = HexSha256(bodyBytes);

        // Method, URI ("/"), query (""), headers, signed header list, payload hash.
        var canonicalRequest = $"POST\n/\n\n{canonicalHeaders}\n{signedHeaders}\n{payloadHash}";

        var scope        = $"{dateStamp}/{region}/{Service}/aws4_request";
        var stringToSign = $"{Algorithm}\n{amzDate}\n{scope}\n{HexSha256(Encoding.UTF8.GetBytes(canonicalRequest))}";

        var signingKey = HmacSha256(
            HmacSha256(
                HmacSha256(
                    HmacSha256(Encoding.UTF8.GetBytes("AWS4" + secretAccessKey), dateStamp),
                    region),
                Service),
            "aws4_request");
        var signature = Convert.ToHexString(HmacSha256(signingKey, stringToSign)).ToLowerInvariant();

        var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["Authorization"]     = $"{Algorithm} Credential={accessKeyId}/{scope}, SignedHeaders={signedHeaders}, Signature={signature}",
            ["Content-Length"]    = canonical["content-length"],
            ["Content-Type"]      = ContentType,
            ["Host"]              = host,
            ["X-Amz-Date"]        = amzDate,
            ["X-Nexus-Server-ID"] = serverId,
        };
        if (!string.IsNullOrEmpty(sessionToken))
            headers["X-Amz-Security-Token"] = sessionToken;
        return headers;
    }

    // \z, not $: $ also matches before a trailing newline.
    [GeneratedRegex(@"\A[a-z0-9-]+\z", RegexOptions.CultureInvariant)]
    private static partial Regex RegionPattern();

    private static void RejectLineBreaks(string? value, string name)
    {
        if (value is not null && value.AsSpan().IndexOfAny('\r', '\n') >= 0)
            throw new ArgumentException("The value must not contain a line break.", name);
    }

        private static string HexSha256(byte[] data)
        => Convert.ToHexString(SHA256.HashData(data)).ToLowerInvariant();

    private static byte[] HmacSha256(byte[] key, string data)
        => HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(data));
}
