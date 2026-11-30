using Microsoft.Extensions.Logging;

namespace Westyx.Nexus;

/// <summary>
/// The names of what the first sync delivered, logged once at startup. Without a
/// logger factory the SDK stays silent unless <see cref="NexusConfig.LogStartupEnvironmentVariable"/>
/// is set, which writes the same line to standard error.
/// </summary>
internal static class StartupSummary
{
    internal const int MaxNamesPerKind = 50;

    internal static void Report(
        SyncSnapshot snapshot,
        ILogger logger,
        bool withoutLoggerFactory,
        Func<string, string?>? readEnvironment = null,
        TextWriter? standardError = null)
    {
        var configs = Names(snapshot.Configs.Keys);
        var secrets = Names(snapshot.Secrets.Keys);
        var flags   = Names(snapshot.Flags.Keys);
        Log.StartupSummary(logger, configs, secrets, flags);

        if (!withoutLoggerFactory) return;
        var read = readEnvironment ?? Environment.GetEnvironmentVariable;
        if (read(NexusConfig.LogStartupEnvironmentVariable) != "1") return;
        (standardError ?? Console.Error).WriteLine(
            $"Westyx.Nexus: client loaded configs=[{configs}] secrets=[{secrets}] flags=[{flags}]");
    }

    internal static string Names(IEnumerable<string> keys)
    {
        var sorted = keys.Order(StringComparer.Ordinal).ToList();
        if (sorted.Count <= MaxNamesPerKind) return string.Join(", ", sorted);
        return string.Join(", ", sorted.Take(MaxNamesPerKind)) + $", +{sorted.Count - MaxNamesPerKind} more";
    }
}
