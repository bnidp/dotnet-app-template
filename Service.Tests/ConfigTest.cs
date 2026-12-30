using Microsoft.Extensions.Logging;
using Xunit;

namespace Service.Tests;

public sealed class ConfigTest
{
    private static readonly Dictionary<string, string> Complete = new()
    {
        ["PORT"] = "8080",
        ["METRICS_PORT"] = "9090",
        ["LOG_LEVEL"] = "warn",
        ["SHUTDOWN_DELAY_SECS"] = "2",
        ["REQUEST_TIMEOUT_SECS"] = "20",
    };

    public static TheoryData<string> Names => [.. Complete.Keys];

    [Fact]
    public void Complete_configuration() => Assert.Equal(
        new Config(8080, 9090, LogLevel.Warning, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(20)),
        Config.Read(Complete.GetValueOrDefault));

    [Theory]
    [MemberData(nameof(Names))]
    public void Every_variable_is_required_and_the_error_names_it(string name)
    {
        var variables = new Dictionary<string, string>(Complete);
        variables.Remove(name);
        var error = Assert.Throws<ConfigException>(() => Config.Read(variables.GetValueOrDefault));
        Assert.Contains($"environment variable {name} is not set", error.Message, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("PORT", "http")]
    [InlineData("METRICS_PORT", "8080")]
    [InlineData("LOG_LEVEL", "loud")]
    [InlineData("REQUEST_TIMEOUT_SECS", "0")]
    public void A_malformed_value_is_refused(string name, string value)
    {
        var variables = new Dictionary<string, string>(Complete) { [name] = value };
        var error = Assert.Throws<ConfigException>(() => Config.Read(variables.GetValueOrDefault));
        Assert.Contains(name, error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void A_value_can_come_from_a_file()
    {
        var path = Path.GetTempFileName();
        File.WriteAllText(path, "from the file\n");
        var variables = new Dictionary<string, string> { ["SECRET_FILE"] = path };
        Assert.Equal("from the file", Config.Setting(variables.GetValueOrDefault, "SECRET"));

        variables["SECRET"] = "x";
        Assert.Throws<ConfigException>(() => Config.Setting(variables.GetValueOrDefault, "SECRET"));

        variables.Remove("SECRET");
        File.Delete(path);
        Assert.Throws<ConfigException>(() => Config.Setting(variables.GetValueOrDefault, "SECRET"));
    }
}
