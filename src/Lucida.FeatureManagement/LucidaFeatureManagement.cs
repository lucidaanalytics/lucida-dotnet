using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using Lucida.AspNetCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.FeatureManagement;
using Microsoft.FeatureManagement.FeatureFilters;

namespace Lucida.FeatureManagement;

/// <summary>One feature per loaded Lucida flag, enabled through the <c>Lucida</c> filter, with the flag's variants.</summary>
public sealed class LucidaFeatureDefinitionProvider(LucidaClient client) : IFeatureDefinitionProvider
{
    private static string? Str(JsonElement e, string name) =>
        e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    /// <summary>Keys of the loaded flag definitions.</summary>
    public static IEnumerable<string> Keys(LucidaClient client) => client.FlagDefinitions.Select(d => Str(d, "key")).OfType<string>().Distinct();

    internal static FeatureDefinition Definition(string name, JsonElement? def)
    {
        var variants = def is { ValueKind: JsonValueKind.Object } d && d.TryGetProperty("variants", out var vs) && vs.ValueKind == JsonValueKind.Array
            ? vs.EnumerateArray().Select(v => Str(v, "key")).OfType<string>().Select(k => new VariantDefinition { Name = k }).ToList()
            : [];
        return new FeatureDefinition
        {
            Name = name,
            EnabledFor = [new FeatureFilterConfiguration { Name = LucidaFeatureFilter.Alias }],
            Variants = variants,
        };
    }

    public Task<FeatureDefinition> GetFeatureDefinitionAsync(string featureName)
    {
        JsonElement? def = client.FlagDefinitions.FirstOrDefault(d => Str(d, "key") == featureName);
        // Unknown keys still get a definition: the filter asks the server, which may know a flag this process has not loaded.
        return Task.FromResult(Definition(featureName, def is { ValueKind: JsonValueKind.Object } ? def : null));
    }

    public async IAsyncEnumerable<FeatureDefinition> GetAllFeatureDefinitionsAsync()
    {
        await Task.CompletedTask.ConfigureAwait(false);
        foreach (var d in client.FlagDefinitions)
            if (Str(d, "key") is { } k) yield return Definition(k, d);
    }
}

/// <summary>
/// <see cref="IVariantFeatureManager"/> on Lucida flags: the variant is the flag's variant key (<c>"true"</c> for an enabled boolean flag) and
/// its configuration is the flag's payload (read it with <c>variant.Configuration.Get&lt;T&gt;()</c> or <c>.Value</c>). Null when off.
/// </summary>
public sealed class LucidaVariantFeatureManager(LucidaClient client, ILucidaFlagContextProvider contexts) : IVariantFeatureManager
{
    public async IAsyncEnumerable<string> GetFeatureNamesAsync([EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        await Task.CompletedTask.ConfigureAwait(false);
        foreach (var k in LucidaFeatureDefinitionProvider.Keys(client))
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return k;
        }
    }

    public async ValueTask<bool> IsEnabledAsync(string feature, CancellationToken cancellationToken = default) =>
        LucidaFlagContext.IsOn(await client.GetFlagResultAsync(feature, await contexts.GetFlagContextAsync(cancellationToken).ConfigureAwait(false)).ConfigureAwait(false));

    public async ValueTask<bool> IsEnabledAsync<TContext>(string feature, TContext context, CancellationToken cancellationToken = default) =>
        LucidaFlagContext.IsOn(await client.GetFlagResultAsync(feature, await Resolve(context, cancellationToken).ConfigureAwait(false)).ConfigureAwait(false));

    public async ValueTask<Variant> GetVariantAsync(string feature, CancellationToken cancellationToken = default) =>
        ToVariant(await client.GetFlagResultAsync(feature, await contexts.GetFlagContextAsync(cancellationToken).ConfigureAwait(false)).ConfigureAwait(false));

    public async ValueTask<Variant> GetVariantAsync(string feature, ITargetingContext context, CancellationToken cancellationToken = default) =>
        ToVariant(await client.GetFlagResultAsync(feature, LucidaFlagContext.FromTargeting(context)).ConfigureAwait(false));

    private ValueTask<FlagContext> Resolve<TContext>(TContext context, CancellationToken ct) => context switch
    {
        FlagContext f => ValueTask.FromResult(f),
        ITargetingContext t => ValueTask.FromResult(LucidaFlagContext.FromTargeting(t)),
        _ => contexts.GetFlagContextAsync(ct),
    };

    internal static Variant ToVariant(FlagResult? r)
    {
        if (!LucidaFlagContext.IsOn(r)) return null!; // Microsoft.FeatureManagement's contract: null when there is no variant
        var name = r!.Variant ?? r.Value as string ?? "true";
        return new Variant { Name = name, Configuration = PayloadSection(r.Payload) };
    }

    /// <summary>The payload as a configuration section (objects bind with <c>Get&lt;T&gt;()</c>, scalars read as <c>.Value</c>).</summary>
    internal static IConfigurationSection PayloadSection(JsonElement? payload)
    {
        var json = $"{{\"Payload\":{(payload is { } p ? p.GetRawText() : "null")}}}";
        using var s = new MemoryStream(Encoding.UTF8.GetBytes(json));
        return new ConfigurationBuilder().AddJsonStream(s).Build().GetSection("Payload");
    }
}

public static class LucidaFeatureManagementExtensions
{
    /// <summary>
    /// Microsoft.FeatureManagement on Lucida flags: <c>[FeatureGate("flag")]</c>, <c>IFeatureManager</c>, <c>IVariantFeatureManager</c> and
    /// <c>&lt;feature name="flag"&gt;</c> (with <c>@addTagHelper *, Microsoft.FeatureManagement.AspNetCore</c>) all read Lucida flags for
    /// the current user. Call after <c>AddLucida(...)</c>, and instead of <c>AddFeatureManagement()</c>; chain more filters on the result.
    /// </summary>
    public static IFeatureManagementBuilder AddLucidaFeatureManagement(this IServiceCollection services)
    {
        services.AddHttpContextAccessor();
        services.TryAddSingleton(new LucidaAspNetSettings());
        services.TryAddSingleton<ILucidaFlagContextProvider, HttpLucidaFlagContextProvider>();
        // Registered before AddFeatureManagement, whose TryAdd calls then keep these.
        services.TryAddSingleton<IFeatureDefinitionProvider, LucidaFeatureDefinitionProvider>();
        services.TryAddSingleton<IVariantFeatureManager, LucidaVariantFeatureManager>();
        services.TryAddSingleton<ITargetingContextAccessor, LucidaTargetingContextAccessor>();
        return services.AddFeatureManagement().AddFeatureFilter<LucidaFeatureFilter>().AddFeatureFilter<LucidaContextualFeatureFilter>();
    }
}
