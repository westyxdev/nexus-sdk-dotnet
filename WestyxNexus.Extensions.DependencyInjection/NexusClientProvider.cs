using Microsoft.Extensions.Hosting;

namespace Westyx.Nexus.DependencyInjection;

/// <summary>
/// Owns the one-time asynchronous creation of the <see cref="NexusClient"/>
/// singleton.
///
/// <para>
/// The initial sync is a network call, so a plain singleton factory
/// (<c>sp =&gt; NexusClient.CreateAsync(cfg).GetAwaiter().GetResult()</c>) would block
/// a thread-pool thread during host startup. The work is started once here and awaited
/// by <see cref="NexusClientHostedService"/> in <c>StartAsync</c> instead, so startup
/// stays asynchronous and a failure surfaces as a startup failure rather than a
/// first-request one.
/// </para>
/// </summary>
internal sealed class NexusClientProvider : IAsyncDisposable
{
    private readonly Lazy<Task<NexusClient>> _lazy;

    internal NexusClientProvider(Func<Task<NexusClient>> factory)
    {
        _lazy = new Lazy<Task<NexusClient>>(factory, LazyThreadSafetyMode.ExecutionAndPublication);
    }

    /// <summary>Starts (or joins) initialisation and awaits it.</summary>
    internal Task<NexusClient> InitialiseAsync() => _lazy.Value;

    /// <summary>
    /// Returns the initialised client.
    /// </summary>
    /// <remarks>
    /// By the time the container resolves <see cref="NexusClient"/> for
    /// application code, <see cref="NexusClientHostedService"/> has already
    /// awaited initialisation, so this returns an already-completed task's
    /// result and does not block. It can only block if something resolves the
    /// client from an <c>IHostedService</c> registered ahead of ours - which is
    /// why <c>AddWestyxNexus</c> inserts its hosted service at position 0.
    /// </remarks>
    /// <remarks>
    /// The Task.Run is for the "something resolved early" case only: on the normal
    /// path the task is already complete and this returns without waiting. When it
    /// does have to wait, initialisation runs on the pool, so a host with a
    /// SynchronizationContext blocks rather than deadlocks.
    /// </remarks>
    internal NexusClient Get()
        => _lazy.IsValueCreated && _lazy.Value.IsCompleted
            ? _lazy.Value.GetAwaiter().GetResult()
            : Task.Run(() => _lazy.Value).GetAwaiter().GetResult();

    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Design", "CA1031:Do not catch general exception types",
        Justification = "Shutdown must not resurface a failed initialisation; the original failure was already reported at StartAsync.")]
    public async ValueTask DisposeAsync()
    {
        if (!_lazy.IsValueCreated) return;

        // Never let a failed initialisation resurface as an exception from
        // shutdown - the original failure was already reported at StartAsync.
        NexusClient? client = null;
        try { client = await _lazy.Value.ConfigureAwait(false); }
        catch { /* initialisation failed; nothing to dispose */ }

        if (client is not null) await client.DisposeAsync().ConfigureAwait(false);
    }
}

/// <summary>
/// Drives the <see cref="NexusClient"/>'s initial sync during host startup.
/// </summary>
internal sealed class NexusClientHostedService : IHostedService
{
    private readonly NexusClientProvider _provider;
    private readonly bool _enableStream;

    internal NexusClientHostedService(NexusClientProvider provider, bool enableStream)
    {
        _provider = provider;
        _enableStream = enableStream;
    }

    public async Task StartAsync(CancellationToken cancellationToken)
    {
        var client = await _provider.InitialiseAsync().ConfigureAwait(false);
        if (_enableStream) client.ConnectStream();
        else client.StartTtlRefresh();
    }

    // The stream and the client are torn down by NexusClientProvider.DisposeAsync
    // when the container is disposed; stopping the host does not need to race it.
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}
