namespace Westyx.Nexus;

/// <summary>
/// Process-wide registry of live secret directories, drained by a single
/// <see cref="AppDomain.ProcessExit"/> hook so materialised file-type secrets do
/// not outlive a process that never disposed its client.
/// </summary>
/// <remarks>
/// Deliberately not <see cref="Console.CancelKeyPress"/> or a signal handler: a
/// library that handles SIGINT/SIGTERM suppresses the runtime's default
/// termination and changes how the whole application responds to Ctrl-C. A
/// signal-killed process may therefore still leave its directory behind - it is
/// <c>0700</c> with <c>0600</c> files inside, so that is persistence, not
/// exposure.
/// </remarks>
internal static class SecretDirectoryCleanup
{
    private static readonly object Gate = new();
    private static readonly HashSet<string> LiveDirectories = new(StringComparer.Ordinal);
    private static bool _hookRegistered;

    internal static void Register(string directory)
    {
        lock (Gate)
        {
            LiveDirectories.Add(directory);
            if (_hookRegistered) return;
            AppDomain.CurrentDomain.ProcessExit += static (_, _) => DeleteAllRegistered();
            _hookRegistered = true;
        }
    }

    internal static void Deregister(string directory)
    {
        lock (Gate)
        {
            LiveDirectories.Remove(directory);
        }
    }

    /// <summary>The hook body. Internal so a test can drive it without ending the process.</summary>
    internal static void DeleteAllRegistered()
    {
        string[] directories;
        lock (Gate)
        {
            directories = [.. LiveDirectories];
            LiveDirectories.Clear();
        }

        foreach (var directory in directories)
            TryDelete(directory);
    }

    /// <summary>Removes one registered directory, for a client that is disposing.</summary>
    internal static bool DeleteRegistered(string directory)
    {
        lock (Gate)
        {
            if (!LiveDirectories.Remove(directory)) return false;
        }
        return TryDelete(directory);
    }

    internal static bool IsRegistered(string directory)
    {
        lock (Gate)
        {
            return LiveDirectories.Contains(directory);
        }
    }

    // Best effort: at process exit any logger may already be torn down.
    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Design", "CA1031:Do not catch general exception types",
        Justification = "Best-effort cleanup at process exit, where the failure is reported by the return value and any logger may already be torn down.")]
    private static bool TryDelete(string directory)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(directory) || !Path.IsPathFullyQualified(directory))
                return false;
            var fullPath = Path.GetFullPath(directory);
            if (string.Equals(fullPath, Path.GetPathRoot(fullPath), StringComparison.Ordinal))
                return false;
            if (Directory.Exists(fullPath))
                Directory.Delete(fullPath, recursive: true);
            return true;
        }
        catch
        {
            return false;
        }
    }
}
