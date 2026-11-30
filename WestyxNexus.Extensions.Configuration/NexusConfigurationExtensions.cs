using Microsoft.Extensions.Configuration;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Westyx.Nexus;

/// <summary>
/// Reads Nexus configs from a <see cref="NexusClient"/> and exposes them as an
/// <see cref="IConfigurationProvider"/>.
/// <para>
/// Values are flattened the way the built-in JSON provider flattens them - a nested
/// object becomes <c>parent:child</c>, an array becomes <c>parent:0</c> - which is
/// what makes <c>Configure&lt;T&gt;(config.GetSection("database"))</c> bind.
/// </para>
/// <para>
/// Nexus keys conventionally use a dot (<c>database.host</c>) and
/// <see cref="IConfiguration"/>'s section separator is a colon, so every dotted key
/// is emitted <b>twice</b>: colon-separated for section navigation and binding, and
/// in its original form so <c>configuration["database.host"]</c> still resolves.
/// Segments containing <c>_</c> or <c>-</c> also emit a PascalCase alias (e.g.
/// <c>checkout:max_items</c> -&gt; <c>checkout:MaxItems</c>) so POCO options bind
/// without <c>[ConfigurationKeyName]</c>; explicit literal keys always take
/// precedence, and section enumeration (<c>GetChildren()</c> / dictionary binding)
/// will see both the literal key and its alias.
/// </para>
/// <para>
/// With the SSE stream running, every sync that returns new data raises
/// <see cref="ConfigurationProvider.OnReload"/>, so <c>IOptionsMonitor&lt;T&gt;</c>
/// consumers update without a restart.
/// </para>
/// </summary>
public sealed class NexusConfigurationProvider : ConfigurationProvider, IDisposable
{
    /// <summary>Prefix under which opted-in secrets are placed.</summary>
    public const string SecretsSectionPrefix = "Secrets";

    private readonly NexusClient _client;
    private readonly bool _includeSecrets;
    private readonly bool _ownsClient;
    private readonly IDisposable _subscription;

    internal NexusConfigurationProvider(NexusClient client, bool includeSecrets, bool ownsClient = false)
    {
        _client = client;
        _includeSecrets = includeSecrets;
        _ownsClient = ownsClient;
        _subscription = client.AddSyncCallback(Refresh);
    }

    internal NexusClient ClientForTests => _client;

    /// <summary>
    /// Stops reloading from the client, and disposes it when this provider's source
    /// created it. <see cref="ConfigurationManager"/> and <see cref="ConfigurationRoot"/>
    /// call this when they rebuild or dispose their providers.
    /// </summary>
    public void Dispose()
    {
        _subscription.Dispose();
        if (_ownsClient) _client.Dispose();
    }

    /// <inheritdoc/>
    public override void Load() => Data = BuildData();

    internal void Refresh()
    {
        Data = BuildData();
        OnReload();
    }

    private Dictionary<string, string?> BuildData()
    {
        var data = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        var aliases = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);

        // Sort keys ordinally so alias collisions (e.g. max-items vs max_items) resolve deterministically.
        foreach (var (key, value) in _client.GetAllConfigs().OrderBy(static kv => kv.Key, StringComparer.Ordinal))
            AddValue(data, aliases, key, value);

        foreach (var (aliasKey, aliasVal) in aliases)
            data.TryAdd(aliasKey, aliasVal);

        if (_includeSecrets)
        {
            // Opt-in only: everything under this prefix is readable by
            // GetDebugView() and AsEnumerable(). Secrets take precedence over configs under Secrets:.
            var secretLiterals = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var secretAliases = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
            foreach (var (key, value) in _client.GetAllSecrets().OrderBy(static kv => kv.Key, StringComparer.Ordinal))
            {
                var literal = Combine(SecretsSectionPrefix, ToSectionPath(key));
                data[literal] = value;
                secretLiterals.Add(literal);
                var normalized = ToNormalizedSectionPath(literal);
                if (!normalized.Equals(literal, StringComparison.OrdinalIgnoreCase))
                    secretAliases.TryAdd(normalized, value);
            }
            foreach (var (aliasKey, aliasVal) in secretAliases)
            {
                if (!secretLiterals.Contains(aliasKey))
                    data[aliasKey] = aliasVal;
            }
        }

