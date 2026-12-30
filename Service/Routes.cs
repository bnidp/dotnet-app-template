using System.Text.Json;
using System.Text.Json.Serialization;

namespace Service;

internal sealed record Greeting(string Name);

internal sealed record Message([property: JsonPropertyName("message")] string Text);

/// <summary>The answer to every error.</summary>
internal sealed record Problem(string Error)
{
    /// <summary>Gives an error without a body one. The client learns nothing about the inside.</summary>
    public static async Task WriteAsync(HttpResponse response)
    {
        if (response.StatusCode < 400 || response.HasStarted || response.ContentLength is not null)
        {
            return;
        }

        var text = response.StatusCode switch
        {
            StatusCodes.Status400BadRequest => "the body is not the JSON this route expects",
            StatusCodes.Status404NotFound => "not found",
            StatusCodes.Status405MethodNotAllowed => "method not allowed",
            StatusCodes.Status408RequestTimeout => "the body took too long",
            StatusCodes.Status413PayloadTooLarge => "the body is too large",
            StatusCodes.Status415UnsupportedMediaType => "unsupported media type",
            StatusCodes.Status503ServiceUnavailable => "timeout",
            _ => "internal error",
        };
        await response.WriteAsJsonAsync(new Problem(text), Json.Default.Problem);
    }
}

/// <summary>What the routes read and write. Compiled in: no reflection.</summary>
[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(Greeting))]
[JsonSerializable(typeof(Message))]
[JsonSerializable(typeof(Problem))]
internal sealed partial class Json : JsonSerializerContext;

/// <summary>/healthz and /readyz are for the kubelet; replace /v1/hello with the app's own.</summary>
internal static class Routes
{
    public static void Map(IEndpointRouteBuilder app, CancellationToken stopping)
    {
        // The process answers. It asks no other system: a restart would not repair that one.
        app.MapGet("/healthz", () => TypedResults.Ok());
        // Fails while the app shuts down, so that the endpoint leaves the Service.
        app.MapGet("/readyz", () => TypedResults.Text("", statusCode: stopping.IsCancellationRequested ? 503 : 200));

        app.MapGet("/v1/hello", () => TypedResults.Ok(new Message("hello")));
        app.MapPost("/v1/hello", (Greeting greeting) => TypedResults.Ok(new Message($"hello {greeting.Name}")));
    }
}
