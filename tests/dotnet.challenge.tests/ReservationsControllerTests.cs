using dotnet.challenge.api.Controllers;
using dotnet.challenge.api.Models;
using dotnet.challenge.api.Services;
using dotnet.challenge.data.Cache;
using dotnet.challenge.data.Entities;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.DependencyInjection;

namespace dotnet.challenge.tests;

public class ReservationsControllerTests
{
    private static async Task<(ReservationsController Controller, Guid ProductId)> ArrangeAsync(int stock)
    {
        var svc = new InventoryService(
            new SimpleObjectCache<Guid, Product>(),
            new SimpleObjectCache<Guid, Reservation>());
        var product = await svc.CreateProductAsync("Widget", stock);
        // Real MVC services, so ValidationProblem() uses the app's ProblemDetailsFactory.
        var services = new ServiceCollection().AddControllers().Services.BuildServiceProvider();
        var controller = new ReservationsController(svc)
        {
            ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { RequestServices = services } }
        };
        return (controller, product.Id);
    }

    [Fact]
    public async Task CreateReservation_InsufficientStock_Returns409()
    {
        var (controller, productId) = await ArrangeAsync(stock: 1);

        var result = await controller.CreateReservation(
            new CreateReservationRequest { ProductId = productId, Quantity = 5, TtlSeconds = 60 });

        AssertProblem(result, StatusCodes.Status409Conflict);
    }

    [Fact]
    public async Task CreateReservation_UnknownProduct_Returns404ProblemDetails()
    {
        var (controller, _) = await ArrangeAsync(stock: 5);

        var result = await controller.CreateReservation(
            new CreateReservationRequest { ProductId = Guid.NewGuid(), Quantity = 1, TtlSeconds = 60 });

        AssertProblem(result, StatusCodes.Status404NotFound);
    }

    [Fact]
    public async Task Confirm_ReleasedReservation_Returns409ProblemDetails()
    {
        var (controller, productId) = await ArrangeAsync(stock: 5);
        var created = (CreatedAtActionResult)await controller.CreateReservation(
            new CreateReservationRequest { ProductId = productId, Quantity = 1, TtlSeconds = 60 });
        var id = ((ReservationResponse)created.Value!).Id;
        await controller.Release(id);

        AssertProblem(await controller.Confirm(id), StatusCodes.Status409Conflict);
    }

    // Every error body is ProblemDetails, the same shape the framework uses for its own 400s and 404s.
    private static void AssertProblem(IActionResult result, int status)
    {
        var objectResult = result.Should().BeAssignableTo<ObjectResult>().Subject;
        objectResult.StatusCode.Should().Be(status);
        objectResult.Value.Should().BeAssignableTo<ProblemDetails>()
            .Which.Status.Should().Be(status);
    }

    [Fact]
    public async Task CreateReservation_MissingProductId_Returns400()
    {
        var (controller, _) = await ArrangeAsync(stock: 5);

        // An omitted productId deserialises to Guid.Empty.
        var result = await controller.CreateReservation(
            new CreateReservationRequest { Quantity = 1, TtlSeconds = 60 });

        // Same ValidationProblemDetails shape as every framework-generated 400.
        var problem = result.Should().BeAssignableTo<ObjectResult>()
            .Which.Value.Should().BeOfType<ValidationProblemDetails>().Subject;
        problem.Status.Should().Be(StatusCodes.Status400BadRequest);
        problem.Errors.Should().ContainKey(nameof(CreateReservationRequest.ProductId));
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
