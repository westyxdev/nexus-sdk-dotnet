using Xunit;

namespace WestyxNexus.Tests;

/// <summary>
/// Waits for an observable condition instead of for a duration.
/// </summary>
/// <remarks>
/// A fixed sleep has to be long enough for the slowest machine that will ever run
/// the suite, which makes it slow everywhere else and flaky anyway on the machine
/// it was not sized for. Polling for the condition finishes as soon as it holds -
/// milliseconds against a loopback server - and the timeout only decides how long
/// to wait before calling it a failure.
/// </remarks>
internal static class Wait
{
    private static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan Interval       = TimeSpan.FromMilliseconds(10);

    /// <summary>Polls until the condition holds, or fails the test naming what never happened.</summary>
    /// <param name="condition">Checked every 10 ms.</param>
    /// <param name="what">Named in the failure message: "timed out waiting for {what}".</param>
    /// <param name="cancellationToken">The test's token.</param>
    /// <param name="timeout">How long to wait before failing. Five seconds by default.</param>
    /// <param name="onPoll">
    /// Run before every check. Advance a <c>FakeTimeProvider</c> here when the
    /// condition depends on an SDK delay: the delay's timer is only registered once
    /// the code reaches it, so a single advance beforehand can be too early.
    /// </param>
    internal static async Task UntilAsync(
        Func<bool> condition,
        string what,
        CancellationToken cancellationToken,
        TimeSpan? timeout = null,
        Action? onPoll = null)
    {
        var deadline = DateTimeOffset.UtcNow + (timeout ?? DefaultTimeout);
        while (DateTimeOffset.UtcNow < deadline)
        {
            onPoll?.Invoke();
            if (condition()) return;
            await Task.Delay(Interval, cancellationToken).ConfigureAwait(false);
        }

        onPoll?.Invoke();
        if (condition()) return;
        Assert.Fail($"timed out waiting for {what}");
    }

    /// <summary>The same, for a condition that has to be awaited.</summary>
    /// <param name="condition">Checked every 10 ms.</param>
    /// <param name="what">Named in the failure message.</param>
    /// <param name="cancellationToken">The test's token.</param>
    /// <param name="timeout">How long to wait before failing. Five seconds by default.</param>
    internal static async Task UntilAsync(
        Func<Task<bool>> condition,
        string what,
        CancellationToken cancellationToken,
        TimeSpan? timeout = null)
    {
        var deadline = DateTimeOffset.UtcNow + (timeout ?? DefaultTimeout);
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (await condition().ConfigureAwait(false)) return;
            await Task.Delay(Interval, cancellationToken).ConfigureAwait(false);
        }

        if (await condition().ConfigureAwait(false)) return;
        Assert.Fail($"timed out waiting for {what}");
    }
}
