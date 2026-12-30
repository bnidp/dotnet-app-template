using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Logging.Console;
using Xunit;

namespace Service.Tests;

/// <summary>Against the service as it runs, over real connections.</summary>
public sealed class ServiceTest : IAsyncLifetime
{
    private static readonly CancellationToken Stop = TestContext.Current.CancellationToken;

    private readonly Config config =
        new(FreePort(), FreePort(), LogLevel.Error, TimeSpan.Zero, TimeSpan.FromMilliseconds(500));

    private readonly WebApplication app;
    private readonly HttpClient http;

    public ServiceTest()
    {
        app = Server.Create(config, app =>
        {
            Routes.Map(app, app.Lifetime.ApplicationStopping);
            app.MapGet("/things/{id}", (string id) => TypedResults.Text(id));
            app.MapGet("/slow", (CancellationToken deadline) => Task.Delay(TimeSpan.FromSeconds(10), deadline));
            app.MapGet("/broken", string () => throw new InvalidOperationException("the reason"));
        });
        http = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{config.Port}") };
    }

    public async ValueTask InitializeAsync() => await app.StartAsync(Stop);

    public async ValueTask DisposeAsync()
    {
        http.Dispose();
        await app.DisposeAsync();
    }

    private static int FreePort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private async Task<(int Status, string Body)> SendAsync(HttpMethod method, string path, HttpContent? body)
    {
        using var request = new HttpRequestMessage(method, path) { Content = body };
        using var answer = await http.SendAsync(request, Stop);
        return ((int)answer.StatusCode, await answer.Content.ReadAsStringAsync(Stop));
    }

    private Task<(int Status, string Body)> GetAsync(string path) => SendAsync(HttpMethod.Get, path, null);

    private async Task<(int Status, string Body)> PostAsync(string body)
    {
        using var content = new StringContent(body, Encoding.UTF8, "application/json");
        return await SendAsync(HttpMethod.Post, "/v1/hello", content);
    }

    [Fact]
    public async Task Health_and_readiness_and_connections_end_with_their_answer_while_draining()
    {
        Assert.Equal((200, ""), await GetAsync("/readyz"));
        app.Lifetime.StopApplication();
        foreach (var (path, status) in new[] { ("/readyz", 503), ("/healthz", 200), ("/no-such-route", 404) })
        {
            using var answer = await http.GetAsync(new Uri(path, UriKind.Relative), Stop);
            Assert.Equal(status, (int)answer.StatusCode);
            Assert.True(answer.Headers.ConnectionClose);
        }
    }

    [Fact]
    public async Task The_example_route()
    {
        Assert.Equal((200, """{"message":"hello"}"""), await GetAsync("/v1/hello"));
        Assert.Equal((200, """{"message":"hello Ada"}"""), await PostAsync("""{"name":"Ada"}"""));
    }

    [Theory]
    [InlineData("""{" """)]
    [InlineData("""{"name":1}""")]
    [InlineData("""{"name":null}""")]
    [InlineData("{}")]
    [InlineData("")]
    [InlineData("""{"name":"Ada","more":1}""")]
    [InlineData("""{"name":"Ada"} {}""")]
    public async Task A_body_that_does_not_fit_is_refused(string body) =>
        Assert.Equal((400, """{"error":"the body is not the JSON this route expects"}"""), await PostAsync(body));

    [Fact]
    public async Task A_large_body_is_refused_with_and_without_a_length()
    {
        var body = $$"""{"name":"{{new string('a', Server.MaxBodyBytes)}}"}""";
        Assert.Equal(413, (await PostAsync(body)).Status);
        using var chunked = new StringContent(body, Encoding.UTF8, "application/json");
        using var request = new HttpRequestMessage(HttpMethod.Post, "/v1/hello") { Content = chunked };
        request.Headers.TransferEncodingChunked = true;
        using var answer = await http.SendAsync(request, Stop);
        Assert.Equal(413, (int)answer.StatusCode);
    }

    [Fact]
    public async Task Every_answer_is_counted_by_route_template()
    {
        foreach (var path in new[] { "/things/1", "/things/2", "/no-such-route" })
        {
            await GetAsync(path);
        }

        await SendAsync(new HttpMethod("BREW"), "/no-such-route", null);
        Assert.Equal((503, """{"error":"timeout"}"""), await GetAsync("/slow"));
        Assert.Equal((500, """{"error":"internal error"}"""), await GetAsync("/broken"));

        using var metrics = new HttpClient { BaseAddress = new Uri($"http://127.0.0.1:{config.MetricsPort}") };
        var text = await metrics.GetStringAsync(new Uri("/metrics", UriKind.Relative), Stop);
        foreach (var sample in new[]
        {
            """http_requests_total{method="GET",route="/things/{id}",status="200"} 2""",
            """http_requests_total{method="GET",route="unmatched",status="404"} 1""",
            """http_requests_total{method="other",route="unmatched",status="404"} 1""",
            """http_requests_total{method="GET",route="/slow",status="503"} 1""",
            """http_requests_total{method="GET",route="/broken",status="500"} 1""",
            """http_request_duration_seconds_count{method="GET",route="/broken",status="500"} 1""",
        })
        {
            Assert.Contains(sample, text, StringComparison.Ordinal);
        }

        Assert.DoesNotContain("no-such-route", text, StringComparison.Ordinal);
        Assert.DoesNotContain("BREW", text, StringComparison.Ordinal);

        Assert.Equal(404, (await GetAsync("/metrics")).Status);
        using var other = await metrics.GetAsync(new Uri("/v1/hello", UriKind.Relative), Stop);
        Assert.Equal(HttpStatusCode.NotFound, other.StatusCode);
    }

    [Fact]
    public void A_log_line_has_the_fields_of_its_scope_message_and_error()
    {
        var scopes = new LoggerExternalScopeProvider();
        using var scope = scopes.Push(new Dictionary<string, object?> { ["request_id"] = "id-1" });
        KeyValuePair<string, object?>[] fields =
            [new("metricsPort", 9090), new("seconds", 0.5), new("message", "request"), new("{OriginalFormat}", "{message}")];
        using var written = new StringWriter();
        new JsonLines().Write(
            new LogEntry<KeyValuePair<string, object?>[]>(
                LogLevel.Warning, "Service", default, fields, new InvalidOperationException("the reason"), (_, _) => "request"),
            scopes,
            written);

        using var line = JsonDocument.Parse(written.ToString());
        var root = line.RootElement;
        Assert.True(root.GetProperty("timestamp").TryGetDateTimeOffset(out _));
        Assert.Equal("WARN", root.GetProperty("level").GetString());
        Assert.Equal("request", root.GetProperty("message").GetString());
        Assert.Equal("id-1", root.GetProperty("request_id").GetString());
        Assert.Equal(9090, root.GetProperty("metrics_port").GetInt32());
        Assert.Contains("the reason", root.GetProperty("error").GetString(), StringComparison.Ordinal);
        Assert.Equal(
            ["timestamp", "level", "message", "request_id", "metrics_port", "seconds", "error"],
            root.EnumerateObject().Select(field => field.Name));
    }
}
