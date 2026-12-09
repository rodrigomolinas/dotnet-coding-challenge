using dotnet.challenge.api.Models;
using dotnet.challenge.api.Services;
using dotnet.challenge.data.Cache;
using dotnet.challenge.data.Entities;

namespace dotnet.challenge.tests;

public class InventoryLifecycleTests
{
    // A negative TTL yields an already-lapsed reservation, so expiry is deterministic
    // and the tests never sleep.
    private const int Lapsed = -1;
    private const int Live = 60;

    private static InventoryService NewService() => new(
        new SimpleObjectCache<Guid, Product>(),
        new SimpleObjectCache<Guid, Reservation>());

    private static async Task<int> StockAsync(InventoryService svc, Guid productId)
        => (await svc.GetProductAsync(productId))!.Stock;

    private static async Task<(InventoryService Svc, Guid ProductId, ReservationResponse Reservation)> ReservedAsync(
        int stock, int quantity, int ttlSeconds)
    {
        var svc = NewService();
        var product = await svc.CreateProductAsync("Widget", stock);
        var (_, reservation) = await svc.TryReserveAsync(product.Id, quantity, ttlSeconds);
        return (svc, product.Id, reservation!);
    }

    // Releases all racers at once WITHOUT blocking threads. A Barrier would pin thread-pool
    // threads, and xUnit runs test classes in parallel, so it can starve ConcurrencyTests.
    private static TaskCompletionSource NewStartSignal()
        => new(TaskCreationOptions.RunContinuationsAsynchronously);

    // ---- Confirm ----

    [Fact]
    public async Task Confirm_UnknownReservation_ReturnsNotFound()
    {
        (await NewService().ConfirmAsync(Guid.NewGuid())).Should().Be(ConfirmResult.NotFound);
    }

    [Fact]
    public async Task Confirm_IsIdempotent()
    {
        var (svc, productId, r) = await ReservedAsync(stock: 5, quantity: 2, Live);

        (await svc.ConfirmAsync(r.Id)).Should().Be(ConfirmResult.Success);
        (await svc.ConfirmAsync(r.Id)).Should().Be(ConfirmResult.AlreadyConfirmed);

        (await svc.GetReservationAsync(r.Id))!.Status.Should().Be(ReservationStatus.Confirmed);
        (await StockAsync(svc, productId)).Should().Be(3, "confirming must not change stock");
    }

    [Fact]
    public async Task Confirm_ReleasedReservation_ReturnsIllegalState()
    {
        var (svc, _, r) = await ReservedAsync(stock: 5, quantity: 2, Live);
        await svc.ReleaseAsync(r.Id);

        (await svc.ConfirmAsync(r.Id)).Should().Be(ConfirmResult.IllegalState);
    }

    [Fact]
    public async Task Confirm_LapsedReservation_ReturnsIllegalStateAndReturnsStock()
    {
        var (svc, productId, r) = await ReservedAsync(stock: 5, quantity: 2, Lapsed);

        (await svc.ConfirmAsync(r.Id)).Should().Be(ConfirmResult.IllegalState);

        (await svc.GetReservationAsync(r.Id))!.Status.Should().Be(ReservationStatus.Expired);
        (await StockAsync(svc, productId)).Should().Be(5);
    }

    // ---- Release ----

    [Fact]
    public async Task Release_UnknownReservation_ReturnsNotFound()
    {
        (await NewService().ReleaseAsync(Guid.NewGuid())).Should().Be(ReleaseResult.NotFound);
    }

    [Fact]
    public async Task Release_IsIdempotent_AndReturnsExactlyTheReservedQuantityOnce()
    {
        var (svc, productId, r) = await ReservedAsync(stock: 5, quantity: 3, Live);

        (await svc.ReleaseAsync(r.Id)).Should().Be(ReleaseResult.Success);
        (await svc.ReleaseAsync(r.Id)).Should().Be(ReleaseResult.AlreadyReleased);
        (await svc.ReleaseAsync(r.Id)).Should().Be(ReleaseResult.AlreadyReleased);

        (await StockAsync(svc, productId)).Should().Be(5, "stock is returned once, not once per call");
    }

    [Fact]
    public async Task Release_ConfirmedReservation_ReturnsStock()
    {
        var (svc, productId, r) = await ReservedAsync(stock: 5, quantity: 2, Live);
        await svc.ConfirmAsync(r.Id);

        (await svc.ReleaseAsync(r.Id)).Should().Be(ReleaseResult.Success);

        (await StockAsync(svc, productId)).Should().Be(5);
    }

    [Fact]
    public async Task Release_LapsedReservation_IsNoOpAndDoesNotDoubleReturnStock()
    {
        var (svc, productId, r) = await ReservedAsync(stock: 5, quantity: 2, Lapsed);

        (await svc.ReleaseAsync(r.Id)).Should().Be(ReleaseResult.AlreadyReleased);

        (await StockAsync(svc, productId)).Should().Be(5, "expiry already returned the stock");
    }

