using Inventory.Domain;
using Microsoft.EntityFrameworkCore;

namespace Inventory.Infrastructure;

public class InventoryDbContext(DbContextOptions<InventoryDbContext> options) : DbContext(options)
{
    public DbSet<Product> Products => Set<Product>();

    public DbSet<StockReservation> StockReservations => Set<StockReservation>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Product>(product =>
        {
            product.HasKey(p => p.Id);
            product.Property(p => p.Sku).HasMaxLength(32).IsRequired();
            product.HasIndex(p => p.Sku).IsUnique();
            product.Property(p => p.Name).HasMaxLength(200).IsRequired();
            product.Property(p => p.Category).HasMaxLength(100).IsRequired();
            product.Property(p => p.Subcategory).HasMaxLength(100).IsRequired();
            product.Property(p => p.Price).HasColumnType("decimal(18,2)");
            product.Property(p => p.RowVersion).IsRowVersion();
        });

        modelBuilder.Entity<StockReservation>(reservation =>
        {
            reservation.HasKey(r => r.Id);
            reservation.HasIndex(r => r.OrderId).IsUnique();
            reservation.Property(r => r.RowVersion).IsRowVersion();
            reservation.HasMany(r => r.Lines)
                .WithOne()
                .HasForeignKey(l => l.StockReservationId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<StockReservationLine>(line =>
        {
            line.HasKey(l => l.Id);
        });
    }
}
