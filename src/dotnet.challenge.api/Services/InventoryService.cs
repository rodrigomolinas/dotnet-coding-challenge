using dotnet.challenge.api.Models;
using dotnet.challenge.data.Cache;
using dotnet.challenge.data.Entities;

namespace dotnet.challenge.api.Services;

public class InventoryService : IInventoryService
{
    private readonly ISimpleObjectCache<Guid, Product> _products;
    private readonly ISimpleObjectCache<Guid, Reservation> _reservations;
    private readonly TimeProvider _time;

    // ponytail: one global gate serialises every stock/status mutation (also used by
    // confirm/release/sweep). Ceiling: no parallelism across products; upgrade to
    // per-product locks, or a conditional-update store, if throughput matters.
    private readonly SemaphoreSlim _gate = new(1, 1);

    public InventoryService(
        ISimpleObjectCache<Guid, Product> products,
        ISimpleObjectCache<Guid, Reservation> reservations,
        TimeProvider? time = null)
    {
        _products = products;
        _reservations = reservations;
        _time = time ?? TimeProvider.System;
    }

    public async Task<ProductResponse> CreateProductAsync(string name, int stock, CancellationToken ct = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(stock);
        ct.ThrowIfCancellationRequested();
        var product = new Product
        {
            Id = Guid.NewGuid(),
            Name = name,
            Stock = stock
        };
        var response = ProductResponse.From(product); // before publishing: nobody else holds it yet
        await _products.AddAsync(product.Id, product);
        return response;
    }

    // Gate rules: every method below takes the gate exactly once, at its entry point, and
    // holds it via `using` until it returns. SemaphoreSlim is not reentrant, so the private
    // *Locked helpers never take the gate themselves; they assume the caller holds it.
    //
    // Cancellation rules: the token is honoured only while WAITING for the gate, i.e. before
    // anything has been mutated. Once the gate is held a method runs to completion, so a
    // cancelled request can never leave state half-applied (e.g. stock taken, no reservation).
    // The sweep may additionally stop between reservations, since each settle is atomic.
    public async Task<ProductResponse?> GetProductAsync(Guid id, CancellationToken ct = default)
    {
        using var _ = await AcquireAsync(ct);
        // ponytail: settling scans every reservation, O(n) per call. Index due reservations
        // by expiry (e.g. a PriorityQueue) if reservation counts get large.
        await SettleAllDueLockedAsync();
        var product = await _products.GetAsync(id);
        return product is null ? null : ProductResponse.From(product);
    }

    public async Task<(ReserveResult Result, ReservationResponse? Reservation)> TryReserveAsync(
        Guid productId, int quantity, int ttlSeconds, CancellationToken ct = default)
    {
        // Guarded here, not only by the request DTO: a non-positive quantity would add stock,
        // and a non-positive TTL would create a reservation that is already expired.
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(quantity);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(ttlSeconds);

        // Read-check-decrement-insert must be atomic, otherwise concurrent callers
        // pass the stock check together and oversell.
        using var _ = await AcquireAsync(ct);

        // Return lapsed-but-unswept stock first, so we never reject a reservation the
        // sweeper simply hasn't gotten to yet.
        await SettleAllDueLockedAsync();

        var product = await _products.GetAsync(productId);
        if (product is null)
        {
            return (ReserveResult.ProductNotFound, null);
        }

        if (product.Stock < quantity)
        {
            return (ReserveResult.InsufficientStock, null);
        }

        product.Stock -= quantity;
        await _products.UpdateAsync(productId, product);

        var now = _time.GetUtcNow().UtcDateTime;
        var reservation = new Reservation
        {
            Id = Guid.NewGuid(),
            ProductId = productId,
            Quantity = quantity,
            CreatedAt = now,
            ExpiresAt = now.AddSeconds(ttlSeconds),
            Status = ReservationStatus.Active
        };
        await _reservations.AddAsync(reservation.Id, reservation);

        return (ReserveResult.Success, ReservationResponse.From(reservation));
    }

