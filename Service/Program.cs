using Service;

return await Program.RunAsync(args);

/// <summary>An HTTP service for the bnidp platform.</summary>
internal sealed partial class Program
{
    public static async Task<int> RunAsync(string[] args)
    {
        if (args.Length > 0)
        {
            return Fail($"unknown arguments [{string.Join(", ", args)}]", null);
        }

        try
        {
            var config = Config.Read(Environment.GetEnvironmentVariable);
            await using var app = Server.Create(config, app => Routes.Map(app, app.Lifetime.ApplicationStopping));
            using var traces = Traces.Start(
                Environment.GetEnvironmentVariable("OTEL_EXPORTER_OTLP_ENDPOINT"), app.Services.GetRequiredService<ILogger<Traces>>());
            await ServeAsync(app, config);
            return 0;
        }
        catch (ConfigException exception)
        {
            return Fail(exception.Message, null);
        }
#pragma warning disable CA1031 // the last line has to be JSON too
        catch (Exception exception)
#pragma warning restore CA1031
        {
            return Fail("stopped", exception);
        }
    }

    /// <summary>Returns after SIGTERM, when every open request is answered.</summary>
    private static async Task ServeAsync(WebApplication app, Config config)
    {
        var logger = app.Services.GetRequiredService<ILogger<Program>>();
        // SIGTERM cancels this token and does nothing else; /readyz looks at it.
        var stop = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var registration = app.Lifetime.ApplicationStopping.Register(stop.SetResult);
        await app.StartAsync();
        LogListening(logger, config.Port, config.MetricsPort);

        await stop.Task;
        LogDraining(logger);
        await Task.Delay(config.ShutdownDelay);
        using var overdue = new CancellationTokenSource(config.RequestTimeout);
        await app.StopAsync(overdue.Token);
        LogStopped(logger);
    }

    private static int Fail(string message, Exception? exception)
    {
        // Disposed, because that writes what it still holds.
        using var logging = LoggerFactory.Create(builder => JsonLines.Configure(builder, LogLevel.Error));
        LogFailure(logging.CreateLogger<Program>(), message, exception);
        return 1;
    }

    [LoggerMessage(LogLevel.Information, "listening")]
    private static partial void LogListening(ILogger logger, int port, int metricsPort);

    [LoggerMessage(LogLevel.Information, "shutting down: not ready, draining")]
    private static partial void LogDraining(ILogger logger);

    [LoggerMessage(LogLevel.Information, "stopped")]
    private static partial void LogStopped(ILogger logger);

    [LoggerMessage(LogLevel.Error, "{message}")]
    private static partial void LogFailure(ILogger logger, string message, Exception? exception);
}
