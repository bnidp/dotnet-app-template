using System.Globalization;

namespace Service;

/// <summary>A setting is missing or malformed.</summary>
internal sealed class ConfigException(string message, Exception? cause) : Exception(message, cause);

/// <summary>
/// Settings from environment variables. Every one is required: a missing or malformed value stops the start with the
/// name of the variable, it is never replaced by a default. The values are in deploy/values.yaml for the cluster and
/// in the task `dev` of mise.toml for a laptop.
/// </summary>
/// <param name="ShutdownDelay">How long to keep serving after SIGTERM with /readyz failing, so that the endpoint is
/// removed from the Service before connections are refused.</param>
/// <param name="RequestTimeout">Upper bound of a request, and of the requests still open when the delay is over.</param>
internal sealed record Config(
    int Port, int MetricsPort, LogLevel LogLevel, TimeSpan ShutdownDelay, TimeSpan RequestTimeout)
{
    /// <param name="get">Environment.GetEnvironmentVariable; tests pass a dictionary.</param>
    public static Config Read(Func<string, string?> get)
    {
        var config = new Config(
            Parsed(get, "PORT", ParsePort),
            Parsed(get, "METRICS_PORT", ParsePort),
            Parsed(get, "LOG_LEVEL", ParseLevel),
            Parsed(get, "SHUTDOWN_DELAY_SECS", text => TimeSpan.FromSeconds(ParseInteger(text, 0, 3600))),
            Parsed(get, "REQUEST_TIMEOUT_SECS", text => TimeSpan.FromSeconds(ParseInteger(text, 1, 3600))));
        return config.Port != config.MetricsPort
            ? config
            : throw new ConfigException(
                $"PORT and METRICS_PORT are both {config.Port}: the two listeners need different ports", null);
    }

    /// <summary>
    /// The value of a variable, or the content of the file that &lt;name&gt;_FILE names. Use the file for secrets, and
    /// never put a secret into an error.
    /// </summary>
    public static string Setting(Func<string, string?> get, string name)
    {
        switch (get(name), get($"{name}_FILE"))
        {
            case (not null, not null):
                throw new ConfigException($"both {name} and {name}_FILE are set", null);
            case ({ } value, null):
                return value;
            case (null, { } path):
                try
                {
                    return File.ReadAllText(path).TrimEnd('\r', '\n');
                }
                catch (Exception cause) when (cause is IOException or UnauthorizedAccessException)
                {
                    throw new ConfigException($"cannot read what {name}_FILE names: {cause.Message}", cause);
                }

            default:
                throw new ConfigException($"environment variable {name} is not set, and neither is {name}_FILE", null);
        }
    }

    private static T Parsed<T>(Func<string, string?> get, string name, Func<string, T> parse)
    {
        var text = Setting(get, name);
        try
        {
            return parse(text);
        }
        catch (FormatException cause)
        {
            throw new ConfigException($"environment variable {name}='{text}' is invalid: {cause.Message}", cause);
        }
    }

    private static int ParseInteger(string text, int min, int max) =>
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out var value) && value >= min && value <= max
            ? value
            : throw new FormatException($"expected a number from {min} to {max}");

    private static int ParsePort(string text) => ParseInteger(text, 1, 65_535);

    private static LogLevel ParseLevel(string text) => text switch
    {
        "debug" => LogLevel.Debug,
        "info" => LogLevel.Information,
        "warn" => LogLevel.Warning,
        "error" => LogLevel.Error,
        _ => throw new FormatException("expected debug, info, warn or error"),
    };
}
