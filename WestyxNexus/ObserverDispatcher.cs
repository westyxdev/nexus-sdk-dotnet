using Microsoft.Extensions.Logging;

namespace Westyx.Nexus;

/// <summary>
/// The single guarded path to a consumer's <see cref="IStreamObserver"/>. Every
/// hook is invoked from here and nowhere else, so a throwing callback is
/// absorbed and logged instead of escaping into the SDK's own control flow.
/// </summary>
/// <remarks>
/// Two of the call sites are why this exists rather than being a convention:
/// <c>OnDisconnected</c> is invoked from inside a <c>catch</c> block, where an
/// escaping throw would leave the reconnect loop and kill the stream for the
/// process's lifetime; and <c>OnEvent</c> sits on the read path, where one would
/// be caught by the outer handler and counted as a transport error, pushing a
/// healthy connection to polling. <c>NexusObserverGuardTests</c> fails the build
/// if a hook name appears outside this file.
/// </remarks>
internal sealed class ObserverDispatcher(IStreamObserver observer, ILogger log)
{
    internal void Connected() =>
        Dispatch(nameof(IStreamObserver.OnConnected), observer.OnConnected);

    internal void Disconnected(Exception? cause) =>
        Dispatch(nameof(IStreamObserver.OnDisconnected), () => observer.OnDisconnected(cause));

    internal void Event(string eventName) =>
        Dispatch(nameof(IStreamObserver.OnEvent), () => observer.OnEvent(eventName));

    internal void ReconnectAttempt(int attempt) =>
        Dispatch(nameof(IStreamObserver.OnReconnectAttempt), () => observer.OnReconnectAttempt(attempt));

    internal void Fallback(string reason) =>
        Dispatch(nameof(IStreamObserver.OnFallback), () => observer.OnFallback(reason));

    internal void Quarantined(string reason, DateTimeOffset expiresAt) =>
        Dispatch(nameof(IStreamObserver.OnQuarantined), () => observer.OnQuarantined(reason, expiresAt));

    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Design", "CA1031:Do not catch general exception types",
        Justification = "This method is the isolation boundary itself: a consumer callback that throws must not reach the SDK's own control flow, which is the whole reason the dispatcher exists.")]
    private void Dispatch(string hook, Action call)
    {
        try
        {
            call();
        }
        catch (Exception ex)
        {
            Log.ObserverCallbackFailed(log, hook, ex);
        }
    }
}