    // ---- Expiry ----

    [Fact]
    public async Task Get_AfterExpiry_ObservesExpiredStateAndRestoredStock_WithoutWaitingForTheSweeper()
    {
        var (svc, productId, r) = await ReservedAsync(stock: 5, quantity: 2, Lapsed);

        (await svc.GetReservationAsync(r.Id))!.Status.Should().Be(ReservationStatus.Expired);
        (await StockAsync(svc, productId)).Should().Be(5);
    }

    [Fact]
    public async Task Sweep_ReturnsStockOnce_EvenWhenRunRepeatedly()
    {
        var (svc, productId, _) = await ReservedAsync(stock: 5, quantity: 2, Lapsed);

        await svc.SweepExpiredAsync();
        await svc.SweepExpiredAsync();

        (await StockAsync(svc, productId)).Should().Be(5);
    }

    [Fact]
    public async Task Sweep_LeavesLiveAndConfirmedReservationsAlone()
    {
        var svc = NewService();
        var product = await svc.CreateProductAsync("Widget", 10);
        var (_, live) = await svc.TryReserveAsync(product.Id, 2, Live);
        var (_, confirmed) = await svc.TryReserveAsync(product.Id, 3, Live);
        await svc.ConfirmAsync(confirmed!.Id);

        await svc.SweepExpiredAsync();

        (await svc.GetReservationAsync(live!.Id))!.Status.Should().Be(ReservationStatus.Active);
        (await svc.GetReservationAsync(confirmed.Id))!.Status.Should().Be(ReservationStatus.Confirmed);
        (await StockAsync(svc, product.Id)).Should().Be(5);
    }

    [Fact]
    public async Task Reserve_CountsStockFromLapsedReservationsThatWerentSweptYet()
    {
        var (svc, productId, _) = await ReservedAsync(stock: 1, quantity: 1, Lapsed);

        var (result, _) = await svc.TryReserveAsync(productId, 1, Live);

        result.Should().Be(ReserveResult.Success);
    }

    [Fact]
    public async Task Sweep_WithCancelledToken_ThrowsInsteadOfWaitingForTheGate()
    {
        var svc = NewService();
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        var act = () => svc.SweepExpiredAsync(cts.Token);

        await act.Should().ThrowAsync<OperationCanceledException>();
    }

    // ---- Races: release / confirm / sweep / expiry on the same reservations ----

    [Fact]
    public async Task ReleaseAndSweepRacing_ReturnStockExactlyOnce()
    {
        for (var iteration = 0; iteration < 20; iteration++)
        {
            var svc = NewService();
            var product = await svc.CreateProductAsync("Widget", 10);
            var ids = new List<Guid>();
            for (var i = 0; i < 10; i++)
            {
                var (_, r) = await svc.TryReserveAsync(product.Id, 1, Lapsed);
                ids.Add(r!.Id);
            }

            var start = NewStartSignal();
            var tasks = ids.SelectMany(id => new Task[]
            {
                Task.Run(async () => { await start.Task; return await svc.ReleaseAsync(id); }),
                Task.Run(async () => { await start.Task; return await svc.ReleaseAsync(id); }),
                Task.Run(async () => { await start.Task; await svc.SweepExpiredAsync(); return 0; }),
                Task.Run(async () => { await start.Task; await svc.GetProductAsync(product.Id); return 0; }),
            }).ToArray();
            start.SetResult();
            await Task.WhenAll(tasks).WaitAsync(TimeSpan.FromSeconds(10));

            (await StockAsync(svc, product.Id)).Should().Be(10, $"iteration {iteration}: never more, never less");
        }
    }

    [Fact]
    public async Task ConfirmAndReleaseRacing_LeaveAConsistentOutcome()
    {
        for (var iteration = 0; iteration < 20; iteration++)
        {
            var (svc, productId, r) = await ReservedAsync(stock: 5, quantity: 2, Live);

            var start = NewStartSignal();
            var confirm = Task.Run(async () => { await start.Task; return await svc.ConfirmAsync(r.Id); });
            var release = Task.Run(async () => { await start.Task; return await svc.ReleaseAsync(r.Id); });
            start.SetResult();
            await Task.WhenAll(confirm, release).WaitAsync(TimeSpan.FromSeconds(10));

            var status = (await svc.GetReservationAsync(r.Id))!.Status;
            var stock = await StockAsync(svc, productId);

            // Confirm-then-release ends Released with stock back; release-then-confirm is
            // rejected. Either way the reservation ends Released and stock is fully returned.
            status.Should().Be(ReservationStatus.Released, $"iteration {iteration}");
            stock.Should().Be(5, $"iteration {iteration}");
        }
    }
}