    public async Task<ReservationResponse?> GetReservationAsync(Guid id, CancellationToken ct = default)
    {
        using var _ = await AcquireAsync(ct);
        var reservation = await _reservations.GetAsync(id);
        if (reservation is null)
        {
            return null;
        }

        await SettleLockedAsync(reservation);
        return ReservationResponse.From(reservation);
    }

    public async Task<ConfirmResult> ConfirmAsync(Guid reservationId, CancellationToken ct = default)
    {
        using var _ = await AcquireAsync(ct);

        var reservation = await _reservations.GetAsync(reservationId);
        if (reservation is null)
        {
            return ConfirmResult.NotFound;
        }

        // A lapsed Active reservation is Expired, even if the sweeper hasn't run yet.
        await SettleLockedAsync(reservation);

        switch (reservation.Status)
        {
            case ReservationStatus.Confirmed:
                return ConfirmResult.AlreadyConfirmed;
            case ReservationStatus.Active:
                reservation.Status = ReservationStatus.Confirmed;
                await _reservations.UpdateAsync(reservation.Id, reservation);
                return ConfirmResult.Success;
            default: // Released, Expired
                return ConfirmResult.IllegalState;
        }
    }

    public async Task<ReleaseResult> ReleaseAsync(Guid reservationId, CancellationToken ct = default)
    {
        using var _ = await AcquireAsync(ct);

        var reservation = await _reservations.GetAsync(reservationId);
        if (reservation is null)
        {
            return ReleaseResult.NotFound;
        }

        // Settling first means a lapsed reservation is released as Expired (stock returned
        // exactly once, by settle) rather than a second time below.
        await SettleLockedAsync(reservation);

        if (reservation.Status is ReservationStatus.Released or ReservationStatus.Expired)
        {
            return ReleaseResult.AlreadyReleased;
        }

        // Active or Confirmed.
        reservation.Status = ReservationStatus.Released;
        await _reservations.UpdateAsync(reservation.Id, reservation);
        await RestoreStockLockedAsync(reservation);
        return ReleaseResult.Success;
    }

    public async Task SweepExpiredAsync(CancellationToken ct = default)
    {
        using var _ = await AcquireAsync(ct);
        await SettleAllDueLockedAsync(ct);
    }

    private async Task<IDisposable> AcquireAsync(CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        return new GateReleaser(_gate);
    }

    private sealed class GateReleaser : IDisposable
    {
        private SemaphoreSlim? _gate;

        public GateReleaser(SemaphoreSlim gate) => _gate = gate;

        // Interlocked so a double Dispose can never release the gate twice.
        public void Dispose() => Interlocked.Exchange(ref _gate, null)?.Release();
    }

    /// <summary>
    /// Moves an Active reservation whose expiry has passed to Expired and returns its stock.
    /// No-op for any other state, which makes sweep, release and confirm safe to interleave:
    /// stock is returned by whichever one gets there first, and only once. Caller holds the gate.
    /// </summary>
    private async Task SettleLockedAsync(Reservation reservation)
    {
        if (reservation.Status == ReservationStatus.Active && IsExpired(reservation))
        {
            reservation.Status = ReservationStatus.Expired;
            await _reservations.UpdateAsync(reservation.Id, reservation);
            await RestoreStockLockedAsync(reservation);
        }
    }

    private async Task SettleAllDueLockedAsync(CancellationToken ct = default)
    {
        // The snapshot is consistent because every mutation happens under the gate we hold.
        foreach (var reservation in await _reservations.GetAllAsync())
        {
            ct.ThrowIfCancellationRequested();
            await SettleLockedAsync(reservation);
        }
    }

    private async Task RestoreStockLockedAsync(Reservation reservation)
    {
        var product = await _products.GetAsync(reservation.ProductId);
        if (product is not null)
        {
            product.Stock += reservation.Quantity;
            await _products.UpdateAsync(product.Id, product);
        }
    }

    // Both sides are UTC: ExpiresAt is stamped from the same clock.
    private bool IsExpired(Reservation reservation)
        => reservation.ExpiresAt < _time.GetUtcNow().UtcDateTime;
}
