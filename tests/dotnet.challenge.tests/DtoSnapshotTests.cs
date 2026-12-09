using dotnet.challenge.api.Services;
using dotnet.challenge.data.Cache;
using dotnet.challenge.data.Entities;

namespace dotnet.challenge.tests;

/// <summary>
/// Responses are immutable snapshots: once returned, they must not change when the
/// underlying state does (otherwise serialising one races with other requests).
/// </summary>
public class DtoSnapshotTests
{
    private static InventoryService NewService() => new(
        new SimpleObjectCache<Guid, Product>(),
        new SimpleObjectCache<Guid, Reservation>());

    [Fact]
    public async Task ProductSnapshot_DoesNotChangeWhenStockLaterChanges()
    {
        var svc = NewService();
        var created = await svc.CreateProductAsync("Widget", 10);
        var fetched = await svc.GetProductAsync(created.Id);

        await svc.TryReserveAsync(created.Id, 4, 60);

        created.Stock.Should().Be(10);
        fetched!.Stock.Should().Be(10);
        (await svc.GetProductAsync(created.Id))!.Stock.Should().Be(6);
    }

    [Fact]
    public async Task ReservationSnapshot_DoesNotChangeWhenStatusLaterChanges()
    {
        var svc = NewService();
        var product = await svc.CreateProductAsync("Widget", 10);
        var (_, reserved) = await svc.TryReserveAsync(product.Id, 2, 60);
        var fetched = await svc.GetReservationAsync(reserved!.Id);

        await svc.ReleaseAsync(reserved.Id);

        reserved.Status.Should().Be(ReservationStatus.Active);
        fetched!.Status.Should().Be(ReservationStatus.Active);
        (await svc.GetReservationAsync(reserved.Id))!.Status.Should().Be(ReservationStatus.Released);
    }

    [Fact]
    public async Task Get_UnknownIds_ReturnNull()
    {
        var svc = NewService();

        (await svc.GetProductAsync(Guid.NewGuid())).Should().BeNull();
        (await svc.GetReservationAsync(Guid.NewGuid())).Should().BeNull();
    }
}
