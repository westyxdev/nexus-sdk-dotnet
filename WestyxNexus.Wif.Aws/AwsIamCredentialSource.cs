using Amazon.Runtime;
using Amazon.Runtime.Credentials;

namespace Westyx.Nexus.Wif.Aws;

/// <summary>
/// The <c>aws_iam</c> workload-identity credential source. It builds and
/// SigV4-signs an STS <c>GetCallerIdentity</c> request with the workload's IAM
/// credentials but never sends it to AWS: the signed headers and body are posted
/// to Nexus, which replays them against a pinned STS endpoint, and a valid
/// signature proves the caller's IAM role. This is the path for AWS compute that
/// has IAM credentials but no OIDC token - ECS/Fargate, Lambda, plain EC2.
/// </summary>
/// <example>
/// <code>
/// var config = new NexusConfig
/// {
///     BaseUrl = "https://my-slug.westyx.dev",
///     Wif     = new WifConfig { Enabled = true, CredentialSource = AwsIamCredentialSource.Create() },
/// };
/// </code>
/// </example>
/// <remarks>
/// Selecting it is always explicit. Resolvable AWS credentials on their own - a
/// developer laptop with <c>~/.aws/credentials</c>, say - are too weak a signal to
/// auto-detect on, so the SDK's provider auto-detection never picks this.
/// </remarks>
public static class AwsIamCredentialSource
{
    /// <summary>The wire provider name Nexus reads off the exchange body.</summary>
    internal const string WireName = "aws_iam";

    internal const string StsBody = "Action=GetCallerIdentity&Version=2011-06-15";

    /// <summary>
    /// Creates the credential source. Assign it to <c>WifConfig.CredentialSource</c>,
    /// or register it in a container with <c>AddWestyxNexusAwsIam</c>.
    /// </summary>
    /// <param name="region">
    /// AWS region for the STS endpoint (<c>sts.&lt;region&gt;.amazonaws.com</c>).
    /// Null takes the standard AWS configuration chain plus the EC2 IMDS fallback -
    /// plain EC2, a primary use case here, does not export <c>AWS_REGION</c> the way
    /// ECS and Lambda do.
    /// </param>
    /// <param name="timeProvider">
    /// The clock the SigV4 timestamp is taken from. Null means the system clock.
    /// </param>
    public static IWifCredentialSource Create(string? region = null, TimeProvider? timeProvider = null)
        => new Source(region, timeProvider ?? TimeProvider.System);

    /// <summary>Credentials and region, resolved together so a reader never sees half of them.</summary>
    private sealed record Resolved(AWSCredentials Credentials, string Region);

    private sealed class Source : IWifCredentialSource
    {
        private readonly string? _configuredRegion;
        private readonly TimeProvider _time;

        // Resolved once and reused: the AWS credential object caches and auto-refreshes
        // rotating material such as an ECS task role. Two concurrent first calls may
        // both resolve - equivalent results, atomic reference write, cheaper than a lock.
        private volatile Resolved? _resolved;

        internal Source(string? region, TimeProvider time)
        {
            _configuredRegion = string.IsNullOrWhiteSpace(region) ? null : region.Trim();
            _time             = time;
        }

        public string Name => WireName;

        /// <summary>
        /// Signs a FRESH request on every call so the SigV4 timestamp stays inside
        /// STS's ~15-minute window. The request is never sent to AWS from here.
        /// </summary>
        public async ValueTask<WifCredential> GetCredentialAsync(
            WifCredentialRequest request, CancellationToken cancellationToken)
        {
            ArgumentNullException.ThrowIfNull(request);
            cancellationToken.ThrowIfCancellationRequested();

            // Inside the signature, so a captured request cannot be replayed against a
            // different deployment: the backend compares it with the arriving Host.
            var serverId = request.ServerId?.Trim() ?? string.Empty;
            if (serverId.Length == 0)
                throw new NexusWifNotConfiguredException(
                    "The aws_iam credential source received an empty server-id; it comes from the client's BaseUrl authority.");

            var resolved = _resolved ?? await ResolveAsync().ConfigureAwait(false);

            ImmutableCredentials credentials;
            try
            {
                credentials = await resolved.Credentials.GetCredentialsAsync().ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw new NexusWifNotConfiguredException($"Resolving AWS credentials: {ex.Message}");
            }
            if (credentials is null || string.IsNullOrEmpty(credentials.AccessKey))
                throw new NexusWifNotConfiguredException("No AWS credentials available for the aws_iam provider.");

            var headers = AwsSigV4Signer.SignGetCallerIdentity(
                credentials.AccessKey,
                credentials.SecretKey,
                credentials.UseToken ? credentials.Token : null,
                resolved.Region,
                serverId,
                StsBody,
                _time.GetUtcNow());

            return WifCredential.FromSignedRequest(WireName, headers, StsBody);
        }

        private async ValueTask<Resolved> ResolveAsync()
        {
            AWSCredentials credentials;
            try
            {
                // Standard AWS chain: env, shared config, ECS task role,
                // EC2 instance profile / IMDS.
                credentials = await DefaultAWSCredentialsIdentityResolver
                    .GetCredentialsAsync(null).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw new NexusWifNotConfiguredException($"Resolving AWS credentials: {ex.Message}");
            }

            var region = _configuredRegion;
            if (string.IsNullOrEmpty(region))
            {
                try
                {
                    region = FallbackRegionFactory.GetRegionEndpoint(true)?.SystemName;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    throw new NexusWifNotConfiguredException($"Resolving the AWS region: {ex.Message}");
                }
            }
            if (string.IsNullOrEmpty(region))
                throw new NexusWifNotConfiguredException(
                    "No AWS region configured - pass one to AwsIamCredentialSource.Create, or set the standard " +
                    "AWS region configuration (AWS_REGION).");

            var resolved = new Resolved(credentials, region);
            _resolved = resolved;
            return resolved;
        }
    }
}
