using System.Text.Json;
using dotnet.challenge.api;
using dotnet.challenge.api.Models;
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

    // Guards the public contract: DTOs must expose exactly the spec's fields, camelCased.
    [Fact]
    public void ProductResponse_HasExactlyTheSpecFields()
    {
        var json = Serialize(new ProductResponse(Guid.NewGuid(), "Widget", 3));

        PropertyNames(json).Should().BeEquivalentTo(new[] { "id", "name", "stock" });
    }

    [Fact]
    public void ReservationResponse_HasExactlyTheSpecFields()
    {
        var json = Serialize(new ReservationResponse(
            Guid.NewGuid(), Guid.NewGuid(), 1, DateTime.UtcNow, DateTime.UtcNow, ReservationStatus.Active));

        PropertyNames(json).Should().BeEquivalentTo(
            new[] { "id", "productId", "quantity", "createdAt", "expiresAt", "status" });
    }

    private static string[] PropertyNames(string json) =>
        JsonDocument.Parse(json).RootElement.EnumerateObject().Select(p => p.Name).ToArray();

    [Theory]
    [InlineData(ReservationStatus.Active, "Active")]
    [InlineData(ReservationStatus.Confirmed, "Confirmed")]
    [InlineData(ReservationStatus.Released, "Released")]
    [InlineData(ReservationStatus.Expired, "Expired")]
    public void ReservationStatus_IsSerialisedAsAString(ReservationStatus status, string expected)
    {
        var json = Serialize(new ReservationResponse(Guid.NewGuid(), Guid.NewGuid(), 1, DateTime.UtcNow, DateTime.UtcNow, status));

        json.Should().Contain($"\"status\":\"{expected}\"");
    }
}
