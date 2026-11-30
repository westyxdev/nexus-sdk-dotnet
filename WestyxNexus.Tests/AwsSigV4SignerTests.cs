using Westyx.Nexus.Wif.Aws;
using Xunit;

namespace WestyxNexus.Tests;

/// <summary>
/// Full-equality known-answer tests for the hand-rolled SigV4 signer. The
/// vectors were generated with the Go reference signer (aws-sdk-go-v2 v4)
/// and are shared across all Nexus SDKs - any correct SigV4 implementation
/// signing the same header set reproduces them exactly. A single changed
/// byte in canonicalisation, key derivation, or header ordering fails these.
/// </summary>
public sealed class AwsSigV4SignerTests
{
    private const string Region    = "eu-central-1";
    private const string ServerId  = "ultra-mountain-sisrp.westyx.dev";
    private const string SecretKey = "wJalrXUtnFEMI/K7MDENG+bPxRfiCYEXAMPLEKEY";
    private static readonly DateTimeOffset SignedAt = new(2026, 7, 3, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void KnownAnswer_Vector1_StaticCredentials()
    {
        var headers = AwsSigV4Signer.SignGetCallerIdentity(
            accessKeyId:     "AKIDEXAMPLE",
            secretAccessKey: SecretKey,
            sessionToken:    null,
            region:          Region,
            serverId:        ServerId,
            body:            AwsIamCredentialSource.StsBody,
            signedAt:        SignedAt);

        Assert.Equal(
            "AWS4-HMAC-SHA256 Credential=AKIDEXAMPLE/20260703/eu-central-1/sts/aws4_request, " +
            "SignedHeaders=content-length;content-type;host;x-amz-date;x-nexus-server-id, " +
            "Signature=898a19dcc7c2529cd29fd1cc4434b6c2c94858c2783aa761cc5e23df257db719",
            headers["Authorization"]);
        Assert.Equal("20260703T120000Z", headers["X-Amz-Date"]);
        Assert.Equal("sts.eu-central-1.amazonaws.com", headers["Host"]);
        Assert.Equal(ServerId, headers["X-Nexus-Server-ID"]);
        Assert.Equal("application/x-www-form-urlencoded", headers["Content-Type"]);
        Assert.Equal("43", headers["Content-Length"]);
        Assert.False(headers.ContainsKey("X-Amz-Security-Token"));
        Assert.Equal(6, headers.Count);
    }

    [Fact]
    public void KnownAnswer_Vector2_TemporaryCredentials()
    {
        var headers = AwsSigV4Signer.SignGetCallerIdentity(
            accessKeyId:     "ASIAEXAMPLE",
            secretAccessKey: SecretKey,
            sessionToken:    "IQoJb3JpZ2luX2VjEXAMPLETOKEN",
            region:          Region,
            serverId:        ServerId,
            body:            AwsIamCredentialSource.StsBody,
            signedAt:        SignedAt);

        Assert.Equal(
            "AWS4-HMAC-SHA256 Credential=ASIAEXAMPLE/20260703/eu-central-1/sts/aws4_request, " +
            "SignedHeaders=content-length;content-type;host;x-amz-date;x-amz-security-token;x-nexus-server-id, " +
            "Signature=5f908f741d88ec6f5c732ebe2c68a6b6096c505b2e348a3a3f23119c1003390d",
            headers["Authorization"]);
        Assert.Equal("20260703T120000Z", headers["X-Amz-Date"]);
        Assert.Equal("IQoJb3JpZ2luX2VjEXAMPLETOKEN", headers["X-Amz-Security-Token"]);
        Assert.Equal(7, headers.Count);
    }
}
