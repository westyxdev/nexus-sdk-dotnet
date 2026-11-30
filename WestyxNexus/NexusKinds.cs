namespace Westyx.Nexus;

/// <summary>
/// The kind of API key a client authenticates with.
/// </summary>
/// <remarks>
/// <see cref="None"/> is zero so <c>default</c> is the WIF-only case, which is the
/// one a client can be in with no key at all.
/// </remarks>
public enum KeyType
{
    /// <summary>No API key - the client authenticates through workload identity federation only.</summary>
    None = 0,

    /// <summary>A secret (<c>wxs_</c>) key. Secrets are readable when the service allows it.</summary>
    Secret,

    /// <summary>A public (<c>wxp_</c>) key. Every secret operation is refused.</summary>
    Public,
}

/// <summary>
/// The service kind the backend reports on <c>/v1/sync</c> and on the token exchange.
/// </summary>
/// <remarks>
/// <see cref="Unknown"/> covers both "not yet synced" and a value this SDK version
/// does not recognise - a kind added to the platform must not make an existing
/// client throw on a read. <c>NexusClient.KindName</c> carries the value the
/// backend actually sent.
/// </remarks>
public enum ServiceKind
{
    /// <summary>Not yet known, or a kind this SDK version does not recognise.</summary>
    Unknown = 0,

    /// <summary>A browser-facing service. Never holds secrets, whatever the key type.</summary>
    Frontend,

    /// <summary>A server-side service. Holds secrets when the key allows it.</summary>
    Backend,
}

/// <summary>
/// Internal - the wire spellings of <see cref="ServiceKind"/> and <see cref="KeyType"/>,
/// and the one place an incoming value is mapped onto them.
/// </summary>
/// <remarks>
/// The guards inside the client compare the raw wire string against the constants
/// here rather than the mapped enum: an unrecognised kind must not become
/// "frontend" by accident, and mapping it to <see cref="ServiceKind.Unknown"/> first
/// would hide which comparison is actually being made.
/// </remarks>
internal static class NexusWire
{
    internal const string FrontendKind = "frontend";
    internal const string BackendKind  = "backend";
    internal const string SecretKey    = "sk";
    internal const string PublicKey    = "pk";

    internal static ServiceKind ToServiceKind(string? raw) => raw switch
    {
        FrontendKind => ServiceKind.Frontend,
        BackendKind  => ServiceKind.Backend,
        _            => ServiceKind.Unknown,
    };
}

/// <summary>
/// Why the client stopped retrying at its usual pace. See <see cref="NexusClient.HaltReason"/>.
/// </summary>
public enum NexusHaltReason
{
    /// <summary>The server answered 401: the key or session is not accepted.</summary>
    Unauthorized,

    /// <summary>The server answered 404: the service no longer matches the request.</summary>
    NotFound,

    /// <summary>The server answered 410 <c>tenant_deleted</c>.</summary>
    TenantDeleted,

    /// <summary>The service is under emergency lockdown (423 <c>service_locked</c>).</summary>
    ServiceLocked,
}
