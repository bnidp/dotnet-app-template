using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Prometheus;

namespace Service;

internal static class Server
{
    /// <summary>A larger body is refused with 413.</summary>
    public const int MaxBodyBytes = 1024 * 1024;

    /// <summary>The app, not started. Nothing in it reads the environment or a file: `config` is all it knows.</summary>
    /// <param name="map">The routes; tests add their own.</param>
    public static WebApplication Create(Config config, Action<WebApplication> map)
    {
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
        JsonLines.Configure(builder.Logging, config.LogLevel);
        builder.WebHost.UseKestrelCore().ConfigureKestrel(kestrel => Limit(kestrel, config));
        builder.Services.AddRoutingCore();
        builder.Services.AddSingleton(config);
        var registry = Metrics.NewCustomRegistry();
        builder.Services.AddSingleton(registry);
        builder.Services.Configure<RouteHandlerOptions>(options => options.ThrowOnBadRequest = true);
        builder.Services.ConfigureHttpJsonOptions(options =>
        {
            // Refuse what does not match a type instead of leaving it out.
            options.SerializerOptions.UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow;
            options.SerializerOptions.RespectNullableAnnotations = true;
            options.SerializerOptions.RespectRequiredConstructorParameters = true;
            options.SerializerOptions.TypeInfoResolver = Json.Default;
        });

        var app = builder.Build();
        // By the port a request came in on, which no client can make up: the port http never serves metrics, so they
        // are not reachable through the Gateway.
        app.MapWhen(
            context => context.Connection.LocalPort == config.MetricsPort,
            metrics => metrics.UseMetricServer(settings => settings.Registry = registry, "/metrics"));
        app.UseMiddleware<Observe>();
        app.UseRouting();
        map(app);
        app.UseEndpoints(_ => { });
        return app;
    }

    private static void Limit(KestrelServerOptions kestrel, Config config)
    {
        kestrel.AddServerHeader = false;
        kestrel.ListenAnyIP(config.Port, listener => listener.Protocols = HttpProtocols.Http1);
        kestrel.ListenAnyIP(config.MetricsPort, listener => listener.Protocols = HttpProtocols.Http1);
        kestrel.Limits.MaxRequestBodySize = MaxBodyBytes;
        // A client has this long to send its headers, and after this long its body has to have come at 240 bytes
        // per second.
        kestrel.Limits.RequestHeadersTimeout = TimeSpan.FromSeconds(5);
        kestrel.Limits.MinRequestBodyDataRate = new MinDataRate(240, TimeSpan.FromSeconds(15));
        // Longer than the hour after which the gateway closes an idle connection. Whoever closes first can do so just
        // when the other sends a request, which then fails.
        kestrel.Limits.KeepAliveTimeout = TimeSpan.FromMinutes(65);
    }
}
