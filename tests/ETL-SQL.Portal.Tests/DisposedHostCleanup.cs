using System.Reflection;
using System.Runtime.CompilerServices;
using System.Threading.RateLimiting;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace ETL_SQL.Portal.Tests;

/// <summary>
/// Lets go of what keeps a disposed host in memory: the rate limiting middleware's timer and the
/// watchers on the appsettings files, which ASP.NET Core never stops, and the PII protector, which
/// Entity Framework's process-wide type mapping cache keeps. That is harmless for a Portal process,
/// which has one host, but the test process builds hundreds of them at about 12 MB each.
/// </summary>
internal sealed class DisposedHostCleanup : IStartupFilter
{
    private const string MiddlewareTypeName = "Microsoft.AspNetCore.RateLimiting.RateLimitingMiddleware";

    private RequestDelegate? _pipeline;
    private IDisposable[] _fileProviders = [];
    private ReleasableProtector? _protector;

    public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
    {
        if (app.ApplicationServices.GetRequiredService<IConfiguration>() is IConfigurationRoot configuration)
            _fileProviders = configuration.Providers
                .OfType<FileConfigurationProvider>()
                .Select(provider => provider.Source.FileProvider)
                .OfType<IDisposable>()
                .Distinct()
                .ToArray();

        app.Use(pipeline =>
        {
            _pipeline = pipeline;
            return pipeline;
        });
        next(app);
    };

    /// <summary>Wraps the host's own protector, so that the host's keys and settings stay in use.</summary>
    public IDataProtector Wrap(IDataProtector protector) => _protector = new ReleasableProtector(protector);

    /// <summary>Call only after the host has been disposed.</summary>
    public async ValueTask ReleaseAsync()
    {
        foreach (var fileProvider in Interlocked.Exchange(ref _fileProviders, []))
            fileProvider.Dispose();
        Interlocked.Exchange(ref _protector, null)?.Release();

        var pipeline = Interlocked.Exchange(ref _pipeline, null);
        if (pipeline is null)
            return;

        foreach (var limiter in FindLimiters(pipeline))
            await limiter.DisposeAsync();
    }

    // The middleware is internal and nothing exposes it, so follow the chain of request delegates.
    // PortalWebFactoryDisposalTests fails if a framework update changes the shape this relies on.
    private static List<PartitionedRateLimiter<HttpContext>> FindLimiters(RequestDelegate pipeline)
    {
        var limiters = new List<PartitionedRateLimiter<HttpContext>>();
        var visited = new HashSet<object>(ReferenceEqualityComparer.Instance);
        var pending = new Stack<object>();
        pending.Push(pipeline);

        while (pending.TryPop(out var current))
        {
            if (!visited.Add(current))
                continue;

            if (current is Delegate step)
            {
                if (step.Target is not null)
                    pending.Push(step.Target);
                continue;
            }

            var isRateLimiting = current.GetType().FullName == MiddlewareTypeName;
            foreach (var field in current.GetType().GetFields(
                         BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
            {
                var value = field.GetValue(current);
                if (isRateLimiting && value is PartitionedRateLimiter<HttpContext> limiter)
                    limiters.Add(limiter);
                else if (value is RequestDelegate || (value is not null && IsPipelineClosure(current, field)))
                    pending.Push(value);
            }
        }

        return limiters;
    }

    // UseMiddleware keeps a middleware whose InvokeAsync takes services in a closure's object field.
    private static bool IsPipelineClosure(object owner, FieldInfo field) =>
        field.FieldType == typeof(object)
        && owner.GetType().IsDefined(typeof(CompilerGeneratedAttribute), false);

    private sealed class ReleasableProtector(IDataProtector protector) : IDataProtector
    {
        private IDataProtector? _inner = protector;

        private IDataProtector Inner => _inner ?? throw new ObjectDisposedException(nameof(PortalWebFactory));

        public void Release() => _inner = null;
        public IDataProtector CreateProtector(string purpose) => Inner.CreateProtector(purpose);
        public byte[] Protect(byte[] plaintext) => Inner.Protect(plaintext);
        public byte[] Unprotect(byte[] protectedData) => Inner.Unprotect(protectedData);
    }
}
