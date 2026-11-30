using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace Westyx.Nexus.OpenFeature;

/// <summary>
/// Options for <see cref="NexusProvider"/>. Every value has a working default; construct one only
/// to change something.
/// </summary>
public sealed class NexusProviderOptions
{
    /// <summary>
    /// How long a targeted evaluation is reused for the same user and flag before the provider asks
    /// again. Default 30 seconds.
    /// </summary>
    /// <remarks>
    /// A longer window costs fewer requests and delays how quickly a cohort or rollout change
    /// becomes visible; a shorter one does the opposite. Zero or negative is rejected rather than
    /// read as "no caching": it would turn every evaluation into a network call, which is the
    /// regression the memo exists to prevent, reached by configuration instead of by code.
    /// </remarks>
    public TimeSpan TargetingTtl { get; init; } = TimeSpan.FromSeconds(30);

    /// <summary>
    /// How many users' targeted results are held at once. Default 10 000. Reaching the bound evicts
    /// expired entries first, then the earliest-expiring entry.
    /// </summary>
    /// <remarks>
    /// A provider is an application-lifetime singleton, so without a bound it would accumulate an
    /// entry per user for the life of the process.
    /// </remarks>
    public int MaxTargetingKeys { get; init; } = 10_000;

    /// <summary>
    /// How long the provider stops calling <c>evaluate-ab</c> after the backend reports the AB
    /// Testing add-on is not active. Default 5 minutes.
    /// </summary>
    /// <remarks>
    /// A throttle, not a latch: a project that buys the add-on starts getting targeted results
    /// within this window with nothing to restart, and any success clears it immediately.
    /// </remarks>
    public TimeSpan AddonSuppression { get; init; } = TimeSpan.FromMinutes(5);

    /// <summary>
    /// Where the provider writes diagnostics. Defaults to discarding them.
    /// </summary>
    /// <remarks>
    /// The provider cannot borrow the client's logger - it is private - and the OpenFeature .NET
    /// API passes none to a provider's resolve methods. This takes an
    /// <c>ILoggerFactory</c> because the SDK already depends on
    /// <c>Microsoft.Extensions.Logging.Abstractions</c>, so accepting one costs a consumer nothing
    /// they do not already have.
    /// </remarks>
    public ILoggerFactory LoggerFactory { get; init; } = NullLoggerFactory.Instance;

    /// <summary>Throws when a value cannot work, naming the property and the value.</summary>
    /// <remarks>
    /// Validation happens once, at construction, next to the client the provider wraps - not at
    /// every evaluation, where a bad value would resurface days later as unexplained load with
    /// nothing pointing at the cause.
    /// </remarks>
    // Two analysers, one disposition: the .NET rule and SonarQube's own both object
    // to a paramName that is not a parameter, and a suppression names exactly one.
    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Usage", "CA2208:Instantiate argument exceptions correctly",
        Justification = "The names are this type's own properties, which is what the consumer set " +
                        "and can change; the parameter this arrived through is an options object " +
                        "whose name says nothing about which value was wrong.")]
    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Major Code Smell", "S3928:Parameter names used into ArgumentException constructors should match an existing one",
        Justification = "Same reason as the CA2208 suppression above: the names are this type's own properties.")]
    internal void Validate()
    {
        if (TargetingTtl <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(
                nameof(TargetingTtl), TargetingTtl,
                "TargetingTtl must be positive; a zero or negative window would make every evaluation a network call.");

        if (MaxTargetingKeys <= 0)
            throw new ArgumentOutOfRangeException(
                nameof(MaxTargetingKeys), MaxTargetingKeys,
                "MaxTargetingKeys must be positive.");

        if (AddonSuppression < TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(
                nameof(AddonSuppression), AddonSuppression,
                "AddonSuppression cannot be negative.");
    }
}