        return data;
    }

    private static void AddValue(
        Dictionary<string, string?> data,
        Dictionary<string, string?> aliases,
        string key,
        JsonElement value)
    {
        Flatten(data, aliases, ToSectionPath(key), value);

        // The dotted form, for code reading configuration["a.b"]. Scalars only - a
        // dotted key pointing at an object resolves to nothing useful.
        if (key.Contains('.', StringComparison.Ordinal) && IsScalar(value))
            data[key] = ScalarToString(value);
    }

    private static string ToSectionPath(string key) => key.Replace('.', ':');

    private static string ToNormalizedSectionPath(string path)
    {
        var segments = path.Split(ConfigurationPath.KeyDelimiter);
        return string.Join(ConfigurationPath.KeyDelimiter, Array.ConvertAll(segments, ToPascalCase));
    }

    // Mirrors NexusSecretsConfigureOptions.ToPascalCase so snake_case/kebab-case config keys bind to PascalCase POCO properties.
    private static string ToPascalCase(string segment)
    {
        if (segment.IndexOfAny(SnakeSeparators) < 0) return segment;

        var buffer = new StringBuilder(segment.Length);
        var capitaliseNext = true;
        foreach (var ch in segment)
        {
            if (ch is '_' or '-')
            {
                capitaliseNext = true;
                continue;
            }
            buffer.Append(capitaliseNext ? char.ToUpperInvariant(ch) : ch);
            capitaliseNext = false;
        }
        return buffer.Length == 0 ? segment : buffer.ToString();
    }

    private static readonly char[] SnakeSeparators = ['_', '-'];

    private static bool IsScalar(JsonElement value) =>
        value.ValueKind is not (JsonValueKind.Object or JsonValueKind.Array);

    /// <summary>
    /// Mirrors <c>JsonConfigurationFileParser</c>: objects contribute
    /// <c>path:property</c>, arrays <c>path:index</c>, scalars terminate.
    /// </summary>
    private static void Flatten(
        Dictionary<string, string?> data,
        Dictionary<string, string?> aliases,
        string path,
        JsonElement value)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                foreach (var property in value.EnumerateObject())
                    Flatten(data, aliases, Combine(path, property.Name), property.Value);
                break;

            case JsonValueKind.Array:
                var index = 0;
                foreach (var item in value.EnumerateArray())
                {
                    Flatten(data, aliases, Combine(path, index.ToString(CultureInfo.InvariantCulture)), item);
                    index++;
                }
                break;

            default:
                var scalar = ScalarToString(value);
                data[path] = scalar;
                var normalized = ToNormalizedSectionPath(path);
                if (!normalized.Equals(path, StringComparison.OrdinalIgnoreCase))
                    aliases.TryAdd(normalized, scalar);
                break;
        }
    }

    private static string Combine(string path, string segment) =>
        path.Length == 0 ? segment : path + ConfigurationPath.KeyDelimiter + segment;

    private static string? ScalarToString(JsonElement value) => value.ValueKind switch
    {
        JsonValueKind.String => value.GetString(),
        JsonValueKind.True   => "True",
        JsonValueKind.False  => "False",
        JsonValueKind.Null   => null,
        // Numbers keep their raw JSON text, which round-trips exactly.
        _                    => value.GetRawText(),
    };
}

/// <summary>
/// Integrates Westyx Nexus with <see cref="IConfigurationBuilder"/>.
/// <para>
/// From a <see cref="NexusConfig"/>, the initial sync blocks inside
/// <see cref="Build"/> and <c>enableStream: true</c> (the default) starts the SSE
/// live-update stream. From an existing <see cref="NexusClient"/>, the caller owns
/// both the client's lifetime and its <see cref="NexusClient.ConnectStream"/> call.
/// </para>
/// </summary>
public sealed class NexusConfigurationSource : IConfigurationSource
{
    private readonly NexusConfig? _config;
    private readonly NexusClient? _existingClient;
    private readonly bool _enableStream;
    private readonly bool _includeSecrets;

    /// <summary>
    /// Initialises the source from a <see cref="NexusConfig"/>.
    /// A new <see cref="NexusClient"/> is created inside <see cref="Build"/>.
    /// </summary>
    public NexusConfigurationSource(NexusConfig config, bool enableStream = true, bool includeSecrets = false)
    {
        ArgumentNullException.ThrowIfNull(config);
        _config = config;
        _enableStream = enableStream;
        _includeSecrets = includeSecrets;
    }

    /// <summary>
    /// Initialises the source from an existing <see cref="NexusClient"/>.
    /// The caller retains ownership of the client.
    /// </summary>
    public NexusConfigurationSource(NexusClient client, bool enableStream = false, bool includeSecrets = false)
    {
        ArgumentNullException.ThrowIfNull(client);
        _existingClient = client;
        _enableStream = enableStream;
        _includeSecrets = includeSecrets;
    }

    /// <inheritdoc/>
    public IConfigurationProvider Build(IConfigurationBuilder builder)
    {
        if (_existingClient is not null)
            return new NexusConfigurationProvider(_existingClient, _includeSecrets);

        // Build is synchronous by contract, so the initial sync has to be waited
        // for. Task.Run keeps the awaits off the calling thread, which on a host
        // with a SynchronizationContext is the difference between a wait and a
        // deadlock.
        var client = Task.Run(() => NexusClient.CreateAsync(_config!)).GetAwaiter().GetResult();
        if (_enableStream) client.ConnectStream();
        else client.StartTtlRefresh();

        // A rebuild creates a new provider and client and disposes this pair.
        return new NexusConfigurationProvider(client, _includeSecrets, ownsClient: true);
    }
}

