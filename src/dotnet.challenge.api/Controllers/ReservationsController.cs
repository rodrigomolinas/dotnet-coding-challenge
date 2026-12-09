using dotnet.challenge.api.Models;
using dotnet.challenge.api.Services;
using Microsoft.AspNetCore.Mvc;

namespace dotnet.challenge.api.Controllers;

[ApiController]
[Route("api/reservations")]
[Produces("application/json")]
public class ReservationsController : ControllerBase
{
    private readonly IInventoryService _inventory;

    public ReservationsController(IInventoryService inventory)
    {
        _inventory = inventory;
    }

    [HttpPost]
    public async Task<IActionResult> CreateReservation([FromBody] CreateReservationRequest request, CancellationToken ct = default)
    {
        // [Required] is a no-op on a non-nullable Guid: an omitted productId arrives as Guid.Empty.
        if (request.ProductId == Guid.Empty)
        {
            ModelState.AddModelError(nameof(request.ProductId), "The ProductId field is required.");
            return ValidationProblem(ModelState);
        }

        var (result, reservation) = await _inventory.TryReserveAsync(
            request.ProductId, request.Quantity, request.TtlSeconds, ct);

        switch (result)
        {
            case ReserveResult.Success:
                return CreatedAtAction(nameof(GetReservation), new { id = reservation!.Id }, reservation);

            case ReserveResult.ProductNotFound:
                return Problem(statusCode: StatusCodes.Status404NotFound, detail: "Product not found.");

            case ReserveResult.InsufficientStock:
                return Problem(statusCode: StatusCodes.Status409Conflict, detail: "Insufficient stock.");

            default:
                return StatusCode(StatusCodes.Status500InternalServerError);
        }
    }

    [HttpGet("{id:guid}")]
    public async Task<IActionResult> GetReservation(Guid id, CancellationToken ct = default)
    {
        var reservation = await _inventory.GetReservationAsync(id, ct);
        if (reservation is null)
        {
            return NotFound();
        }
        return Ok(reservation);
    }

    [HttpPost("{id:guid}/confirm")]
    public async Task<IActionResult> Confirm(Guid id, CancellationToken ct = default)
    {
        var result = await _inventory.ConfirmAsync(id, ct);
        return result switch
        {
            ConfirmResult.Success => Ok(),
            ConfirmResult.AlreadyConfirmed => Ok(),
            ConfirmResult.NotFound => NotFound(),
            ConfirmResult.IllegalState => Problem(
                statusCode: StatusCodes.Status409Conflict, detail: "Reservation is not in a confirmable state."),
            _ => StatusCode(StatusCodes.Status500InternalServerError)
        };
    }

    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> Release(Guid id, CancellationToken ct = default)
    {
        var result = await _inventory.ReleaseAsync(id, ct);
        return result switch
        {
            ReleaseResult.Success => NoContent(),
            ReleaseResult.AlreadyReleased => NoContent(),
            ReleaseResult.NotFound => NotFound(),
            _ => StatusCode(StatusCodes.Status500InternalServerError)
        };
    }
}
