using dotnet.challenge.api.Services;

namespace dotnet.challenge.api.Background;

/// <summary>
/// Periodically sweeps Active reservations whose ExpiresAt has passed and returns
/// their quantity to the owning product's Stock.
/// </summary>
public class ReservationExpirySweeper : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(1);

    // IInventoryService is a singleton, so it can be injected directly (no scope needed).
    private readonly IInventoryService _inventory;
    private readonly ILogger<ReservationExpirySweeper> _logger;

    public ReservationExpirySweeper(IInventoryService inventory, ILogger<ReservationExpirySweeper> logger)
    {
        _inventory = inventory;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    await _inventory.SweepExpiredAsync(stoppingToken);
                }
                // An unhandled exception here would stop the whole host, so log and keep sweeping.
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogError(ex, "Expiry sweep failed");
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Normal shutdown.
        }
    }
}
