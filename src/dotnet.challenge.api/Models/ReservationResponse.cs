using dotnet.challenge.data.Entities;

namespace dotnet.challenge.api.Models;

/// <summary>Immutable snapshot of a reservation, safe to serialise while the entity keeps changing.</summary>
public sealed record ReservationResponse(
    Guid Id,
    Guid ProductId,
    int Quantity,
    DateTime CreatedAt,
    DateTime ExpiresAt,
    ReservationStatus Status)
{
    public static ReservationResponse From(Reservation r) =>
        new(r.Id, r.ProductId, r.Quantity, r.CreatedAt, r.ExpiresAt, r.Status);
}
