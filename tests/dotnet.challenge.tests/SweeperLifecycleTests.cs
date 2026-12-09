using dotnet.challenge.api.Background;
using dotnet.challenge.api.Services;
using dotnet.challenge.data.Entities;
using Microsoft.Extensions.Logging.Abstractions;

namespace dotnet.challenge.tests;

public class SweeperLifecycleTests
{
    [Fact]
    public async Task StopAsync_CancelsInFlightSweepAndEndsTheLoop()
    {
        var inventory = new BlockingSweepInventory();
        var sweeper = new ReservationExpirySweeper(inventory, NullLogger<ReservationExpirySweeper>.Instance);

        await sweeper.StartAsync(CancellationToken.None);
        await inventory.SweepStarted.Task.WaitAsync(TimeSpan.FromSeconds(5));

        await sweeper.StopAsync(CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(5));

        inventory.SweepWasCancelled.Should().BeTrue("the shutdown token must reach the in-flight sweep");
        sweeper.ExecuteTask!.IsCompleted.Should().BeTrue("the loop must exit on shutdown");
    }

    /// <summary>Sweep blocks until its token is cancelled; every other member is unused.</summary>
    private sealed class BlockingSweepInventory : IInventoryService
    {
        public TaskCompletionSource SweepStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public bool SweepWasCancelled { get; private set; }

        public async Task SweepExpiredAsync(CancellationToken ct = default)
        {
            SweepStarted.TrySetResult();
            try
            {
                await Task.Delay(Timeout.Infinite, ct);
            }
            catch (OperationCanceledException)
            {
                SweepWasCancelled = true;
                throw;
            }
        }

        public Task<Product> CreateProductAsync(string name, int stock) => throw new NotSupportedException();
        public Task<Product?> GetProductAsync(Guid id) => throw new NotSupportedException();
        public Task<(ReserveResult Result, Reservation? Reservation)> TryReserveAsync(Guid productId, int quantity, int ttlSeconds) => throw new NotSupportedException();
        public Task<Reservation?> GetReservationAsync(Guid id) => throw new NotSupportedException();
        public Task<ConfirmResult> ConfirmAsync(Guid reservationId) => throw new NotSupportedException();
        public Task<ReleaseResult> ReleaseAsync(Guid reservationId) => throw new NotSupportedException();
    }
}
