using dotnet.challenge.api.Controllers;
using dotnet.challenge.api.Models;
using dotnet.challenge.api.Services;
using dotnet.challenge.data.Cache;
using dotnet.challenge.data.Entities;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace dotnet.challenge.tests;

public class ReservationsControllerTests
{
    private static async Task<(ReservationsController Controller, Guid ProductId)> ArrangeAsync(int stock)
    {
        var svc = new InventoryService(
            new SimpleObjectCache<Guid, Product>(),
            new SimpleObjectCache<Guid, Reservation>());
        var product = await svc.CreateProductAsync("Widget", stock);
        return (new ReservationsController(svc), product.Id);
    }

    [Fact]
    public async Task CreateReservation_InsufficientStock_Returns409()
    {
        var (controller, productId) = await ArrangeAsync(stock: 1);

        var result = await controller.CreateReservation(
            new CreateReservationRequest { ProductId = productId, Quantity = 5, TtlSeconds = 60 });

        result.Should().BeOfType<ConflictObjectResult>()
            .Which.StatusCode.Should().Be(StatusCodes.Status409Conflict);
    }

    [Fact]
    public async Task CreateReservation_MissingProductId_Returns400()
    {
        var (controller, _) = await ArrangeAsync(stock: 5);

        // An omitted productId deserialises to Guid.Empty.
        var result = await controller.CreateReservation(
            new CreateReservationRequest { Quantity = 1, TtlSeconds = 60 });

        result.Should().BeOfType<BadRequestObjectResult>()
            .Which.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
    }

    [Fact]
    public async Task CreateReservation_Success_Returns201()
    {
        var (controller, productId) = await ArrangeAsync(stock: 5);

        var result = await controller.CreateReservation(
            new CreateReservationRequest { ProductId = productId, Quantity = 2, TtlSeconds = 60 });

        result.Should().BeOfType<CreatedAtActionResult>()
            .Which.StatusCode.Should().Be(StatusCodes.Status201Created);
    }
}
