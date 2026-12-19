using Microsoft.Extensions.Configuration;
using MorphDB.Service.Infrastructure;

namespace MorphDB.Tests.Unit;

/// <summary>
/// A deployment that still configures a removed feature is refused when the service starts, with the reason, rather
/// than left believing the feature is on: column encryption never round-tripped, and the Redis copy of table
/// definitions could answer with one from before a change.
/// </summary>
public sealed class RemovedSettingsTests
{
    private static IConfiguration Settings(params (string Key, string Value)[] values) =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(values.Select(v => new KeyValuePair<string, string?>(v.Key, v.Value)))
            .Build();

    [Theory]
    [InlineData("Encryption:MasterKey", "AAAA", "*Column encryption has been removed*Encryption:MasterKey*")]
    [InlineData("ConnectionStrings:Redis", "redis:6379", "*Redis schema cache has been removed*ConnectionStrings:Redis*")]
    public void A_removed_setting_refuses_the_start(string key, string value, string message)
    {
        var check = () => RemovedSettings.EnsureAbsent(Settings((key, value)));

        check.Should().Throw<InvalidOperationException>().WithMessage(message);
    }

    [Theory]
    [InlineData("Encryption:MasterKey")]
    [InlineData("ConnectionStrings:Redis")]
    public void An_empty_removed_setting_lets_the_start_proceed(string key)
    {
        var check = () => RemovedSettings.EnsureAbsent(Settings((key, "")));

        check.Should().NotThrow("an empty value configures nothing");
    }

    [Fact]
    public void The_shipped_configuration_names_a_database_and_no_removed_setting()
    {
        // The file ships next to the service assembly, which the test project references.
        var shipped = new ConfigurationBuilder()
            .AddJsonFile(Path.Combine(AppContext.BaseDirectory, "appsettings.json"), optional: false)
            .Build();

        shipped.GetConnectionString("MorphDB").Should().NotBeNullOrWhiteSpace();
        var check = () => RemovedSettings.EnsureAbsent(shipped);
        check.Should().NotThrow();
    }
}
