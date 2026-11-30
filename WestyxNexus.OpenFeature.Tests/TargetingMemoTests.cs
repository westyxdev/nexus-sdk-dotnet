using System.Collections.Concurrent;
using System.Diagnostics;
using Westyx.Nexus.OpenFeature;
using Xunit;

namespace WestyxNexus.OpenFeature.Tests;

/// <summary>
/// The memo's own invariants: an unambiguous attribute-aware key, a bound that holds
/// under concurrent inserts without an O(N) scan per insert, and in-flight bookkeeping
/// that never drops a newer call.
/// </summary>
public sealed class TargetingMemoTests
{
    private static readonly IReadOnlyDictionary<string, bool> On = new Dictionary<string, bool> { ["f"] = true };

    [Fact]
    public void CacheKeyIgnoresAttributeOrder()
    {
        var a = TargetingMemo.CacheKey("u", new Dictionary<string, string> { ["a"] = "1", ["b"] = "2" });
        var b = TargetingMemo.CacheKey("u", new Dictionary<string, string> { ["b"] = "2", ["a"] = "1" });

        Assert.Equal(a, b);
    }

    [Theory]
    [InlineData("ab", "", "", "a", "b", "")]
    [InlineData("u", "a", "bc", "u", "ab", "c")]
    [InlineData("u", "plan", "free", "u", "plan", "pro")]
    public void CacheKeyIsUnambiguous(string k1, string n1, string v1, string k2, string n2, string v2)
    {
        static Dictionary<string, string> Attrs(string n, string v) => n.Length == 0 ? [] : new() { [n] = v };

        Assert.NotEqual(TargetingMemo.CacheKey(k1, Attrs(n1, v1)), TargetingMemo.CacheKey(k2, Attrs(n2, v2)));
    }

    [Fact]
    public void CacheKeyCarriesNoAttributeValue()
    {
        var key = TargetingMemo.CacheKey("user-7", new Dictionary<string, string> { ["email"] = "a@example.com" });

        Assert.DoesNotContain("example.com", key, StringComparison.Ordinal);
        Assert.DoesNotContain("user-7", key, StringComparison.Ordinal);
    }

    [Fact]
    public async Task HighCardinalityInsertsStayBoundedAndFast()
    {
        var memo = new TargetingMemo(TimeSpan.FromMinutes(5), maxKeys: 1000, TimeSpan.FromMinutes(5));
        var maxSeen = 0;
        using var done = new CancellationTokenSource();
        var watcher = Task.Run(() =>
        {
            while (!done.IsCancellationRequested)
            {
                var c = memo.EntryCountForTests;
                if (c > Volatile.Read(ref maxSeen)) Volatile.Write(ref maxSeen, c);
                Thread.Yield();
            }
        }, TestContext.Current.CancellationToken);

        var watch = Stopwatch.StartNew();
        Parallel.For(0, 8, t =>
        {
            for (var i = 0; i < 12_500; i++)
                memo.Store($"k-{t}-{i}", On);
        });
        watch.Stop();
        done.Cancel();
        await watcher;

        Assert.True(Volatile.Read(ref maxSeen) <= 1100, $"memo reached {maxSeen} entries");
        Assert.True(memo.EntryCountForTests <= 1100);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(10), $"100 000 inserts took {watch.Elapsed}");
    }

    [Fact]
    public async Task ALateWaiterDoesNotRemoveANewerInFlightCall()
    {
        var memo = new TargetingMemo(TimeSpan.FromMinutes(5), 100, TimeSpan.FromMinutes(5));
        var calls = 0;
        var first = new TaskCompletionSource<IReadOnlyDictionary<string, bool>>();
        var second = new TaskCompletionSource<IReadOnlyDictionary<string, bool>>();
        Task<IReadOnlyDictionary<string, bool>> Evaluate(IReadOnlyList<string> keys, string user, IDictionary<string, string> attrs)
            => Interlocked.Increment(ref calls) == 1 ? first.Task : second.Task;
        IReadOnlyList<string> flagKeys = ["f"];
        var attrs = new Dictionary<string, string>();

        var a = memo.FetchOnceAsync("key", "user", flagKeys, attrs, Evaluate);
        var b = memo.FetchOnceAsync("key", "user", flagKeys, attrs, Evaluate);
        Task<IReadOnlyDictionary<string, bool>>? c = null;
        // Runs inline as soon as A finishes - before B's own bookkeeping has run.
        _ = a.ContinueWith(_ => c = memo.FetchOnceAsync("key", "user", flagKeys, attrs, Evaluate),
            CancellationToken.None, TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);

        first.SetResult(On);
        await Task.WhenAll(a, b);
        Assert.NotNull(c);
        var d = memo.FetchOnceAsync("key", "user", flagKeys, attrs, Evaluate);

        Assert.Equal(2, Volatile.Read(ref calls));
        second.SetResult(On);
        await Task.WhenAll(c, d);
    }

    [Fact]
    public void HoldsAreClearedAtomically()
    {
        var memo = new TargetingMemo(TimeSpan.FromMinutes(5), 100, TimeSpan.FromMinutes(5));
        var until = DateTime.UtcNow.AddMilliseconds(500);
        // Parallel.For rethrows any exception from a worker, which fails the test.
        Parallel.For(0, 4, t =>
        {
            while (DateTime.UtcNow < until)
            {
                switch (t)
                {
                    case 0: memo.HoldEnvironment(); memo.HoldServiceLocked(); memo.HoldRefused(); break;
                    case 1: memo.ClearAddonSuppression(); break;
                    case 2: memo.SuppressAddon(); break;
                    default: _ = memo.EnvironmentHeld || memo.ServiceLockedHeld || memo.RefusedHeld || memo.AddonSuppressed; break;
                }
            }
        });

        memo.ClearAddonSuppression();
        Assert.False(memo.EnvironmentHeld || memo.ServiceLockedHeld || memo.RefusedHeld || memo.AddonSuppressed);
    }
}
