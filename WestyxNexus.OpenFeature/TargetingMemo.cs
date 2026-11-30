using System.Collections.Concurrent;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Westyx.Nexus.OpenFeature;

/// <summary>
/// Caches <c>evaluate-ab</c> results per targeting key.
/// </summary>
/// <remarks>
/// <para>
/// The plain flag getter is a dictionary lookup; <c>evaluate-ab</c> is a network call. Without
/// this, an application evaluating flags per request would go from zero round trips to one per
/// evaluation. The OpenFeature specification anticipates provider-side caching - <c>CACHED</c>
/// exists in the reason set precisely for a value served from a provider cache - so this is
/// sanctioned rather than a workaround.
/// </para>
/// <para>
/// Two properties matter beyond the caching itself. A miss fetches every flag key the local
/// snapshot holds, so N evaluations while serving one request cost one round trip. And concurrent
/// misses for the same targeting key share a single in-flight call: <see cref="Lazy{T}"/> over the
/// task, published through <see cref="ConcurrentDictionary{TKey,TValue}.GetOrAdd(TKey,Func{TKey,TValue})"/>,
/// is what guarantees that - <c>GetOrAdd</c>'s factory can run more than once, but only one
/// <see cref="Lazy{T}"/> is ever published and only that one's task is started.
/// </para>
/// </remarks>
internal sealed class TargetingMemo
{
    /// <summary>The backend's documented cap for one evaluate-ab call.</summary>
    internal const int MaxKeysPerRequest = 200;

    private readonly TimeSpan _ttl;
    private readonly int _maxKeys;
    private readonly int _hardCap;
    private readonly int _sweepTarget;
    private readonly TimeSpan _addonSuppression;
    private readonly Func<DateTimeOffset> _now;

    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, Lazy<Task<IReadOnlyDictionary<string, bool>>>> _inFlight =
        new(StringComparer.Ordinal);

    // Entries plus reservations for inserts in progress; never ConcurrentDictionary.Count,
    // which takes every internal lock.
    private int _count;
    private readonly Lock _evictionGate = new();

    // Hold deadlines as UTC ticks, 0 = none: a DateTimeOffset? is not read atomically.
    private long _addonMissingUntilTicks;
    private long _environmentHeldUntilTicks;
    private long _serviceLockedHeldUntilTicks;
    private long _refusedHeldUntilTicks;

    internal TargetingMemo(TimeSpan ttl, int maxKeys, TimeSpan addonSuppression, Func<DateTimeOffset>? now = null)
    {
        _ttl = ttl;
        _maxKeys = maxKeys;
        _hardCap = maxKeys + Math.Max(1, maxKeys / 10);
        _sweepTarget = maxKeys - maxKeys / 10;
        _addonSuppression = addonSuppression;
        _now = now ?? (() => DateTimeOffset.UtcNow);
    }

    private sealed record Entry(IReadOnlyDictionary<string, bool> Values, DateTimeOffset Expires);

