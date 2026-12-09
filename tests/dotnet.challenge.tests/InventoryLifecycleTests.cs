using dotnet.challenge.api.Models;
using dotnet.challenge.api.Services;
using dotnet.challenge.data.Cache;
using dotnet.challenge.data.Entities;

namespace dotnet.challenge.tests;

public class InventoryLifecycleTests
{
    // Reservations are made with a 60s TTL; "lapsed" ones then have the clock moved past
    // it, so expiry is deterministic and the tests never sleep.
    private const int Ttl = 60;
    private const bool Lapsed = true;
    private const bool Live = false;

    // xUnit creates a fresh instance per test, so each test gets its own clock.
    private readonly ManualClock _clock = new();

    private void LapseAll() => _clock.Advance(TimeSpan.FromSeconds(Ttl + 1));

    private InventoryService NewService() => new(
        new SimpleObjectCache<Guid, Product>(),
        new SimpleObjectCache<Guid, Reservation>(),
        _clock);

    private static async Task<int> StockAsync(InventoryService svc, Guid productId)
        => (await svc.GetProductAsync(productId))!.Stock;

    private async Task<(InventoryService Svc, Guid ProductId, ReservationResponse Reservation)> ReservedAsync(
        int stock, int quantity, bool lapsed)
    {
        var svc = NewService();
        var product = await svc.CreateProductAsync("Widget", stock);
        var (_, reservation) = await svc.TryReserveAsync(product.Id, quantity, Ttl);
        if (lapsed)
        {
            LapseAll();
        }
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
        var (_, live) = await svc.TryReserveAsync(product.Id, 2, Ttl);
        var (_, confirmed) = await svc.TryReserveAsync(product.Id, 3, Ttl);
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

        var (result, _) = await svc.TryReserveAsync(productId, 1, Ttl);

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

    // ---- Service guards its own invariants, not just the HTTP DTO ----

    [Theory]
    [InlineData(0, Ttl)]
    [InlineData(-5, Ttl)]
    [InlineData(1, 0)]
    [InlineData(1, -1)]
    public async Task Reserve_RejectsNonPositiveQuantityOrTtl_WithoutTouchingStock(int quantity, int ttlSeconds)
    {
        var svc = NewService();
        var product = await svc.CreateProductAsync("Widget", 5);

        var act = () => svc.TryReserveAsync(product.Id, quantity, ttlSeconds);

        await act.Should().ThrowAsync<ArgumentOutOfRangeException>();
        (await StockAsync(svc, product.Id)).Should().Be(5);
    }

    [Fact]
    public async Task CreateProduct_RejectsNegativeStock()
    {
        var act = () => NewService().CreateProductAsync("Widget", -1);

        await act.Should().ThrowAsync<ArgumentOutOfRangeException>();
    }

    // ---- Status changes are written back, not just mutated on the cached object ----

    [Fact]
    public async Task StatusChanges_ArePersisted_EvenWhenTheCacheReturnsCopies()
    {
        var products = new CopyingCache<Product>(p => new Product { Id = p.Id, Name = p.Name, Stock = p.Stock });
        var reservations = new CopyingCache<Reservation>(r => new Reservation
        {
            Id = r.Id, ProductId = r.ProductId, Quantity = r.Quantity,
            CreatedAt = r.CreatedAt, ExpiresAt = r.ExpiresAt, Status = r.Status
        });
        var svc = new InventoryService(products, reservations, _clock);
        var product = await svc.CreateProductAsync("Widget", 10);
        var (_, toConfirm) = await svc.TryReserveAsync(product.Id, 1, Ttl);
        var (_, toRelease) = await svc.TryReserveAsync(product.Id, 2, Ttl);
        var (_, toExpire) = await svc.TryReserveAsync(product.Id, 3, Ttl);

        await svc.ConfirmAsync(toConfirm!.Id);
        await svc.ReleaseAsync(toRelease!.Id);
        LapseAll();
        await svc.SweepExpiredAsync();

        (await svc.GetReservationAsync(toConfirm.Id))!.Status.Should().Be(ReservationStatus.Confirmed);
        (await svc.GetReservationAsync(toRelease.Id))!.Status.Should().Be(ReservationStatus.Released);
        (await svc.GetReservationAsync(toExpire!.Id))!.Status.Should().Be(ReservationStatus.Expired);
        (await StockAsync(svc, product.Id)).Should().Be(9, "only the confirmed unit stays taken");
        (await svc.ReleaseAsync(toExpire.Id)).Should().Be(ReleaseResult.AlreadyReleased, "expiry must not be re-settled");
        (await StockAsync(svc, product.Id)).Should().Be(9);
    }

    /// <summary>Hands out copies, like any real store would, so in-place mutation is lost.</summary>
    private sealed class CopyingCache<T>(Func<T, T> copy) : ISimpleObjectCache<Guid, T> where T : class
    {
        private readonly SimpleObjectCache<Guid, T> _inner = new();

        public Task AddAsync(Guid key, T value) => _inner.AddAsync(key, copy(value));
        public Task DeleteAsync(Guid key) => _inner.DeleteAsync(key);
        public async Task<T?> GetAsync(Guid key) => await _inner.GetAsync(key) is { } v ? copy(v) : null;
        public async Task<IEnumerable<T>> GetAllAsync() => (await _inner.GetAllAsync()).Select(copy).ToList();
        public Task UpdateAsync(Guid key, T value) => _inner.UpdateAsync(key, copy(value));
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
                var (_, r) = await svc.TryReserveAsync(product.Id, 1, Ttl);
                ids.Add(r!.Id);
            }
            LapseAll();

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