/// <summary>
/// Extension methods for adding Westyx Nexus to <see cref="IConfigurationBuilder"/>.
/// </summary>
public static class NexusConfigurationBuilderExtensions
{
    /// <summary>
    /// Adds Westyx Nexus as a configuration source.
    ///
    /// Performs a blocking initial sync so that all Nexus config values are
    /// available immediately after <c>builder.Build()</c> returns. When
    /// <paramref name="enableStream"/> is <c>true</c> (the default) the SSE
    /// live-update stream is started and <c>IOptionsMonitor&lt;T&gt;</c>
    /// consumers receive live reloads whenever a config value changes.
    /// </summary>
    /// <param name="builder">The configuration builder.</param>
    /// <param name="config">Client configuration.</param>
    /// <param name="enableStream">Start the SSE live-update stream; without it the client syncs once per TTL.</param>
    /// <param name="includeSecrets">
    /// <b>Opt in to placing secrets in <see cref="IConfiguration"/>. Default
    /// <c>false</c>, and leaving it false is strongly recommended.</b>
    /// <para>
    /// .NET cannot mark a configuration value as secret. Once a value is in the
    /// configuration tree, <c>GetDebugView()</c> prints it and
    /// <c>configuration.AsEnumerable()</c> walks it - so whether it leaks depends on
    /// every piece of code that touches the configuration root, including code you
    /// did not write.
    /// </para>
    /// <para>
    /// Values land under the <c>Secrets:</c> prefix, and
    /// <see cref="GetNexusSafeDebugView"/> redacts them from debug output. For
    /// strongly-typed access without the exposure, use
    /// <c>AddWestyxNexusSecrets&lt;T&gt;()</c> from
    /// <c>WestyxNexus.Extensions.DependencyInjection</c>: it satisfies
    /// <c>IOptions&lt;T&gt;</c> through a factory, so the value never enters the
    /// configuration tree.
    /// </para>
    /// </param>
    /// <example>
    /// <code>
    /// builder.Configuration.AddWestyx(new NexusConfig
    /// {
    ///     BaseUrl = "https://my-slug.westyx.dev",
    ///     ApiKey  = "wxs_...",
    /// });
    ///
    /// // A Nexus config key "database.host" is reachable both ways:
    /// //   configuration["database:host"]  (section-navigable, binds)
    /// //   configuration["database.host"]  (original flat key)
    /// builder.Services.Configure&lt;DatabaseSettings&gt;(
    ///     builder.Configuration.GetSection("database"));
    /// </code>
    /// </example>
    public static IConfigurationBuilder AddWestyx(
        this IConfigurationBuilder builder,
        NexusConfig config,
        bool enableStream = true,
        bool includeSecrets = false)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(config);
        builder.Add(new NexusConfigurationSource(config, enableStream, includeSecrets));
        return builder;
    }

    /// <summary>
    /// Adds Westyx Nexus as a configuration source using an existing
    /// <see cref="NexusClient"/> (e.g. one created with WIF authentication).
    ///
    /// The caller is responsible for the client's lifetime and for calling
    /// <see cref="NexusClient.ConnectStream"/> if live reloads are needed.
    /// </summary>
    /// <param name="builder">The configuration builder.</param>
    /// <param name="client">An already-created client.</param>
    /// <param name="enableStream">Unused for an existing client; the caller owns the stream.</param>
    /// <param name="includeSecrets">
    /// See the overload taking a <see cref="NexusConfig"/> - the same exposure
    /// applies.
    /// </param>
    public static IConfigurationBuilder AddWestyx(
        this IConfigurationBuilder builder,
        NexusClient client,
        bool enableStream = false,
        bool includeSecrets = false)
    {
        ArgumentNullException.ThrowIfNull(builder);
        ArgumentNullException.ThrowIfNull(client);
        builder.Add(new NexusConfigurationSource(client, enableStream, includeSecrets));
        return builder;
    }

    /// <summary>
    /// Like <c>IConfigurationRoot.GetDebugView()</c>, but redacts every value
    /// that originated from a Nexus provider. Only needed with
    /// <c>includeSecrets: true</c>: the parameterless <c>GetDebugView()</c> cannot
    /// know which values are sensitive.
    /// </summary>
    public static string GetNexusSafeDebugView(this IConfigurationRoot root)
    {
        ArgumentNullException.ThrowIfNull(root);
        return root.GetDebugView(static ctx =>
            ctx.ConfigurationProvider is NexusConfigurationProvider
                ? "[REDACTED]"
                : ctx.Value ?? string.Empty);
    }
}
