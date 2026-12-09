using dotnet.challenge.api.Controllers;
using dotnet.challenge.api.Models;
using dotnet.challenge.api.Services;
using dotnet.challenge.data.Cache;
using dotnet.challenge.data.Entities;

namespace dotnet.challenge.tests;

public class CancellationTests
{
    private static readonly CancellationToken Cancelled = new(canceled: true);

    private static InventoryService NewService() => new(
        new SimpleObjectCache<Guid, Product>(),
        new SimpleObjectCache<Guid, Reservation>());

    // ---- A cancelled token is honoured on every service entry point, with no side effects ----

    [Fact]
    public async Task EveryServiceMethod_ThrowsWhenAlreadyCancelled()
    {
        var svc = NewService();
        var id = Guid.NewGuid();

        var calls = new Func<Task>[]
        {
            () => svc.CreateProductAsync("W", 1, Cancelled),
            () => svc.GetProductAsync(id, Cancelled),
            () => svc.TryReserveAsync(id, 1, 60, Cancelled),
            () => svc.GetReservationAsync(id, Cancelled),
            () => svc.ConfirmAsync(id, Cancelled),
            () => svc.ReleaseAsync(id, Cancelled),
            () => svc.SweepExpiredAsync(Cancelled),
        };

        foreach (var call in calls)
        {
            await call.Should().ThrowAsync<OperationCanceledException>();
        }
    }

    [Fact]
    public async Task CancelledReserve_ChangesNothing()
    {
        var svc = NewService();
        var product = await svc.CreateProductAsync("W", 5);

        await ((Func<Task>)(() => svc.TryReserveAsync(product.Id, 2, 60, Cancelled)))
            .Should().ThrowAsync<OperationCanceledException>();

        (await svc.GetProductAsync(product.Id))!.Stock.Should().Be(5);
    }

    [Fact]
    public async Task CancelledRelease_LeavesTheReservationActive()
    {
        var svc = NewService();
        var product = await svc.CreateProductAsync("W", 5);
        var (_, reservation) = await svc.TryReserveAsync(product.Id, 2, 60);

        await ((Func<Task>)(() => svc.ReleaseAsync(reservation!.Id, Cancelled)))
            .Should().ThrowAsync<OperationCanceledException>();

        (await svc.GetReservationAsync(reservation!.Id))!.Status.Should().Be(ReservationStatus.Active);
        (await svc.GetProductAsync(product.Id))!.Stock.Should().Be(3);
    }

    // ---- The token is plumbed from the controller down to the service ----

    [Fact]
    public async Task ControllerActions_PropagateTheToken()
    {
        var svc = NewService();
        var controller = new ReservationsController(svc);
        var product = await svc.CreateProductAsync("W", 5);
        var id = Guid.NewGuid();

        var calls = new Func<Task>[]
        {
            () => controller.CreateReservation(
                new CreateReservationRequest { ProductId = product.Id, Quantity = 1, TtlSeconds = 60 }, Cancelled),
            () => controller.GetReservation(id, Cancelled),
            () => controller.Confirm(id, Cancelled),
            () => controller.Release(id, Cancelled),
        };

        foreach (var call in calls)
        {
            await call.Should().ThrowAsync<OperationCanceledException>();
        }
    }

    // ---- Cancelling a WAITER while another request holds the gate ----

    [Fact]
    public async Task CancellingAWaiter_DoesNotDisturbTheHolder_AndDoesNotLeakTheGate()
    {
        var reservations = new BlockingCache<Guid, Reservation>();
        var svc = new InventoryService(new SimpleObjectCache<Guid, Product>(), reservations);
        var product = await svc.CreateProductAsync("W", 10);

        // A takes the gate and parks inside it (mid-mutation: stock already decremented).
        var holder = svc.TryReserveAsync(product.Id, 1, 60);
        await reservations.EnteredAdd.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // B queues behind A, then is cancelled while waiting.
        using var cts = new CancellationTokenSource();
        var waiter = svc.TryReserveAsync(product.Id, 1, 60, cts.Token);
        waiter.IsCompleted.Should().BeFalse("the gate is held, so B must wait");
        cts.Cancel();

        await ((Func<Task>)(() => waiter.WaitAsync(TimeSpan.FromSeconds(5)))).Should().ThrowAsync<OperationCanceledException>();
        holder.IsCompleted.Should().BeFalse("cancelling B must not affect A");

        // A is allowed to finish and still applies its whole mutation.
        reservations.Release.SetResult();
        (await holder.WaitAsync(TimeSpan.FromSeconds(5))).Result.Should().Be(ReserveResult.Success);

        // The gate is free again, and only A's unit was taken (B changed nothing).
        var next = await svc.TryReserveAsync(product.Id, 1, 60).WaitAsync(TimeSpan.FromSeconds(5));
        next.Result.Should().Be(ReserveResult.Success);
        (await svc.GetProductAsync(product.Id))!.Stock.Should().Be(8);
    }

    /// <summary>Parks the first AddAsync until released, to hold InventoryService's gate open.</summary>
    private sealed class BlockingCache<TKey, TValue> : ISimpleObjectCache<TKey, TValue>
        where TKey : struct
        where TValue : class
    {
        private readonly SimpleObjectCache<TKey, TValue> _inner = new();
        private int _first = 1;

        public TaskCompletionSource EnteredAdd { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        public async Task AddAsync(TKey key, TValue value)
        {
            if (Interlocked.Exchange(ref _first, 0) == 1)
            {
                EnteredAdd.SetResult();
                await Release.Task;
            }
            await _inner.AddAsync(key, value);
        }

        public Task DeleteAsync(TKey key) => _inner.DeleteAsync(key);
        public Task<TValue?> GetAsync(TKey key) => _inner.GetAsync(key);
        public Task<IEnumerable<TValue>> GetAllAsync() => _inner.GetAllAsync();
        public Task UpdateAsync(TKey key, TValue value) => _inner.UpdateAsync(key, value);
    }
}
