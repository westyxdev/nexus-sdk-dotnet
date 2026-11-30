namespace Westyx.Nexus;

/// <summary>
/// The workload-identity providers the SDK can obtain a credential from.
/// </summary>
/// <remarks>
/// <see cref="Auto"/> is zero so <c>default</c> is the documented default, and
/// it is SDK-local - it is never sent on the wire.
/// </remarks>
public enum WifProvider
{
    /// <summary>Probe the environment and pick the first provider whose credential material is present.</summary>
    Auto = 0,

    /// <summary>Projected service-account token at <c>/var/run/secrets/kubernetes.io/serviceaccount/token</c>.</summary>
    Kubernetes,

    /// <summary>EKS IRSA web-identity token file at <c>$AWS_WEB_IDENTITY_TOKEN_FILE</c>.</summary>
    Aws,

    /// <summary>GCE metadata-server instance identity token.</summary>
    Gcp,

    /// <summary>AKS Workload Identity projected token file, or an Azure IMDS managed-identity token.</summary>
    Azure,

    /// <summary>
    /// A Nexus session already issued by <c>westyx dev setup</c>, read from the
    /// environment or from the CLI's credentials file. Used directly as the bearer -
    /// there is no token exchange. Probed last, so a real cloud identity always wins.
    /// </summary>
    Developer,
}

/// <summary>
/// Internal - the single source of truth mapping <see cref="WifProvider"/> to its
/// wire spelling. <c>ToWire</c>, <c>TryParse</c> and the error message all read one
/// table, so a new member cannot be added to the enum without appearing in all three.
/// </summary>
internal static class WifProviderWire
{
    private static readonly (WifProvider Value, string Wire)[] Table =
    [
        (WifProvider.Auto,       "auto"),
        (WifProvider.Kubernetes, "kubernetes"),
        (WifProvider.Aws,        "aws"),
        (WifProvider.Gcp,        "gcp"),
        (WifProvider.Azure,      "azure"),
        (WifProvider.Developer,  "developer"),
    ];

    /// <summary>Every accepted spelling, for an error message that tells the caller what to write.</summary>
    internal static string ValidValues { get; } = string.Join(", ", Table.Select(e => e.Wire));

    internal static string ToWire(WifProvider value)
    {
        foreach (var (v, wire) in Table)
        {
            if (v == value) return wire;
        }
        // Unreachable through the public surface - WifConfig.Provider validates on
        // init - and deliberately still an error rather than a silent fallback.
        throw new ArgumentOutOfRangeException(nameof(value), value, "Unknown WIF provider.");
    }

    /// <summary>
    /// Accepts the wire spelling (<c>kubernetes</c>) and the C# member name
    /// (<c>Kubernetes</c>), both case-insensitively.
    /// </summary>
    /// <remarks>
    /// Enum.Parse is deliberately never called: it accepts a bare number and a
    /// comma-separated list even on an enum with no [Flags], which would let
    /// "999" and "Aws,Gcp" through.
    /// </remarks>
    internal static bool TryParse(string? text, out WifProvider value)
    {
        value = WifProvider.Auto;
        if (string.IsNullOrWhiteSpace(text)) return false;

        var candidate = text.Trim();
        foreach (var (v, wire) in Table)
        {
            if (string.Equals(candidate, wire, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(candidate, v.ToString(), StringComparison.OrdinalIgnoreCase))
            {
                value = v;
                return true;
            }
        }
        return false;
    }
}
