using System.Text.Json;
using dotnet.challenge.api;
using dotnet.challenge.data.Entities;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace dotnet.challenge.tests;

public class JsonContractTests
{
    // Serialises with the options the real app registers (via Startup), so the wire format
    // is tested, which calling controllers directly can't do.
    private static string Serialize(object value)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        new Startup(new ConfigurationBuilder().Build()).ConfigureServices(services);
        var options = services.BuildServiceProvider().GetRequiredService<IOptions<JsonOptions>>().Value;
        return JsonSerializer.Serialize(value, options.JsonSerializerOptions);
    }

    [Theory]
    [InlineData(ReservationStatus.Active, "Active")]
    [InlineData(ReservationStatus.Confirmed, "Confirmed")]
    [InlineData(ReservationStatus.Released, "Released")]
    [InlineData(ReservationStatus.Expired, "Expired")]
    public void ReservationStatus_IsSerialisedAsAString(ReservationStatus status, string expected)
    {
        var json = Serialize(new Reservation { Status = status });

        json.Should().Contain($"\"status\":\"{expected}\"");
    }
}
