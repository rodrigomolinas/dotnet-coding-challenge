using System.ComponentModel.DataAnnotations;
using dotnet.challenge.api.Controllers;
using dotnet.challenge.api.Models;
using dotnet.challenge.api.Services;
using dotnet.challenge.data.Cache;
using dotnet.challenge.data.Entities;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;

namespace dotnet.challenge.tests;

public class ProductsControllerTests
{
    private static (ProductsController Controller, InventoryService Service) Arrange()
    {
        var svc = new InventoryService(
            new SimpleObjectCache<Guid, Product>(),
            new SimpleObjectCache<Guid, Reservation>());
        return (new ProductsController(svc), svc);
    }

    // ---- POST /api/products ----

    [Fact]
    public async Task CreateProduct_Returns201WithLocationAndTheCreatedProduct()
    {
        var (controller, _) = Arrange();

        var result = await controller.CreateProduct(new CreateProductRequest { Name = "Widget", Stock = 7 });

        var created = result.Should().BeOfType<CreatedAtActionResult>().Subject;
        created.StatusCode.Should().Be(StatusCodes.Status201Created);
        created.ActionName.Should().Be(nameof(ProductsController.GetProduct));

        var product = created.Value.Should().BeOfType<ProductResponse>().Subject;
        product.Id.Should().NotBe(Guid.Empty);
        product.Name.Should().Be("Widget");
        product.Stock.Should().Be(7);
        created.RouteValues!["id"].Should().Be(product.Id, "the Location header must point at the new product");
    }

    // ---- GET /api/products/{id} ----

    [Fact]
    public async Task GetProduct_Existing_Returns200WithTheProduct()
    {
        var (controller, svc) = Arrange();
        var existing = await svc.CreateProductAsync("Widget", 3);

        var result = await controller.GetProduct(existing.Id);

        var ok = result.Should().BeOfType<OkObjectResult>().Subject;
        ok.StatusCode.Should().Be(StatusCodes.Status200OK);
        ok.Value.Should().BeEquivalentTo(new ProductResponse(existing.Id, "Widget", 3));
    }

    [Fact]
    public async Task GetProduct_Unknown_Returns404()
    {
        var (controller, _) = Arrange();

        var result = await controller.GetProduct(Guid.NewGuid());

        result.Should().BeOfType<NotFoundResult>()
            .Which.StatusCode.Should().Be(StatusCodes.Status404NotFound);
    }

    [Fact]
    public async Task GetProduct_ReflectsStockTakenByAReservation()
    {
        var (controller, svc) = Arrange();
        var product = await svc.CreateProductAsync("Widget", 5);
        await svc.TryReserveAsync(product.Id, 2, ttlSeconds: 60);

        var result = await controller.GetProduct(product.Id);

        result.Should().BeOfType<OkObjectResult>()
            .Which.Value.Should().BeOfType<ProductResponse>()
            .Which.Stock.Should().Be(3);
    }

    // ---- Cancellation reaches the service ----

    [Fact]
    public async Task Actions_PropagateTheCancellationToken()
    {
        var (controller, svc) = Arrange();
        var existing = await svc.CreateProductAsync("Widget", 1);
        var cancelled = new CancellationToken(canceled: true);

        await ((Func<Task>)(() => controller.CreateProduct(
                new CreateProductRequest { Name = "x", Stock = 1 }, cancelled)))
            .Should().ThrowAsync<OperationCanceledException>();
        await ((Func<Task>)(() => controller.GetProduct(existing.Id, cancelled)))
            .Should().ThrowAsync<OperationCanceledException>();
    }

    // ---- Request validation. [ApiController] turns a failure here into a 400, which can't be
    // observed by calling the action directly, so the rules are checked where they are declared. ----

    private static bool IsValid(CreateProductRequest request) =>
        Validator.TryValidateObject(request, new ValidationContext(request), validationResults: null, validateAllProperties: true);

    [Theory]
    [InlineData("Widget", 0, true)]
    [InlineData("Widget", 10, true)]
    [InlineData("", 5, false)]                  // Name is required
    [InlineData("Widget", -1, false)]           // Stock must be >= 0
    public void CreateProductRequest_Validation(string name, int stock, bool expectedValid)
    {
        IsValid(new CreateProductRequest { Name = name, Stock = stock }).Should().Be(expectedValid);
    }

    [Theory]
    [InlineData(128, true)]
    [InlineData(129, false)]
    public void CreateProductRequest_NameIsLimitedTo128Characters(int length, bool expectedValid)
    {
        IsValid(new CreateProductRequest { Name = new string('a', length), Stock = 1 }).Should().Be(expectedValid);
    }
}
