using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Westyx.Nexus;
using Westyx.Nexus.DependencyInjection;
using Xunit;

namespace WestyxNexus.Tests.SourceGenBinder;

/// <summary>
/// The binder matrix under the SOURCE-GENERATED binder
/// (<c>EnableConfigurationBindingGenerator</c> is on for this project). The
/// generator emits <c>Enum.Parse</c> directly and never consults
/// <c>TypeDescriptor</c>, and it switches on automatically under
/// <c>PublishAot</c>/<c>PublishTrimmed</c> - so if these results differed from
/// the reflection binder's, a consumer's appsettings.json would mean two
/// different things depending on how they published.
///
/// <para>
/// The matrix is duplicated rather than linked: the binder is a per-project
/// MSBuild switch, so the same assertions cannot run under both binders in one
/// project, and a duplicated table is easier to read than a linked file whose two
/// compilations differ invisibly.
/// </para>
/// </summary>
public sealed class SourceGenBinderWifBindingTests : IDisposable
{
    private readonly List<string> _files = [];

    public void Dispose()
    {
        foreach (var f in _files)
        {
            try { File.Delete(f); } catch (IOException) { /* best effort */ }
        }
    }

    /// <summary>
    /// Non-vacuity guard: prove the generator emitted into THIS assembly, so the
    /// matrix below is not a second copy of the reflection-binder run. The build
    /// itself guards the other half - dropped interceptors raise CS9270, which
    /// TreatWarningsAsErrors turns into a build failure.
    /// </summary>
    [Fact]
    public void TheSourceGeneratedBinderIsCompiledIntoThisAssembly()
    {
        var generated = typeof(SourceGenBinderWifBindingTests).Assembly.GetTypes()
            .Where(t => t.Namespace == "Microsoft.Extensions.Configuration.Binder.SourceGeneration")
            .ToList();

        Assert.NotEmpty(generated);
    }

    [Theory]
    [InlineData("aws",        WifProvider.Aws)]
    [InlineData("Aws",        WifProvider.Aws)]
    [InlineData("KUBERNETES", WifProvider.Kubernetes)]
    [InlineData("kubernetes", WifProvider.Kubernetes)]
    [InlineData("developer",  WifProvider.Developer)]
    [InlineData("azure",      WifProvider.Azure)]
    [InlineData("",           WifProvider.Auto)]
    [InlineData(null,         WifProvider.Auto)]
    public void Provider_Binds_FromInMemoryAndFromJsonFile(string? configured, WifProvider expected)
    {
        Assert.Equal(expected, BindInMemory(configured).Wif!.ToConfig(null).Provider);
        Assert.Equal(expected, BindJsonFile(configured).Wif!.ToConfig(null).Provider);
    }

    [Fact]
    public void Provider_Absent_IsAuto()
    {
        var options = new NexusOptions();
        new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Nexus:BaseUrl"]     = BaseUrl,
                ["Nexus:Wif:Enabled"] = "true",
            })
            .Build()
            .GetSection("Nexus")
            .Bind(options);

        Assert.Equal(WifProvider.Auto, options.Wif!.ToConfig(null).Provider);
    }

    [Theory]
    [InlineData("999")]
    [InlineData("Aws,Gcp")]
    [InlineData("okta")]
    public void Provider_UnknownValue_ThrowsNamingThePropertyAndTheValidValues(string configured)
    {
        foreach (var options in new[] { BindInMemory(configured), BindJsonFile(configured) })
        {
            var ex = Assert.Throws<ArgumentException>(() => options.Wif!.ToConfig(null));
            Assert.Contains(configured, ex.Message, StringComparison.Ordinal);
            Assert.Contains("kubernetes", ex.Message, StringComparison.Ordinal);
            Assert.Contains(nameof(NexusOptions.Wif), ex.ParamName!, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void WholeSection_Binds_AndTheOverloadRegistersTheClient()
    {
        var options = BindInMemory("kubernetes");
        Assert.Equal(BaseUrl, options.BaseUrl);
        Assert.Equal("wxs_bound-key", options.ApiKey);
        Assert.True(options.Wif!.Enabled);
        Assert.Equal(WifProvider.Kubernetes, options.Wif.ToConfig(null).Provider);
        Assert.Equal("api://an-audience", options.Wif.Audience);

        var services = new ServiceCollection();
        services.AddWestyxNexus(Configuration("kubernetes").GetSection("Nexus"));
        Assert.Contains(services, d => d.ServiceType == typeof(NexusClient));
    }

    /// <summary>
    /// aws_iam is a credential source rather than a provider name, so a configuration
    /// that selects it must be told what to do instead of being handed a valid-values
    /// list it cannot act on.
    /// </summary>
    [Theory]
    [InlineData("aws_iam")]
    [InlineData("AwsIam")]
    public void Provider_AwsIam_NamesThePackageAndTheRegistration(string configured)
    {
        foreach (var options in new[] { BindInMemory(configured), BindJsonFile(configured) })
        {
            var ex = Assert.Throws<ArgumentException>(() => options.Wif!.ToConfig(null));
            Assert.Contains("WestyxNexus.Wif.Aws", ex.Message, StringComparison.Ordinal);
            Assert.Contains("AddWestyxNexusAwsIam", ex.Message, StringComparison.Ordinal);
        }
    }

    // ── The matrix's configuration sources ───────────────────────────────────

    private const string BaseUrl = "https://my-slug.westyx.dev";

    private static IConfiguration Configuration(string? provider)
    {
        var values = new Dictionary<string, string?>
        {
            ["Nexus:BaseUrl"]         = BaseUrl,
            ["Nexus:ApiKey"]          = "wxs_bound-key",
            ["Nexus:Wif:Enabled"]     = "true",
            ["Nexus:Wif:Provider"]    = provider,
            ["Nexus:Wif:Audience"]    = "api://an-audience",
        };
        return new ConfigurationBuilder().AddInMemoryCollection(values).Build();
    }

    private static NexusOptions BindInMemory(string? provider)
    {
        var options = new NexusOptions();
        Configuration(provider).GetSection("Nexus").Bind(options);
        return options;
    }

    /// <summary>A real JSON file, because that is what a consumer actually writes.</summary>
    private NexusOptions BindJsonFile(string? provider)
    {
        var path = Path.Combine(Path.GetTempPath(), $"nexus-binder-{Guid.NewGuid():N}.json");
        _files.Add(path);
        File.WriteAllText(path, $$"""
            {
              "Nexus": {
                "BaseUrl": "{{BaseUrl}}",
                "ApiKey": "wxs_bound-key",
                "Wif": {
                  "Enabled": true,
                  "Provider": {{(provider is null ? "null" : $"\"{provider}\"")}},
                  "Audience": "api://an-audience"
                }
              }
            }
            """);

        var options = new NexusOptions();
        new ConfigurationBuilder().AddJsonFile(path).Build().GetSection("Nexus").Bind(options);
        return options;
    }
}
