namespace Westyx.Nexus;

/// <summary>
/// The endpoint rule shared by <see cref="NexusClient"/> and the DI registration, so the two cannot drift.
/// </summary>
internal static class ServiceEndpoint
{
    /// <summary>
    /// The configured value when it is set, else the trimmed <see cref="NexusConfig.ServiceEndpointEnvironmentVariable"/>,
    /// with the name of the source for error messages.
    /// </summary>
    /// <exception cref="ArgumentException">Neither source names an endpoint.</exception>
    internal static (string Value, string Source) Resolve(string? configured, string configuredName, string paramName)
    {
        if (!string.IsNullOrWhiteSpace(configured))
            return (configured, configuredName);

        var fromEnvironment = Environment.GetEnvironmentVariable(NexusConfig.ServiceEndpointEnvironmentVariable)?.Trim();
        if (string.IsNullOrEmpty(fromEnvironment))
            throw new ArgumentException(
                $"{configuredName} is required - set it or set {NexusConfig.ServiceEndpointEnvironmentVariable}.",
                paramName);

        return (fromEnvironment, NexusConfig.ServiceEndpointEnvironmentVariable);
    }
}
