using Lucida.AspNetCore;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.FeatureManagement;
using Microsoft.FeatureManagement.FeatureFilters;
using Xunit;

namespace Lucida.FeatureManagement.Tests;

public class FeatureManagementTests
{
    // "beta" is on for anyone with a distinct id (none: no bucketing key, off); "theme" is multivariate with a payload; "off" never matches.
    private const string Fixture = """
        {"flags":[
          {"key":"beta","type":"boolean","active":true,"salt":"s","conditions":[{"filters":[],"rollout_pct":100}]},
          {"key":"theme","type":"multivariate","active":true,"salt":"s","variants":[{"key":"dark","rollout_pct":100,"payload":{"Accent":"#0af","Size":3}}],"conditions":[{"filters":[],"rollout_pct":100}]},
          {"key":"off","type":"boolean","active":true,"salt":"s","conditions":[{"filters":[],"rollout_pct":0}]}
        ]}
        """;

    private sealed class FixedContext(string? id) : ILucidaFlagContextProvider
    {
        public ValueTask<FlagContext> GetFlagContextAsync(CancellationToken cancellationToken = default) => ValueTask.FromResult(new FlagContext { DistinctId = id });
    }

    private static ServiceProvider Build(string? user)
    {
        var services = new ServiceCollection();
        services.AddSingleton(new LucidaClient("lc_pk_x", new LucidaOptions { TestModeFixtureJson = Fixture, OnlyEvaluateLocally = true }));
        services.AddSingleton<ILucidaFlagContextProvider>(new FixedContext(user));
        services.AddLucidaFeatureManagement();
        return services.BuildServiceProvider();
    }

    [Fact]
    public async Task FeatureManagerReadsLucidaFlagsForTheCurrentUser()
    {
        await using var sp = Build("user-1");
        var fm = sp.GetRequiredService<IFeatureManager>();
        Assert.True(await fm.IsEnabledAsync("beta"));
        Assert.True(await fm.IsEnabledAsync("theme"));
        Assert.False(await fm.IsEnabledAsync("off"));
        await using var other = Build(null);
        Assert.False(await other.GetRequiredService<IFeatureManager>().IsEnabledAsync("beta"));
    }

    [Fact]
    public async Task DefinitionsListEveryFlagWithItsVariants()
    {
        await using var sp = Build("user-1");
        var defs = new List<FeatureDefinition>();
        await foreach (var d in sp.GetRequiredService<IFeatureDefinitionProvider>().GetAllFeatureDefinitionsAsync()) defs.Add(d);
        Assert.Equal(["beta", "theme", "off"], defs.Select(d => d.Name));
        Assert.All(defs, d => Assert.Equal(LucidaFeatureFilter.Alias, d.EnabledFor.Single().Name));
        Assert.Equal(["dark"], defs[1].Variants.Select(v => v.Name));
        var names = new List<string>();
        await foreach (var n in sp.GetRequiredService<IVariantFeatureManager>().GetFeatureNamesAsync()) names.Add(n);
        Assert.Equal(["beta", "theme", "off"], names);
    }

    [Fact]
    public async Task VariantIsTheFlagVariantWithItsPayloadAsConfiguration()
    {
        await using var sp = Build("user-1");
        var vm = sp.GetRequiredService<IVariantFeatureManager>();
        Assert.IsType<LucidaVariantFeatureManager>(vm);
        var v = await vm.GetVariantAsync("theme");
        Assert.Equal("dark", v.Name);
        Assert.Equal("#0af", v.Configuration["Accent"]);
        Assert.Equal(3, v.Configuration.GetValue<int>("Size"));
        Assert.Equal("true", (await vm.GetVariantAsync("beta")).Name);
        Assert.Null(await vm.GetVariantAsync("off"));
        Assert.Null(await vm.GetVariantAsync("beta", new TargetingContext { UserId = null! }));
        Assert.True(await vm.IsEnabledAsync("beta", new TargetingContext { UserId = "user-1", Groups = ["company:acme"] }));
    }

    [Fact]
    public async Task DefaultContextProviderReadsTheRequest()
    {
        var services = new ServiceCollection();
        services.AddSingleton(new LucidaClient("lc_pk_x", new LucidaOptions { TestModeFixtureJson = Fixture, OnlyEvaluateLocally = true }));
        services.AddLucidaFeatureManagement();
        await using var sp = services.BuildServiceProvider();
        var http = new DefaultHttpContext();
        http.Request.Headers["X-Lucida-Distinct-Id"] = "user-1";
        sp.GetRequiredService<IHttpContextAccessor>().HttpContext = http;
        var ctx = await sp.GetRequiredService<ILucidaFlagContextProvider>().GetFlagContextAsync();
        Assert.Equal("user-1", ctx.DistinctId);
        LucidaFlagContext.Set(http, new FlagContext { Groups = new() { ["company"] = "acme" } });
        ctx = await sp.GetRequiredService<ILucidaFlagContextProvider>().GetFlagContextAsync();
        Assert.Equal("user-1", ctx.DistinctId);
        Assert.Equal("acme", ctx.Groups!["company"]);
        var t = await sp.GetRequiredService<ITargetingContextAccessor>().GetContextAsync();
        Assert.Equal(["company:acme"], t.Groups);
        Assert.True(await sp.GetRequiredService<IFeatureManager>().IsEnabledAsync("beta"));
    }

    [Fact]
    public void TargetingGroupsBecomeLucidaGroups()
    {
        var c = LucidaFlagContext.FromTargeting(new TargetingContext { UserId = "u", Groups = ["company:acme", "bad", ":x", "team:"] });
        Assert.Equal("u", c.DistinctId);
        Assert.Equal(new Dictionary<string, string> { ["company"] = "acme" }, c.Groups);
    }
}
