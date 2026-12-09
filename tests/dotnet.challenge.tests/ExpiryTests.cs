using dotnet.challenge.api.Services;
using dotnet.challenge.data.Entities;

namespace dotnet.challenge.tests;

public class ExpiryTests
{
    // ExpiresAt is UTC, so IsExpired must compare against UtcNow. Against local time,
    // one of these two fails on any server whose timezone is not UTC.
    [Theory]
    [InlineData(-1, true)]
    [InlineData(60, false)]
    public void IsExpired_ComparesAgainstUtc(int secondsFromNow, bool expected)
    {
        var reservation = new Reservation { ExpiresAt = DateTime.UtcNow.AddSeconds(secondsFromNow) };

        InventoryService.IsExpired(reservation).Should().Be(expected);
    }
}
