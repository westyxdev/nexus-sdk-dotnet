using System.Text.Json;
using System.Text.Json.Serialization;

namespace Westyx.Nexus;

/// <summary>Internal - one entry of the Westyx CLI's <c>dev-credentials.json</c>.</summary>
/// <remarks>
/// Only the four fields the SDK acts on are declared. <c>tenant_id</c>,
/// <c>project_id</c> and <c>environments</c> are the CLI's own bookkeeping.
/// </remarks>
internal sealed class DevCredentialEntry
{
    [JsonPropertyName("service_id")]   public string? ServiceId { get; set; }
    [JsonPropertyName("service_name")] public string? ServiceName { get; set; }
    [JsonPropertyName("endpoint")]     public string? Endpoint { get; set; }
    [JsonPropertyName("token")]        public string? Token { get; set; }

    /// <summary>
    /// DateTimeOffset, not DateTime: the writer keeps its own UTC offset rather
    /// than normalising, and a DateTime would discard it.
    /// </summary>
    [JsonPropertyName("expires_at")]   public DateTimeOffset? ExpiresAt { get; set; }
}

/// <summary>Internal - the <c>dev-credentials.json</c> document.</summary>
internal sealed class DevCredentialsDocument
{
    [JsonPropertyName("version")]     public int Version { get; set; }
    [JsonPropertyName("credentials")] public List<DevCredentialEntry>? Credentials { get; set; }
}

/// <summary>
/// Internal - reads the Westyx CLI's <c>dev-credentials.json</c>. The field names
/// are a cross-repo contract with the CLI's <c>devcreds.Entry</c> struct.
/// </summary>
internal static class DevCredentialsFile
{
    internal const int SupportedVersion = 1;

    /// <summary>The file holds a handful of JWTs; anything larger is not our file.</summary>
    private const int MaxBytes = 1024 * 1024;

    // Unknown keys are ignored - System.Text.Json's default, and deliberate: a
    // field a newer CLI adds must not break an older SDK. Never set
    // UnmappedMemberHandling.Disallow here. The case sensitivity is declared on
    // NexusJsonContext, which is where the metadata for this document lives.

    /// <summary>
    /// Returns the entries in the file, or an empty list when the file does not
    /// exist. Throws <see cref="NexusWifNotConfiguredException"/> when the file
    /// exists but cannot be used.
    /// </summary>
    /// <remarks>Failure messages name the path and the structural reason, never any field value.</remarks>
    internal static IReadOnlyList<DevCredentialEntry> Read(string path)
    {
        if (string.IsNullOrEmpty(path)) return [];
        if (!Path.IsPathFullyQualified(path))
            throw Fail(path, "the credentials path must be fully qualified");

        var fullPath = Path.GetFullPath(path);
        if (!string.Equals(Path.GetFileName(fullPath), WifDeveloper.FileName, StringComparison.Ordinal))
            throw Fail(fullPath, $"the credentials file must be named {WifDeveloper.FileName}");

        byte[] raw;
        try
        {
            raw = BoundedFileReader.ReadBytes(fullPath, MaxBytes);
        }
        // Absence is answered by the open itself, never by a separate exists check.
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            return [];
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException
                                       or ArgumentException or NotSupportedException)
        {
            throw Fail(fullPath, ex.Message);
        }

        return Parse(raw, fullPath);
    }

    /// <summary>Parses a document already read; separate so a fixture can be checked under its own name.</summary>
    internal static IReadOnlyList<DevCredentialEntry> Parse(ReadOnlySpan<byte> raw, string path)
    {
        DevCredentialsDocument? doc;
        try
        {
            doc = JsonSerializer.Deserialize(raw, NexusJsonContext.Default.DevCredentialsDocument);
        }
        catch (JsonException ex)
        {
            // System.Text.Json's message carries a line/byte position and no
            // payload, so wrapping it leaks nothing.
            throw Fail(path, ex.Message);
        }

        if (doc is null)
            throw Fail(path, "the file is empty");
        if (doc.Version != SupportedVersion)
            throw Fail(path, $"unsupported version {doc.Version} (this SDK reads version {SupportedVersion})");

        return doc.Credentials ?? [];
    }

    private static NexusWifNotConfiguredException Fail(string path, string reason)
        => new($"Reading Developer WIF credentials at '{path}': {reason}.");
}
