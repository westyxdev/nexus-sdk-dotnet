using System.Text.Json;
using Microsoft.Extensions.Logging;

namespace Westyx.Nexus;

/// <summary>
/// The <c>developer</c> WIF provider. Alone among the providers it performs no token
/// exchange: the Westyx CLI already exchanged the developer's Keycloak identity for a
/// Nexus session, and this uses that session directly as the bearer.
/// </summary>
/// <remarks>
/// Only the issued Nexus session token is ever read. The Keycloak refresh token lives
/// in the CLI's own config and must never be read, stored or sent here.
/// </remarks>
internal static class WifDeveloper
{
    internal const string TokenEnv     = "WESTYX_DEV_TOKEN";
    internal const string FileName     = "dev-credentials.json";
    internal const string ConfigFolder = "westyx";

    /// <summary>Re-read cadence for an environment token whose expiry cannot be read.</summary>
    private static readonly TimeSpan EnvTokenFallbackWindow = TimeSpan.FromHours(1);

    /// <summary>Bounds the work a hostile <c>WESTYX_DEV_TOKEN</c> can cause before the claim read gives up.</summary>
    private const int MaxJwtPayloadChars = 8 * 1024;

    /// <summary>
    /// The directory the Westyx CLI writes to. Reproduces Go's <c>os.UserConfigDir()</c>
    /// rather than <c>SpecialFolder.ApplicationData</c>, which resolves to
    /// <c>$HOME/.config</c> on macOS where Go resolves to
    /// <c>$HOME/Library/Application Support</c>.
    /// </summary>
    internal static string DefaultDirectory()
    {
        string? root;
        if (OperatingSystem.IsWindows())
        {
            root = Environment.GetEnvironmentVariable("AppData");
        }
        else if (OperatingSystem.IsMacOS())
        {
            var home = Environment.GetEnvironmentVariable("HOME");
            root = string.IsNullOrEmpty(home) ? null : Path.Combine(home, "Library", "Application Support");
        }
        else
        {
            root = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
            if (string.IsNullOrEmpty(root))
            {
                var home = Environment.GetEnvironmentVariable("HOME");
                root = string.IsNullOrEmpty(home) ? null : Path.Combine(home, ".config");
            }
        }
        return string.IsNullOrEmpty(root) ? string.Empty : Path.Combine(root, ConfigFolder);
    }

    internal static string CredentialsPath() => CredentialsPath(DefaultDirectory());

    internal static string CredentialsPath(string directory)
        // No config directory means no file, never one resolved against the working directory.
        => directory.Length == 0 ? string.Empty : Path.Combine(directory, FileName);

    /// <summary>
    /// Auto-detect entry point. False when no developer credential is present for this
    /// endpoint, so the caller can report the generic no-provider error - but it throws
    /// when one IS present and unusable, because "no provider matched" would hide a
    /// condition the developer can act on.
    /// </summary>
    internal static bool TrySessionSource(
        Uri baseUri, string directory, ILogger? log, TimeProvider time,
        out Func<CancellationToken, Task<Session>> source)
    {
        source = null!;
        if (!Probe(baseUri, directory, log, time, out var reason))
        {
            if (reason is not null) throw new NexusWifNotConfiguredException(reason);
            return false;
        }
        source = ct => AcquireAsync(baseUri, directory, time, ct);
        return true;
    }

    /// <summary>
    /// Explicit-selection entry point (<c>Provider = Developer</c>). Absence is an
    /// error here, because the caller named this provider.
    /// </summary>
    internal static Func<CancellationToken, Task<Session>> RequireSessionSource(
        Uri baseUri, string directory, ILogger? log, TimeProvider time)
    {
        if (!Probe(baseUri, directory, log, time, out var reason))
            throw new NexusWifNotConfiguredException(reason ?? NotConfiguredMessage(baseUri, directory));
        return ct => AcquireAsync(baseUri, directory, time, ct);
    }

    internal static string NotConfiguredMessage(Uri baseUri, string directory)
        => $"No Developer WIF credential for {baseUri.Authority} (checked {TokenEnv} and " +
           $"{CredentialsPath(directory)}). Run 'westyx dev setup' for local development.";

