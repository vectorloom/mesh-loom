using Inventory.Domain;

namespace Inventory.Domain.Tests;

/// <summary>
/// ReservationStatus is persisted as its underlying int (no HasConversion&lt;string&gt; is
/// configured), so accidentally reordering these values would silently corrupt the meaning
/// of every already-stored StockReservation row. Pin the ordinals down explicitly.
/// </summary>
public class ReservationStatusTests
{
    [Theory]
    [InlineData(ReservationStatus.Reserved, 0)]
    [InlineData(ReservationStatus.Released, 1)]
    [InlineData(ReservationStatus.InsufficientStock, 2)]
    public void Ordinals_AreStable(ReservationStatus status, int expected)
    {
        Assert.Equal(expected, (int)status);
    }
}