    /// <summary>
    /// The memo key for one user and one attribute set: a SHA-256 of the targeting key and
    /// the attributes sorted ordinally, each length-prefixed so no two inputs collide by
    /// concatenation. Hashed, so the memo holds no identifier or attribute value as a key.
    /// </summary>
    internal static string CacheKey(string targetingKey, IDictionary<string, string> attributes)
    {
        var canonical = new StringBuilder();
        Append(canonical, targetingKey);
        if (attributes.Count > 0)
        {
            var names = new string[attributes.Count];
            attributes.Keys.CopyTo(names, 0);
            Array.Sort(names, StringComparer.Ordinal);
            foreach (var name in names)
            {
                Append(canonical, name);
                Append(canonical, attributes[name]);
            }
        }
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(canonical.ToString())));

        static void Append(StringBuilder sb, string value)
            => sb.Append(value.Length.ToString(CultureInfo.InvariantCulture)).Append(':').Append(value);
    }

    /// <summary>
    /// Looks a flag up in a live entry.
    /// </summary>
    /// <remarks>
    /// <paramref name="value"/> is meaningful only when this returns <c>true</c>. A live entry
    /// that does not carry the key means the flag was absent from the snapshot when the entry was
    /// built, and the caller must not read that as a targeted <c>false</c>.
    /// </remarks>
    internal bool TryLookup(string cacheKey, string flagKey, out bool value)
    {
        value = false;
        if (!_entries.TryGetValue(cacheKey, out var entry))
            return false;
        if (_now() > entry.Expires)
            return false;
        return entry.Values.TryGetValue(flagKey, out value);
    }

    private bool Active(ref long untilTicks)
    {
        var until = Interlocked.Read(ref untilTicks);
        return until != 0 && _now().UtcTicks < until;
    }

    /// <summary>Starts a hold; true when none was running before.</summary>
    private bool Start(ref long untilTicks)
        => Interlocked.Exchange(ref untilTicks, (_now() + _addonSuppression).UtcTicks) == 0;

    /// <summary>
    /// Whether a recent answer reported the AB Testing add-on inactive, so the provider should
    /// serve the snapshot without a request.
    /// </summary>
    internal bool AddonSuppressed => Active(ref _addonMissingUntilTicks);

    /// <summary>Starts a suppression window after an add-on-not-available answer.</summary>
    internal void SuppressAddon() => Start(ref _addonMissingUntilTicks);

    /// <summary>
    /// Clears the suppression and every hold. Called on any success - clearing on success rather
    /// than only letting the window lapse is what stops either behaving like a latch.
    /// </summary>
    internal void ClearAddonSuppression()
    {
        Interlocked.Exchange(ref _addonMissingUntilTicks, 0);
        Interlocked.Exchange(ref _environmentHeldUntilTicks, 0);
        Interlocked.Exchange(ref _serviceLockedHeldUntilTicks, 0);
        Interlocked.Exchange(ref _refusedHeldUntilTicks, 0);
    }

    /// <summary>Whether a recent answer said the environment is switched off, so nothing is sent.</summary>
    internal bool EnvironmentHeld => Active(ref _environmentHeldUntilTicks);

    /// <summary>Starts a hold after a switched-off-environment answer; true when none was running before.</summary>
    internal bool HoldEnvironment() => Start(ref _environmentHeldUntilTicks);

    /// <summary>Whether a recent answer said the service is locked down, so nothing is sent.</summary>
    internal bool ServiceLockedHeld => Active(ref _serviceLockedHeldUntilTicks);

    /// <summary>Starts a hold after a 423 service_locked answer; true when none was running before.</summary>
    internal bool HoldServiceLocked() => Start(ref _serviceLockedHeldUntilTicks);

    /// <summary>Whether a recent answer was a permanent refusal (401, 404, 410), so nothing is sent.</summary>
    internal bool RefusedHeld => Active(ref _refusedHeldUntilTicks);

    /// <summary>Starts a hold after a permanent refusal; true when none was running before.</summary>
    internal bool HoldRefused() => Start(ref _refusedHeldUntilTicks);

    /// <summary>
    /// Replaces one entry, or inserts it within the bound.
    /// </summary>
    /// <remarks>
    /// At <c>maxKeys</c> one inserter sweeps (expired entries, then the earliest-expiring down to
    /// 90 %), so the O(N) work runs once per N/10 inserts rather than once per insert. Inserters
    /// that find the sweep taken do not wait; past the 10 % slack they drop the entry, which costs
    /// a later cache miss and never an answer.
    /// </remarks>
    internal void Store(string cacheKey, IReadOnlyDictionary<string, bool> values)
    {
        var entry = new Entry(values, _now().Add(_ttl));
        while (true)
        {
            if (_entries.TryGetValue(cacheKey, out var existing))
            {
                if (_entries.TryUpdate(cacheKey, entry, existing)) return;
                continue;
            }

            var reserved = Interlocked.Increment(ref _count);
            if (reserved > _maxKeys && !TrySweep() && reserved > _hardCap)
            {
                Interlocked.Decrement(ref _count);
                return;
            }
            if (_entries.TryAdd(cacheKey, entry)) return;
            Interlocked.Decrement(ref _count);
        }
    }

    private bool TrySweep()
    {
        if (!_evictionGate.TryEnter()) return false;
        try
        {
            var now = _now();
            var live = new List<KeyValuePair<string, Entry>>(_entries.Count);
            foreach (var pair in _entries)
            {
                if (now > pair.Value.Expires) Remove(pair);
                else live.Add(pair);
            }

            if (Volatile.Read(ref _count) > _sweepTarget)
            {
                live.Sort(static (a, b) => a.Value.Expires.CompareTo(b.Value.Expires));
                foreach (var pair in live)
                {
                    if (Volatile.Read(ref _count) <= _sweepTarget) break;
                    Remove(pair);
                }
            }
            return true;
        }
        finally
        {
            _evictionGate.Exit();
        }
    }

    // The pair form removes only the entry the sweep saw, never one stored since.
    private void Remove(KeyValuePair<string, Entry> pair)
    {
        if (_entries.TryRemove(pair)) Interlocked.Decrement(ref _count);
    }

    /// <summary>
    /// Runs evaluate-ab for one user and attribute set, or awaits the call another caller
    /// already started for the same <paramref name="cacheKey"/>.
    /// </summary>
    internal async Task<IReadOnlyDictionary<string, bool>> FetchOnceAsync(
        string cacheKey,
        string targetingKey,
        IReadOnlyList<string> keys,
        IDictionary<string, string> attributes,
        Func<IReadOnlyList<string>, string, IDictionary<string, string>, Task<IReadOnlyDictionary<string, bool>>> evaluate)
    {
        var lazy = _inFlight.GetOrAdd(
            cacheKey,
            _ => new Lazy<Task<IReadOnlyDictionary<string, bool>>>(
                () => EvaluateAllAsync(keys, targetingKey, attributes, evaluate),
                LazyThreadSafetyMode.ExecutionAndPublication));

        try
        {
            return await lazy.Value.ConfigureAwait(false);
        }
        finally
        {
            // Only this call: a late waiter must not remove a newer call for the same key.
            _inFlight.TryRemove(KeyValuePair.Create(cacheKey, lazy));
        }
    }

    /// <summary>
    /// Evaluates every key for one user, splitting at the backend's per-call cap.
    /// </summary>
    /// <remarks>
    /// A failure in any chunk fails the whole call. Merging a successful chunk with a missing one
    /// would hand back a targeted answer for some flags and a stale one for others inside a single
    /// evaluation, while the reason code claimed both were targeted.
    /// </remarks>
    private static async Task<IReadOnlyDictionary<string, bool>> EvaluateAllAsync(
        IReadOnlyList<string> keys,
        string targetingKey,
        IDictionary<string, string> attributes,
        Func<IReadOnlyList<string>, string, IDictionary<string, string>, Task<IReadOnlyDictionary<string, bool>>> evaluate)
    {
        // The endpoint's keys field is required and rejects an empty array, and there would be
        // nothing to evaluate anyway.
        if (keys.Count == 0)
            return new Dictionary<string, bool>(0, StringComparer.Ordinal);

        if (keys.Count <= MaxKeysPerRequest)
            return await evaluate(keys, targetingKey, attributes).ConfigureAwait(false);

        var merged = new Dictionary<string, bool>(keys.Count, StringComparer.Ordinal);
        for (var start = 0; start < keys.Count; start += MaxKeysPerRequest)
        {
            var count = Math.Min(MaxKeysPerRequest, keys.Count - start);
            var chunk = new string[count];
            for (var i = 0; i < count; i++)
                chunk[i] = keys[start + i];

            var results = await evaluate(chunk, targetingKey, attributes).ConfigureAwait(false);
            foreach (var (key, value) in results)
                merged[key] = value;
        }
        return merged;
    }

    /// <summary>Entry count, for tests asserting the memo stays bounded.</summary>
    internal int EntryCountForTests => _entries.Count;
}
