using System.Diagnostics;
using System.Globalization;
using System.Text.RegularExpressions;
using Prometheus;

namespace Service;

/// <summary>
/// Around everything else: limits a request, and counts, measures and logs its answer, also a timeout, an error and an
/// unknown path.
/// </summary>
internal sealed partial class Observe(
    RequestDelegate next, ILogger<Observe> logger, IHostApplicationLifetime lifetime, Config config, CollectorRegistry registry)
{
    private static readonly string[] Labels = ["method", "route", "status"];

    // Served on METRICS_PORT only, see Server. Register the app's own metrics in the same registry.
    private readonly Counter requests = Metrics.WithCustomRegistry(registry)
        .CreateCounter("http_requests_total", "Answered requests.", Labels);

    private readonly Histogram duration = Metrics.WithCustomRegistry(registry).CreateHistogram(
        "http_request_duration_seconds",
        "Time to answer a request.",
        Labels,
        new HistogramConfiguration { Buckets = [0.005, 0.01, 0.025, 0.05, 0.1, 0.25, 0.5, 1, 2.5, 5, 10] });

    public async Task InvokeAsync(HttpContext context)
    {
        var start = Stopwatch.GetTimestamp();
        var method = MethodLabel(context.Request.Method);
        using var span = Traces.StartRequest(context.Request, method);
        var fields = new Dictionary<string, object?> { ["request_id"] = RequestId(context.Request) };
        if (span is not null)
        {
            fields["trace_id"] = span.TraceId;
        }

        using var scope = logger.BeginScope(fields);
        if (lifetime.ApplicationStopping.IsCancellationRequested)
        {
            // The connection ends with its answer, so that clients that keep theirs, like the gateway, are gone before
            // the listener is.
            context.Response.Headers.Connection = "close";
        }

        // Handlers get this token as a parameter and pass it on: that is what ends them.
        var clientGone = context.RequestAborted;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(clientGone);
        deadline.CancelAfter(config.RequestTimeout);
        context.RequestAborted = deadline.Token;
        try
        {
            await next(context);
        }
#pragma warning disable CA1031 // every error gets an answer
        catch (Exception exception) when (!context.Response.HasStarted && !clientGone.IsCancellationRequested)
#pragma warning restore CA1031
        {
            context.Response.StatusCode = StatusOf(exception, deadline.IsCancellationRequested);
            if (context.Response.StatusCode == StatusCodes.Status500InternalServerError)
            {
                // For the log only: the client learns nothing about the inside.
                LogFailure(exception);
            }
        }
        finally
        {
            context.RequestAborted = clientGone;
        }

        // The template, like /v1/notes/{id}, never the path: a client must not be able to make up label values.
        var route = (context.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText ?? "unmatched";
        if (clientGone.IsCancellationRequested)
        {
            // Nobody was answered, and it is no error of the app.
            LogClientGone(method, route);
            return;
        }

        await Problem.WriteAsync(context.Response);
        var status = context.Response.StatusCode;
        var seconds = Stopwatch.GetElapsedTime(start).TotalSeconds;
        string[] labels = [method, route, status.ToString(CultureInfo.InvariantCulture)];
        requests.WithLabels(labels).Inc();
        duration.WithLabels(labels).Observe(seconds);
        var level = LevelOf(route, status);
        LogRequest(level, method, route, status, seconds);
        Traces.EndRequest(span, method, route, status);
    }

    /// <summary>503 for a request that takes too long: a canary has to see it.</summary>
    private static int StatusOf(Exception exception, bool late) => exception switch
    {
        BadHttpRequestException refused => refused.StatusCode,
        OperationCanceledException when late => StatusCodes.Status503ServiceUnavailable,
        _ => StatusCodes.Status500InternalServerError,
    };

    private static LogLevel LevelOf(string route, int status) => route switch
    {
        "/healthz" or "/readyz" => LogLevel.Debug,
        _ => status >= 500 ? LogLevel.Error : LogLevel.Information,
    };

    /// <summary>HTTP allows any word as a method.</summary>
    private static string MethodLabel(string method) =>
        method is "GET" or "HEAD" or "POST" or "PUT" or "PATCH" or "DELETE" or "OPTIONS" ? method : "other";

    /// <summary>The ID the gateway gave the request, or a new one when there is none fit for a log.</summary>
    private static string RequestId(HttpRequest request) =>
        request.Headers["x-request-id"] is [{ } id] && FitForLog().IsMatch(id) ? id : Guid.NewGuid().ToString();

    [GeneratedRegex(@"\A[!-~]{1,64}\z")]
    private static partial Regex FitForLog();

    // The path and the query are the client's and can hold secrets: only the template is logged.
    [LoggerMessage(Message = "request")]
    private partial void LogRequest(LogLevel level, string method, string route, int status, double seconds);

    [LoggerMessage(LogLevel.Information, "the client went away")]
    private partial void LogClientGone(string method, string route);

    [LoggerMessage(LogLevel.Error, "request failed")]
    private partial void LogFailure(Exception exception);
}
