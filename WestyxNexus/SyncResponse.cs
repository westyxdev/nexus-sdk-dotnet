using System.Text.Json;
using System.Text.Json.Serialization;

namespace Westyx.Nexus;

/// <summary>
/// Internal DTO that mirrors the Nexus backend <c>GET /v1/sync</c> response.
/// Not part of the public API.
/// </summary>
internal sealed class SyncResponse
{
    [JsonPropertyName("synced_at")]
    public DateTimeOffset SyncedAt { get; init; }

    [JsonPropertyName("key_type")]
    public string KeyType { get; init; } = "sk";

    [JsonPropertyName("service_kind")]
    // Null when absent: an absent kind must never overwrite a known one.
    public string? ServiceKind { get; init; }

    [JsonPropertyName("configs")]
    public Dictionary<string, ConfigEntry>? Configs { get; init; }

    [JsonPropertyName("secrets")]
    public Dictionary<string, SecretEntry>? Secrets { get; init; }

    [JsonPropertyName("flags")]
    public Dictionary<string, FlagEntry>? Flags { get; init; }

    [JsonPropertyName("errors")]
    public List<SyncErrorEntry>? Errors { get; init; }
}

internal sealed class SyncErrorEntry
{
    [JsonPropertyName("code")]
    public string Code { get; init; } = string.Empty;

    [JsonPropertyName("resource_type")]
    public string ResourceType { get; init; } = string.Empty;

    [JsonPropertyName("key")]
    public string Key { get; init; } = string.Empty;

    [JsonPropertyName("secret")]
    public string? Secret { get; init; }

    [JsonPropertyName("detail")]
    public string Detail { get; init; } = string.Empty;
}

/// <summary>
/// A resource the server did not deliver on the last sync that carried data, as
/// <c>GET /v1/sync</c> reports it in <c>errors</c>. Never carries a value.
/// </summary>
/// <param name="Code"><c>secret_not_set</c> or <c>config_unresolved_secret</c>; treat others as opaque.</param>
/// <param name="ResourceType"><c>secret</c> or <c>config</c>.</param>
/// <param name="Key">The key of the resource that was left out.</param>
/// <param name="Secret">For <c>config_unresolved_secret</c>, the secret reference that did not resolve.</param>
/// <param name="Detail">The server's human-readable explanation.</param>
public sealed record NexusSyncError(string Code, string ResourceType, string Key, string? Secret, string Detail);

internal sealed class ConfigEntry
{
    /// <summary>
    /// Raw JSON value - can be a string, number, boolean, object, or array.
    /// Preserved as <see cref="JsonElement"/> so callers can decide how to interpret it.
    /// </summary>
    [JsonPropertyName("value")]
    public JsonElement Value { get; init; }

    [JsonPropertyName("source")]
    public string Source { get; init; } = string.Empty;
}

internal sealed class SecretEntry
{
    [JsonPropertyName("value")]
    public string Value { get; init; } = string.Empty;

    [JsonPropertyName("version")]
    public int Version { get; init; }

    /// <summary>
    /// Secret type - <c>"text"</c> (default) or <c>"file"</c>.
    /// <c>file</c>-type secrets are materialised as temp files by the SDK and
    /// are exposed via <see cref="NexusClient.GetSecretFilePath"/>.
    /// </summary>
    [JsonPropertyName("type")]
    public string Type { get; init; } = "text";

    [JsonPropertyName("source")]
    public string Source { get; init; } = string.Empty;
}

internal sealed class FlagEntry
{
    [JsonPropertyName("is_active")]
    public bool IsActive { get; init; }

    [JsonPropertyName("source")]
    public string Source { get; init; } = string.Empty;
}

/// <summary>
/// Thread-safe in-memory snapshot of a decoded sync response.
/// </summary>
internal sealed record SyncSnapshot(
    string KeyType,
    string Kind,
    IReadOnlyDictionary<string, ConfigEntry> Configs,
    IReadOnlyDictionary<string, SecretEntry> Secrets,
    IReadOnlyDictionary<string, FlagEntry> Flags,
    DateTimeOffset SyncedAt,
    string? ETag,
    IReadOnlyList<NexusSyncError> Errors
);

/// <summary>
/// Internal DTO mirroring the <c>POST /v1/flags/evaluate-ab</c> request body.
/// </summary>
internal sealed class EvaluateAbRequest
{
    [JsonPropertyName("keys")]
    public IReadOnlyList<string> Keys { get; init; } = Array.Empty<string>();

    [JsonPropertyName("user_id")]
    public string UserId { get; init; } = string.Empty;

    [JsonPropertyName("attributes")]
    public IDictionary<string, string> Attributes { get; init; } = new Dictionary<string, string>();
}

/// <summary>
/// Internal DTO mirroring the <c>POST /v1/secrets</c> request body.
/// </summary>
/// <remarks>
/// A named type rather than an anonymous one: a source-generated serializer context
/// cannot describe an anonymous type, so serialising one is the single thing that
/// would keep the SDK off the Native AOT path.
/// </remarks>
internal sealed class SetSecretRequest
{
    [JsonPropertyName("key")]
    public string Key { get; init; } = string.Empty;

    [JsonPropertyName("value")]
    public string Value { get; init; } = string.Empty;

    /// <summary>Always <c>"text"</c> - a file-type secret is written by the console, not the SDK.</summary>
    [JsonPropertyName("type")]
    public string Type { get; init; } = "text";
}

/// <summary>
/// Internal DTO mirroring the <c>POST /v1/flags/evaluate-ab</c> response body.
/// </summary>
internal sealed class EvaluateAbResponse
{
    [JsonPropertyName("results")]
    public Dictionary<string, bool>? Results { get; init; }
}