    /// <summary>
    /// Answers "would <see cref="AcquireAsync"/> succeed right now". A non-null
    /// <paramref name="failureReason"/> on a false result means a credential is
    /// present but unusable; a null one means none is present at all.
    /// </summary>
    internal static bool Probe(
        Uri baseUri, string directory, ILogger? log, TimeProvider time, out string? failureReason)
    {
        failureReason = null;

        // Judged here as well as on acquire, so the two paths cannot disagree.
        if (EnvToken() is not null)
        {
            if (EnvSession(time) is not null) return true;
            failureReason = EnvTokenUnusableMessage();
            return false;
        }

        // A missing file is "not present"; a malformed one is "present but
        // unusable" and its reason reaches the caller.
        IReadOnlyList<DevCredentialEntry> entries;
        try
        {
            entries = DevCredentialsFile.Read(CredentialsPath(directory));
        }
        catch (NexusWifNotConfiguredException ex)
        {
            failureReason = ex.Message;
            return false;
        }

        var (entry, expired) = Select(entries, baseUri, time);
        if (entry is not null)
        {
            if (string.IsNullOrWhiteSpace(entry.Token))
            {
                failureReason = $"Developer WIF credentials for {baseUri.Authority} carry no token. " +
                                $"Run: westyx dev setup --service={ServiceNameOf(entry)}";
                return false;
            }
            return true;
        }

        if (expired is not null)
        {
            if (log is not null)
                Log.WifDeveloperCredentialsExpired(
                    log, baseUri.Authority, expired.ExpiresAt ?? DateTimeOffset.MinValue,
                    NexusClient.SessionRefreshWindow, ServiceNameOf(expired));
            failureReason = UnusableMessage(baseUri, expired);
            return false;
        }

        // Entries for other services are a normal state - the generic no-provider report.
        return false;
    }

    /// <summary>
    /// Read fresh on every call, so a <c>westyx dev setup</c> run while the process is
    /// alive is picked up on the next refresh.
    /// </summary>
    internal static Task<Session> AcquireAsync(
        Uri baseUri, string directory, TimeProvider time, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        if (EnvToken() is not null)
        {
            return EnvSession(time) is { } envSession
                ? Task.FromResult(envSession)
                : throw new NexusWifNotConfiguredException(EnvTokenUnusableMessage());
        }

        var entries = DevCredentialsFile.Read(CredentialsPath(directory));
        var (entry, expired) = Select(entries, baseUri, time);

        if (entry is null)
        {
            if (expired is not null)
                throw new NexusWifNotConfiguredException(UnusableMessage(baseUri, expired));
            throw new NexusWifNotConfiguredException(NotConfiguredMessage(baseUri, directory));
        }

        if (string.IsNullOrWhiteSpace(entry.Token))
            throw new NexusWifNotConfiguredException(
                $"Developer WIF credentials for {baseUri.Authority} carry no token. " +
                $"Run: westyx dev setup --service={ServiceNameOf(entry)}");

        return Task.FromResult(NewSession(entry.Token.Trim(), entry.ExpiresAt!.Value));
    }

    /// <summary>
    /// Picks the usable entry for this endpoint, preferring the longest-lived one.
    /// The second component is the most recently unusable match, which carries the
    /// name the remedy message needs.
    /// </summary>
    /// <remarks>
    /// The cutoff is <c>now + SessionRefreshWindow</c>, not <c>now</c>: an entry that
    /// outlives only <c>now</c> is expiring-soon to the very next request, which finds
    /// and installs the same entry again - a file read and a refresh per request.
    /// </remarks>
    private static (DevCredentialEntry? Live, DevCredentialEntry? Expired) Select(
        IReadOnlyList<DevCredentialEntry> entries, Uri baseUri, TimeProvider time)
    {
        DevCredentialEntry? live = null;
        DevCredentialEntry? expired = null;
        var usableAfter = time.GetUtcNow() + NexusClient.SessionRefreshWindow;

        foreach (var entry in entries)
        {
            if (!MatchesEndpoint(entry.Endpoint, baseUri)) continue;

            // A missing expiry counts as expired: never guess a credential is valid.
            if (entry.ExpiresAt is { } expiresAt && expiresAt > usableAfter)
            {
                if (live is null || expiresAt > live.ExpiresAt) live = entry;
            }
            else if (expired is null || (entry.ExpiresAt ?? DateTimeOffset.MinValue) > (expired.ExpiresAt ?? DateTimeOffset.MinValue))
            {
                expired = entry;
            }
        }

        return (live, expired);
    }

