using System.Threading;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;

namespace ETL_SQL.Common;

/// <summary>
/// Keeps the raw query string of the request being served for the log masking of
/// <see cref="RequestQueryLogProtection"/>. It is read once, before the request runs: an
/// <see cref="HttpContext"/> is not safe to read from several threads, and any part of a request may log.
/// </summary>
/// <remarks>Compiled into each web host, because the shared libraries do not depend on ASP.NET Core.</remarks>
internal sealed class RequestQueryCapture(IHttpContextFactory inner) : IHttpContextFactory
{
    private static readonly AsyncLocal<Holder?> CurrentRequest = new();

    /// <summary>The raw query string of the request being served, or null. Safe on any thread.</summary>
    public static string? Current => CurrentRequest.Value?.Query;

    public static void Register(IServiceCollection services) =>
        services.AddSingleton<IHttpContextFactory>(provider => new RequestQueryCapture(new DefaultHttpContextFactory(provider)));

    public HttpContext Create(IFeatureCollection featureCollection)
    {
        CurrentRequest.Value = new Holder { Query = featureCollection.Get<IHttpRequestFeature>()?.QueryString };
        return inner.Create(featureCollection);
    }

    public void Dispose(HttpContext httpContext)
    {
        inner.Dispose(httpContext);
        // Through the holder, so that work which outlives the request does not keep its query either.
        if (CurrentRequest.Value is { } holder) holder.Query = null;
    }

    private sealed class Holder { public volatile string? Query; }
}
