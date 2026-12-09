using dotnet.challenge.api.Models;

namespace dotnet.challenge.api.Services;

public enum ReserveResult
{
    Success,
    ProductNotFound,
    InsufficientStock
}

public enum ConfirmResult
{
    Success,
    NotFound,
    AlreadyConfirmed,
    IllegalState
}

public enum ReleaseResult
{
    Success,
    NotFound,
    AlreadyReleased
}

public interface IInventoryService
{
    Task<ProductResponse> CreateProductAsync(string name, int stock, CancellationToken ct = default);

    Task<ProductResponse?> GetProductAsync(Guid id, CancellationToken ct = default);

    Task<(ReserveResult Result, ReservationResponse? Reservation)> TryReserveAsync(Guid productId, int quantity, int ttlSeconds, CancellationToken ct = default);

    Task<ReservationResponse?> GetReservationAsync(Guid id, CancellationToken ct = default);

    Task<ConfirmResult> ConfirmAsync(Guid reservationId, CancellationToken ct = default);

    Task<ReleaseResult> ReleaseAsync(Guid reservationId, CancellationToken ct = default);

    Task SweepExpiredAsync(CancellationToken ct = default);
}