    /// <summary>
    /// On authority rather than the raw string, so a trailing slash, a differing scheme
    /// spelling or an explicit <c>:443</c> cannot defeat a matching entry.
    /// </summary>
    private static bool MatchesEndpoint(string? endpoint, Uri baseUri)
        => !string.IsNullOrWhiteSpace(endpoint)
           && Uri.TryCreate(endpoint, UriKind.Absolute, out var uri)
           && string.Equals(uri.Scheme, baseUri.Scheme, StringComparison.OrdinalIgnoreCase)
           && string.Equals(uri.Authority, baseUri.Authority, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// Shared by the probe and the acquire path so the two cannot drift. One wording
    /// covers both already-expired and expiring-inside-the-window: the remedy is the
    /// same either way.
    /// </summary>
    private static string UnusableMessage(Uri baseUri, DevCredentialEntry unusable)
        => $"Developer WIF credentials for {baseUri.Authority} are not usable - they expire at " +
           $"{unusable.ExpiresAt ?? DateTimeOffset.MinValue:O}, within the " +
           $"{NexusClient.SessionRefreshWindow} the SDK refreshes ahead of. " +
           $"Run: westyx dev setup --service={ServiceNameOf(unusable)}";

    private static string? EnvToken()
    {
        var value = Environment.GetEnvironmentVariable(TokenEnv)?.Trim();
        return string.IsNullOrEmpty(value) ? null : value;
    }

    /// <summary>
    /// Null when the variable holds a token that does not outlive the refresh window -
    /// the same cutoff, and for the same reason, as the credentials file. A token whose
    /// <c>exp</c> cannot be read gets a short nominal lifetime, which costs nothing:
    /// the refresh that follows re-reads the variable and touches no network.
    /// </summary>
    private static Session? EnvSession(TimeProvider time)
    {
        if (EnvToken() is not { } token) return null;
        var expires = TryReadJwtExpiry(token, out var jwtExpiry)
            ? jwtExpiry
            : time.GetUtcNow() + EnvTokenFallbackWindow;
        return expires > time.GetUtcNow() + NexusClient.SessionRefreshWindow
            ? NewSession(token, expires)
            : null;
    }

    private static string EnvTokenUnusableMessage()
        => $"The session token in {TokenEnv} is not usable - it expires within the " +
           $"{NexusClient.SessionRefreshWindow} the SDK refreshes ahead of. Set a current one, or unset " +
           $"{TokenEnv} and run 'westyx dev setup' to use the credentials file.";

    private static string ServiceNameOf(DevCredentialEntry entry)
        => string.IsNullOrWhiteSpace(entry.ServiceName) ? "<service>" : entry.ServiceName.Trim();

    private static Session NewSession(string token, DateTimeOffset expires) => new()
    {
        Token       = token,
        Expires     = expires,
        // There is no exchange response to learn the kind from; /v1/sync reports
        // it, and EnsureSessionFreshAsync skips the update when it is empty.
        ServiceKind = string.Empty,
        WifProvider = WifProviderWire.ToWire(WifProvider.Developer),
    };

    /// <summary>
    /// The <c>exp</c> claim, read and never verified: the server is the authority, and
    /// this only schedules the re-read and the expired-credential error.
    /// </summary>
    internal static bool TryReadJwtExpiry(string token, out DateTimeOffset expires)
    {
        expires = default;

        var first = token.IndexOf('.', StringComparison.Ordinal);
        if (first <= 0) return false;
        // The start-index overloads take no StringComparison; searching for a char
        // from an index is ordinal by definition.
        var second = token.IndexOf('.', first + 1);
        if (second <= first + 1) return false;
        if (token.IndexOf('.', second + 1) >= 0) return false;

        var payload = token.AsSpan(first + 1, second - first - 1);
        if (payload.Length > MaxJwtPayloadChars) return false;

        byte[] decoded;
        try
        {
            decoded = DecodeBase64Url(payload);
        }
        catch (FormatException)
        {
            return false;
        }

        try
        {
            using var doc = JsonDocument.Parse(decoded);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return false;
            if (!doc.RootElement.TryGetProperty("exp", out var exp)) return false;
            if (exp.ValueKind != JsonValueKind.Number || !exp.TryGetInt64(out var seconds)) return false;
            expires = DateTimeOffset.FromUnixTimeSeconds(seconds);
            return true;
        }
        catch (Exception ex) when (ex is JsonException or ArgumentOutOfRangeException)
        {
            return false;
        }
    }

    private static byte[] DecodeBase64Url(ReadOnlySpan<char> segment)
    {
        var padding = (4 - (segment.Length % 4)) % 4;
        // '-'/'_' are the base64url alphabet; Convert.FromBase64 needs '+'/'/'.
        var buffer = new char[segment.Length + padding];
        for (var i = 0; i < segment.Length; i++)
        {
            buffer[i] = segment[i] switch
            {
                '-' => '+',
                '_' => '/',
                var c => c,
            };
        }
        for (var i = segment.Length; i < buffer.Length; i++) buffer[i] = '=';
        return Convert.FromBase64CharArray(buffer, 0, buffer.Length);
    }
}
