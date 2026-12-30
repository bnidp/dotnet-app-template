using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging.Console;

namespace Service;

/// <summary>JSON lines with `timestamp`, `level` and `message`, as apps in every language write them.</summary>
internal sealed class JsonLines() : ConsoleFormatter(FormatterName)
{
    private const string FormatterName = "json-lines";

    // Not for HTML: quotes and letters stay readable.
    private static readonly JsonWriterOptions Options = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>Of libraries only the warnings: what they log can be a client's, or a secret.</summary>
    public static void Configure(ILoggingBuilder logging, LogLevel level) => logging
        .AddConsoleFormatter<JsonLines, ConsoleFormatterOptions>()
        .AddConsole(console => console.FormatterName = FormatterName)
        .SetMinimumLevel(level > LogLevel.Warning ? level : LogLevel.Warning)
        .AddFilter(nameof(Service), level)
        // Off, it also adds no fields of its own to the lines of a request: one is the path, which is the client's.
        .AddFilter("Microsoft.AspNetCore.Hosting.Diagnostics", LogLevel.None);

    public override void Write<TState>(
        in LogEntry<TState> logEntry, IExternalScopeProvider? scopeProvider, TextWriter textWriter)
    {
        var line = new ArrayBufferWriter<byte>();
        using (var json = new Utf8JsonWriter(line, Options))
        {
            json.WriteStartObject();
            json.WriteString("timestamp", DateTime.UtcNow);
            json.WriteString("level", NameOf(logEntry.LogLevel));
            json.WriteString("message", logEntry.Formatter(logEntry.State, null));
            scopeProvider?.ForEachScope(WriteFields, json);
            WriteFields(logEntry.State, json);
            if (logEntry.Exception is { } exception)
            {
                json.WriteString("error", exception.ToString());
            }

            json.WriteEndObject();
        }

        textWriter.WriteLine(Encoding.UTF8.GetString(line.WrittenSpan));
    }

    private static void WriteFields(object? fields, Utf8JsonWriter json)
    {
        if (fields is not IEnumerable<KeyValuePair<string, object?>> pairs)
        {
            return;
        }

        foreach (var (name, value) in pairs)
        {
            // The line has the message already.
            if (name is "{OriginalFormat}" or "message")
            {
                continue;
            }

            json.WritePropertyName(JsonNamingPolicy.SnakeCaseLower.ConvertName(name));
            switch (value)
            {
                case int number:
                    json.WriteNumberValue(number);
                    break;
                case double number:
                    json.WriteNumberValue(number);
                    break;
                default:
                    json.WriteStringValue(Convert.ToString(value, CultureInfo.InvariantCulture));
                    break;
            }
        }
    }

    private static string NameOf(LogLevel level) => level switch
    {
        LogLevel.Trace or LogLevel.Debug => "DEBUG",
        LogLevel.Information => "INFO",
        LogLevel.Warning => "WARN",
        _ => "ERROR",
    };
}
