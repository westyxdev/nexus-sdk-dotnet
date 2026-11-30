using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Westyx.Nexus;
using Westyx.Nexus.OpenFeature;
using WestyxNexus.Tests.AotCompatibility;

// Touches each package's entry points and exits before any reaches the network.
// Nothing is asserted: the result of this project is the compiler's diagnostics, and
// the job fails on any IL2xxx or IL3xxx. TrimmerRootAssembly does the real work -
// naming the surface here only keeps the harness honest about what is meant to be
// usable from a published app.

if (args.Length == 0)
{
    Console.WriteLine("AOT compatibility harness. Compiled, not run.");
    return 0;
}

var builder = Host.CreateApplicationBuilder(args);

// The dependency-injection package: the client through IHttpClientFactory.
builder.Services.AddWestyxNexus(options =>
{
    options.BaseUrl = "https://svc.westyx.dev";
    options.ApiKey  = "wxs_placeholder";
});

// Annotated [RequiresDynamicCode]; calling it here proves the annotation reaches an
// application.
builder.Services.AddWestyxNexusSecrets<PlaceholderOptions>("placeholder");

// The feature-management provider.
builder.Services.AddWestyxNexusFeatureManagement();

// The configuration provider's one-call builder form.
builder.AddWestyxNexus(new NexusConfig
{
    BaseUrl = "https://svc.westyx.dev",
    ApiKey  = "wxs_placeholder",
});

// The OpenFeature provider's constructor surface.
_ = typeof(NexusProvider);

return 0;

// Not the implicit global namespace: a type declared beside top-level statements
// collides with any other assembly that does the same.
namespace WestyxNexus.Tests.AotCompatibility
{
    internal sealed class PlaceholderOptions
    {
        public string ApiKey { get; set; } = string.Empty;
    }
}
