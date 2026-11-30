# WestyxNexus .NET SDK

Official .NET SDK for [Westyx Nexus](https://westyx.dev) - the centralised secrets, feature flags and
config service. It keeps a service's values in memory, so every read answers without a network call,
and a live connection delivers a change made in the console within milliseconds.

**Documentation: [docs.westyx.dev/sdks/dotnet](https://docs.westyx.dev/sdks/dotnet)** - start with
[Getting started with ASP.NET Core](https://docs.westyx.dev/sdks/dotnet/getting-started). The
[wiki](https://github.com/westyxdev/nexus-sdk-dotnet/wiki) carries the same pages.

## Packages

| Package | What it gives you |
|---|---|
| `WestyxNexus` | The client: sync, in-memory cache, live updates, workload identity |
| `WestyxNexus.Extensions.Configuration` | Nexus configs in `IConfiguration`, and `builder.AddWestyxNexus(...)` |
| `WestyxNexus.Extensions.DependencyInjection` | `services.AddWestyxNexus(...)` and secrets bound to `IOptions<T>` |
| `WestyxNexus.FeatureManagement` | Nexus flags through `IFeatureManager` |
| `WestyxNexus.OpenFeature` | The OpenFeature provider |
| `WestyxNexus.Wif.Aws` | AWS IAM workload identity (ECS, Fargate, Lambda, EC2) |

All six target `net10.0`, share one version number, and are trim- and Native-AOT
compatible. Latest release: **v0.22.3**.

## Install

The packages are published on [NuGet.org](https://www.nuget.org/packages/WestyxNexus). An ASP.NET Core application needs two packages, both of which bring in the core:

```sh
dotnet add package WestyxNexus.Extensions.Configuration
dotnet add package WestyxNexus.Extensions.DependencyInjection
```

## ASP.NET Core

```csharp
using Microsoft.Extensions.Options;
using Westyx.Nexus;

var builder = WebApplication.CreateBuilder(args);

// One client: configs in IConfiguration, the client and secrets in the container.
builder.AddWestyxNexus(new NexusConfig
{
    BaseUrl = builder.Configuration["Nexus:BaseUrl"],   // https://<slug>.westyx.dev
    ApiKey  = builder.Configuration["Nexus:ApiKey"],    // user secrets, or Nexus__ApiKey
});

builder.Services.Configure<CheckoutOptions>(builder.Configuration.GetSection("checkout"));
builder.Services.AddWestyxNexusSecrets<PaymentOptions>("payment");

var app = builder.Build();

app.MapGet("/checkout", (IOptionsMonitor<CheckoutOptions> checkout, NexusClient nexus) =>
    TypedResults.Ok(new { checkout.CurrentValue.Currency, NewCheckout = nexus.GetFlag("new.checkout") }));

app.Run();

public sealed class CheckoutOptions { public string Currency { get; set; } = "EUR"; }
public sealed class PaymentOptions { public string ApiKey { get; set; } = ""; }
```

The [walkthrough](https://docs.westyx.dev/sdks/dotnet/getting-started) explains each line, where
the key lives, and which call to use when you need only part of this.

## Without a host

```csharp
await using var client = await NexusClient.CreateAsync(new NexusConfig
{
    BaseUrl = "https://<slug>.westyx.dev",
    ApiKey  = Environment.GetEnvironmentVariable("NEXUS_API_KEY"),
});

var (currency, found) = client.GetConfig("checkout.currency");
string paymentKey     = client.GetSecret("payment.api_key");
bool newCheckout      = client.GetFlag("new.checkout");
```

## Version history

Each release, with migration steps for the breaking ones:
[CHANGELOG.md](CHANGELOG.md) and the
[version history](https://docs.westyx.dev/sdks/dotnet/version-history) page.

## Building from source

```sh
dotnet build WestyxNexus.slnx
dotnet test WestyxNexus.slnx      # both target frameworks, no external services
```

## Publishing

A pushed `vX.Y.Z` tag on a commit reachable from `origin/main` publishes all six packages to the
GitLab NuGet registry; the version comes from the tag.

## License

MIT
