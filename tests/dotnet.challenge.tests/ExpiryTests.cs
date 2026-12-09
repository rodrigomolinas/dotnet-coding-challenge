using dotnet.challenge.api.Services;
using dotnet.challenge.data.Cache;
using dotnet.challenge.data.Entities;

namespace dotnet.challenge.tests;

public class ExpiryTests
{
    // Expiry is driven only by the injected clock, so it can no longer depend on the
    // server's local timezone (the original DateTime.Now defect).
    [Theory]
    [InlineData(59, ReservationStatus.Active)]
    [InlineData(60, ReservationStatus.Active)]
    [InlineData(61, ReservationStatus.Expired)]
    public async Task Reservation_ExpiresExactlyWhenTheClockPassesItsTtl(int secondsLater, ReservationStatus expected)
    {
        var clock = new ManualClock();
        var svc = new InventoryService(
            new SimpleObjectCache<Guid, Product>(), new SimpleObjectCache<Guid, Reservation>(), clock);
        var product = await svc.CreateProductAsync("Widget", 5);
        var (_, r) = await svc.TryReserveAsync(product.Id, 2, ttlSeconds: 60);

        clock.Advance(TimeSpan.FromSeconds(secondsLater));

        (await svc.GetReservationAsync(r!.Id))!.Status.Should().Be(expected);
        (await svc.GetProductAsync(product.Id))!.Stock.Should().Be(expected == ReservationStatus.Expired ? 5 : 3);
    }
}
