using Xunit;

namespace WestyxNexus.Tests;

/// <summary>
/// Fails the build if an <c>IStreamObserver</c> hook is invoked anywhere but
/// <c>ObserverDispatcher.cs</c>. A guard nothing prevents you from bypassing is a
/// convention, not a guarantee.
/// </summary>
/// <remarks>
/// Receiver-blind on purpose: it matches the hook name wherever it appears rather
/// than resolving what object it was called on. Simpler, strictly stricter, and
/// it catches a private method whose name collides with a hook - if that happens,
/// rename the method rather than weakening the check.
/// </remarks>
public sealed class NexusObserverGuardTests
{
    private static readonly string[] HookNames =
    [
        "OnConnected",
        "OnDisconnected",
        "OnEvent",
        "OnReconnectAttempt",
        "OnFallback",
        "OnQuarantined",
    ];

    // IStreamObserver.cs declares them; ObserverDispatcher.cs is the one caller.
    private static readonly string[] AllowedFiles =
    [
        "IStreamObserver.cs",
        "ObserverDispatcher.cs",
    ];

    [Fact]
    public void NoHookIsNamedOutsideTheDispatcher()
    {
        var sdkRoot = LocateSdkSource();
        var offenders = new List<string>();

        foreach (var file in Directory.EnumerateFiles(sdkRoot, "*.cs", SearchOption.AllDirectories))
        {
            var name = Path.GetFileName(file);
            if (AllowedFiles.Contains(name, StringComparer.Ordinal)) continue;
            if (file.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}", StringComparison.Ordinal)) continue;
            if (file.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}", StringComparison.Ordinal)) continue;

            var lines = File.ReadAllLines(file);
            for (var i = 0; i < lines.Length; i++)
            {
                foreach (var hook in HookNames)
                {
                    if (lines[i].Contains(hook, StringComparison.Ordinal))
                        offenders.Add($"{name}:{i + 1} names '{hook}': {lines[i].Trim()}");
                }
            }
        }

        Assert.True(
            offenders.Count == 0,
            "Observer hooks must be invoked only through ObserverDispatcher:\n  " + string.Join("\n  ", offenders));
    }

    [Fact]
    public void TheGuardWouldCatchABypass()
    {
        // Pins the matcher itself: a line shaped like a direct call must be seen
        // as an offender, so a passing guard means something.
        const string bypass = "        _observer.OnDisconnected(ex);";
        Assert.Contains(HookNames, hook => bypass.Contains(hook, StringComparison.Ordinal));
    }

    private static string LocateSdkSource()
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null)
        {
            var candidate = Path.Combine(dir, "WestyxNexus", "NexusClient.cs");
            if (File.Exists(candidate)) return Path.Combine(dir, "WestyxNexus");
            dir = Path.GetDirectoryName(dir);
        }
        throw new InvalidOperationException("Could not locate the WestyxNexus source directory.");
    }
}
