using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Primitives;
using System.Diagnostics.CodeAnalysis;
using System.Text;

namespace Westyx.Nexus.DependencyInjection;

/// <summary>
/// Publishes a change token that fires after every Nexus sync, so
/// <c>IOptionsMonitor&lt;T&gt;</c> re-binds secret-backed options when a secret
/// rotates. Registered once per container; every
/// <c>AddWestyxNexusSecrets&lt;T&gt;()</c> call shares it.
/// </summary>
internal sealed class NexusSecretsChangeSignal : IDisposable
{
    private ConfigurationReloadToken _token = new();
    private readonly Lock _gate = new();
    private NexusClient? _client;
    private IDisposable? _subscription;
    private bool _disposed;

    /// <summary>
    /// Subscribes to the client, once. Called lazily on first use so that registering
    /// <c>AddWestyxNexusSecrets&lt;T&gt;()</c> does not itself force the client to
    /// initialise; <c>Configure</c> runs again on every snapshot scope and monitor
    /// reload, so a repeat for the same client must be a no-op.
    /// </summary>
    internal void Attach(NexusClient client)
    {
        if (ReferenceEquals(Volatile.Read(ref _client), client)) return;
        lock (_gate)
        {
            // A Configure racing the container's disposal must not leave a callback behind.
            if (_disposed || ReferenceEquals(_client, client)) return;
            _subscription?.Dispose();
            _subscription = client.AddSyncCallback(Signal);
            Volatile.Write(ref _client, client);
        }
    }

    internal IChangeToken GetChangeToken() => _token;

    private void Signal() => Interlocked.Exchange(ref _token, new ConfigurationReloadToken()).OnReload();

    /// <summary>The container disposes this singleton; the client may outlive it.</summary>
    public void Dispose()
    {
        lock (_gate)
        {
            _disposed = true;
            _subscription?.Dispose();
            _subscription = null;
            Volatile.Write(ref _client, null);
        }
    }
}

internal sealed class NexusSecretsChangeTokenSource<TOptions> : IOptionsChangeTokenSource<TOptions>
{
    private readonly NexusSecretsChangeSignal _signal;

    internal NexusSecretsChangeTokenSource(NexusSecretsChangeSignal signal) => _signal = signal;

    public string? Name => Options.DefaultName;

    public IChangeToken GetChangeToken() => _signal.GetChangeToken();
}

/// <summary>
/// Populates <typeparamref name="TOptions"/> from the Nexus secret cache.
/// </summary>
/// <remarks>
/// <para>
/// Binding goes through a <b>throwaway</b> <see cref="IConfigurationRoot"/> built
/// from an in-memory dictionary, then discarded. This is deliberate and is not
/// the thing the "secrets do not go into IConfiguration" design forbids: the
/// prohibited thing is putting secrets into the <i>application's</i>
/// configuration root, where <c>GetDebugView()</c> and <c>AsEnumerable()</c> can
/// reach them. This root is local to one bind call,
/// is never registered in the container, and is unreachable from application
/// code. Using it buys the full, well-tested binder - nested types, collections,
/// type conversion - instead of a hand-rolled reflection walk.
/// </para>
/// </remarks>
internal sealed class NexusSecretsConfigureOptions<TOptions> : IConfigureOptions<TOptions>
    where TOptions : class
{
    private readonly Func<NexusClient> _clientAccessor;
    private readonly NexusSecretsChangeSignal _signal;
    private readonly string _prefix;

    internal NexusSecretsConfigureOptions(Func<NexusClient> clientAccessor, NexusSecretsChangeSignal signal, string prefix)
    {
        _clientAccessor = clientAccessor;
        _signal = signal;
        _prefix = prefix;
    }

    // The requirement cannot be declared here: IConfigureOptions<TOptions>.Configure
    // carries no annotation, and IL2046/IL3051 require them to match. It is declared
    // where a consumer can act on it instead - AddWestyxNexusSecrets<T> is the only
    // public route to this type and carries both attributes, so an application
    // publishing trimmed or AOT is warned at the call it wrote.
    [UnconditionalSuppressMessage("Trimming", "IL2026",
        Justification = "Declared on AddWestyxNexusSecrets<T>, the only public entry point.")]
    [UnconditionalSuppressMessage("AOT", "IL3050",
        Justification = "Declared on AddWestyxNexusSecrets<T>, the only public entry point.")]
    public void Configure(TOptions options)
    {
        var client = _clientAccessor();
        _signal.Attach(client);

        var matched = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
        var prefixWithSeparator = _prefix + ".";

        foreach (var (key, value) in client.GetAllSecrets())
        {
            if (!key.StartsWith(prefixWithSeparator, StringComparison.OrdinalIgnoreCase)) continue;

            // Under the prefix stripe, a key of stripe.api_key binds to the ApiKey
            // property, and a further dot makes a nested section instead.
            var remainder = key[prefixWithSeparator.Length..];
            if (remainder.Length == 0) continue;

            var segments = remainder.Split('.');
            matched[string.Join(ConfigurationPath.KeyDelimiter, segments)] = value;

            // Nexus keys are snake_case by convention; .NET properties are
            // PascalCase. The binder matches case-insensitively but not across
            // an underscore, so "api_key" would never find ApiKey. Emit the
            // normalised form alongside the literal one, so a POCO may declare
            // either ApiKey or Api_key and both resolve.
            var normalised = string.Join(ConfigurationPath.KeyDelimiter, Array.ConvertAll(segments, ToPascalCase));
            if (!normalised.Equals(string.Join(ConfigurationPath.KeyDelimiter, segments), StringComparison.Ordinal))
                matched[normalised] = value;
        }

        if (matched.Count == 0) return;

        var scratch = new ConfigurationBuilder().AddInMemoryCollection(matched).Build();
        scratch.Bind(options);
    }

    /// <summary>
    /// <c>api_key</c> → <c>ApiKey</c>. Leaves a segment with no separator
    /// untouched so an already-PascalCase key is not mangled.
    /// </summary>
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
        return buffer.ToString();
    }

    private static readonly char[] SnakeSeparators = ['_', '-'];
}
