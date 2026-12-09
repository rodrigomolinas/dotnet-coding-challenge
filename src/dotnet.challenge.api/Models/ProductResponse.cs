using dotnet.challenge.data.Entities;

namespace dotnet.challenge.api.Models;

/// <summary>Immutable snapshot of a product, safe to serialise while the entity keeps changing.</summary>
public sealed record ProductResponse(Guid Id, string Name, int Stock)
{
    public static ProductResponse From(Product product) => new(product.Id, product.Name, product.Stock);
}
