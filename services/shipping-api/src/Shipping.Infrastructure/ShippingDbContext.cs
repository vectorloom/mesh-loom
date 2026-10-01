using Microsoft.EntityFrameworkCore;
using Shipping.Domain;

namespace Shipping.Infrastructure;

public class ShippingDbContext(DbContextOptions<ShippingDbContext> options) : DbContext(options)
{
    public DbSet<Shipment> Shipments => Set<Shipment>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Shipment>(shipment =>
        {
            shipment.HasKey(s => s.Id);
            shipment.HasIndex(s => s.OrderId).IsUnique();
            shipment.Property(s => s.RecipientName).HasMaxLength(200).IsRequired();
            shipment.Property(s => s.Address).HasMaxLength(500).IsRequired();
            shipment.Property(s => s.TrackingNumber).HasMaxLength(Shipment.TrackingNumberMaxLength);
            shipment.Property(s => s.RowVersion).IsRowVersion();
        });
    }
}
