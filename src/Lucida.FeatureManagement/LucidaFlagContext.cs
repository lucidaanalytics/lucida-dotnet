using Lucida.AspNetCore;
using Microsoft.AspNetCore.Http;
using Microsoft.FeatureManagement;
using Microsoft.FeatureManagement.FeatureFilters;

namespace Lucida.FeatureManagement;

/// <summary>Who a flag is evaluated for. Register your own (before <c>AddLucidaFeatureManagement</c>) to add groups or properties from your data.</summary>
public interface ILucidaFlagContextProvider
{
    ValueTask<FlagContext> GetFlagContextAsync(CancellationToken cancellationToken = default);
}

/// <summary>
/// Default provider: the request's <see cref="LucidaContext"/> (opened by <see cref="LucidaMiddleware"/>; built from the request when the
/// middleware is not in the pipeline), so the distinct id is the signed-in user's claim, else the browser's <c>X-Lucida-Distinct-Id</c>.
/// Groups and person properties come from <see cref="LucidaFlagContext.Set"/> on the request, when the app set them.
/// </summary>
public sealed class HttpLucidaFlagContextProvider(IHttpContextAccessor accessor, LucidaAspNetSettings settings) : ILucidaFlagContextProvider
{
    public ValueTask<FlagContext> GetFlagContextAsync(CancellationToken cancellationToken = default)
    {
        var http = accessor.HttpContext;
        var data = LucidaContext.Current ?? (http is null ? null : LucidaMiddleware.Build(http, settings.TrustProxy));
        var extra = http?.Items[LucidaFlagContext.ItemKey] as FlagContext;
        return ValueTask.FromResult(new FlagContext
        {
            DistinctId = extra?.DistinctId ?? data?.DistinctId,
            Groups = extra?.Groups,
            PersonProperties = extra?.PersonProperties,
            GroupProperties = extra?.GroupProperties,
        });
    }
}

/// <summary>Helpers shared by the filter, the variant manager and the targeting accessor.</summary>
public static class LucidaFlagContext
{
    internal const string ItemKey = "Lucida.FlagContext";

    /// <summary>Groups and person properties for flags evaluated during this request (e.g. from a middleware after you load the user).</summary>
    public static void Set(HttpContext http, FlagContext context) => http.Items[ItemKey] = context;

    /// <summary>A Microsoft targeting context as a flag context: <c>UserId</c> is the distinct id, groups are <c>type:key</c> strings.</summary>
    public static FlagContext FromTargeting(ITargetingContext t)
    {
        var groups = new Dictionary<string, string>();
        foreach (var g in t.Groups ?? [])
            if (g.IndexOf(':') is > 0 and var i && i < g.Length - 1) groups[g[..i]] = g[(i + 1)..];
        return new FlagContext { DistinctId = t.UserId, Groups = groups.Count == 0 ? null : groups };
    }

    /// <summary>True for an enabled flag: <c>true</c> or a variant key.</summary>
    public static bool IsOn(FlagResult? r) => r?.Value is true or string;
}

/// <summary><see cref="ITargetingContextAccessor"/> over the flag context, so Microsoft's targeting filter sees the same user and groups.</summary>
public sealed class LucidaTargetingContextAccessor(ILucidaFlagContextProvider contexts) : ITargetingContextAccessor
{
    public async ValueTask<TargetingContext> GetContextAsync()
    {
        var c = await contexts.GetFlagContextAsync().ConfigureAwait(false);
        return new TargetingContext { UserId = c.DistinctId, Groups = c.Groups?.Select(kv => $"{kv.Key}:{kv.Value}").ToList() ?? [] };
    }
}

/// <summary>The <c>Lucida</c> feature filter: a feature is on when the Lucida flag of the same name is on for the current user.</summary>
[FilterAlias(Alias)]
public sealed class LucidaFeatureFilter(LucidaClient client, ILucidaFlagContextProvider contexts) : IFeatureFilter
{
    public const string Alias = "Lucida";

    public async Task<bool> EvaluateAsync(FeatureFilterEvaluationContext context)
    {
        var c = await contexts.GetFlagContextAsync().ConfigureAwait(false);
        return LucidaFlagContext.IsOn(await client.GetFlagResultAsync(context.FeatureName, c).ConfigureAwait(false));
    }
}

/// <summary>The same <c>Lucida</c> filter for calls that pass a <see cref="TargetingContext"/>. Microsoft.FeatureManagement allows one
/// filter interface per class, so the contextual form is its own class under the same alias (like Microsoft.Targeting).</summary>
[FilterAlias(LucidaFeatureFilter.Alias)]
public sealed class LucidaContextualFeatureFilter(LucidaClient client) : IContextualFeatureFilter<TargetingContext>
{
    public async Task<bool> EvaluateAsync(FeatureFilterEvaluationContext context, TargetingContext appContext) =>
        LucidaFlagContext.IsOn(await client.GetFlagResultAsync(context.FeatureName, LucidaFlagContext.FromTargeting(appContext)).ConfigureAwait(false));
}
