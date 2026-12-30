using System.Diagnostics;
using System.Diagnostics.Tracing;
using OpenTelemetry;
using OpenTelemetry.Trace;

namespace Service;

/// <summary>
/// Sends spans to where OTEL_EXPORTER_OTLP_ENDPOINT says, which the platform sets. Without it, as on a laptop, there are
/// none. The SDK reads the variables OTEL_* itself. A trace is never a reason to fail: what goes wrong is logged, and the
/// app goes on without.
/// </summary>
internal sealed partial class Traces : IDisposable
{
    /// <summary>How long the last spans may hold up the end of the app.</summary>
    private const int LastSpansTimeoutMilliseconds = 1000;

    private static readonly ActivitySource Source = new(nameof(Service));

    private readonly Problems problems;
    private readonly TracerProvider provider;

    private Traces(ILogger logger)
    {
        problems = new Problems(logger);
        provider = Sdk.CreateTracerProviderBuilder().AddSource(Source.Name).AddOtlpExporter().Build();
    }

    public static Traces? Start(string? endpoint, ILogger logger) => endpoint is null ? null : new Traces(logger);

    public void Dispose()
    {
        provider.Shutdown(LastSpansTimeoutMilliseconds);
        provider.Dispose();
        problems.Dispose();
    }

    /// <summary>
    /// The span of a request, which continues the trace of who calls. None for a probe, or when nothing is sent. The path
    /// and the query are the client's and can hold secrets: only the template is in it.
    /// </summary>
    public static Activity? StartRequest(HttpRequest request, string method)
    {
        if (request.Path.Value is "/healthz" or "/readyz")
        {
            return null;
        }

        ActivityContext.TryParse(request.Headers["traceparent"], request.Headers["tracestate"], isRemote: true, out var caller);
        return Source.StartActivity(method, ActivityKind.Server, caller)?.SetTag("http.request.method", method);
    }

    /// <summary>The route is known only now.</summary>
    public static void EndRequest(Activity? span, string method, string route, int status)
    {
        if (span is null)
        {
            return;
        }

        span.DisplayName = $"{method} {route}";
        span.SetTag("http.route", route).SetTag("http.response.status_code", status);
        if (status >= StatusCodes.Status500InternalServerError)
        {
            span.SetStatus(ActivityStatusCode.Error);
        }
    }

    /// <summary>The SDK tells its problems as events, which nobody would see.</summary>
    private sealed partial class Problems(ILogger logger) : EventListener
    {
        protected override void OnEventSourceCreated(EventSource eventSource)
        {
            if (eventSource.Name.StartsWith("OpenTelemetry", StringComparison.Ordinal))
            {
                EnableEvents(eventSource, EventLevel.Warning);
            }
        }

        protected override void OnEventWritten(EventWrittenEventArgs eventData) =>
            LogProblem(logger, eventData.EventName, string.Join(' ', eventData.Payload ?? []));

        [LoggerMessage(LogLevel.Warning, "spans may be lost")]
        private static partial void LogProblem(ILogger logger, string? problem, string reason);
    }
}
