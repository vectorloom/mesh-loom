using MassTransit;
using Microsoft.EntityFrameworkCore;
using Orders.Domain;
using Orders.Infrastructure.Outbox;

namespace Orders.Infrastructure;

/// <summary>
/// Owns two independent outbox mechanisms in the same database, one per transport leg the
/// OrderPlaced event actually delivers to (docs/architecture.md section 2, "one real design
/// consequence"): MassTransit's own EF Core outbox tables (InboxState/OutboxMessage/OutboxState,
/// added below) for the Service Bus leg, and the hand-rolled EventGridOutboxMessages table for
/// the Event Grid leg. Both are written in the same SaveChangesAsync call that persists the
/// Order itself -- see Orders.Api's CreateOrderCommandHandler.
/// </summary>
public class OrdersDbContext(DbContextOptions<OrdersDbContext> options) : DbContext(options)
{
    /// <summary>The longest partner client id an order (or an idempotency key) can record.</summary>
    public const int PartnerClientIdMaxLength = 200;

    public DbSet<Order> Orders => Set<Order>();

    public DbSet<EventGridOutboxMessage> EventGridOutboxMessages => Set<EventGridOutboxMessage>();

    public const string IdempotencyKeysTable = "IdempotencyKeys";

    /// <summary>Milestone 6b: POST /v1/orders' Idempotency-Key records.</summary>
    public DbSet<Idempotency.IdempotencyRecord> IdempotencyKeys => Set<Idempotency.IdempotencyRecord>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<Order>(order =>
        {
            order.HasKey(o => o.Id);
            order.Property(o => o.CustomerId).HasMaxLength(200).IsRequired();
            order.Property(o => o.TotalAmount).HasColumnType("decimal(18,2)");
            // Nullable: orders placed before Milestone 3a have none of these. Lengths match
            // CreateOrderCommandValidator's limits.
            order.Property(o => o.PaymentMethodToken).HasMaxLength(64);
            order.Property(o => o.RecipientName).HasMaxLength(200);
            order.Property(o => o.ShippingAddress).HasMaxLength(500);
            // Milestone 5: nullable, set as the order ships or ends Failed/Compensated.
            order.Property(o => o.TrackingNumber).HasMaxLength(64);
            order.Property(o => o.StatusReasonCode).HasMaxLength(64);
            // Milestone 6b: the creating partner client; null for older orders.
            order.Property(o => o.CreatedByClientId).HasMaxLength(PartnerClientIdMaxLength);
            order.Property(o => o.RowVersion).IsRowVersion();
            // The fraud check's "first order?" lookup and GET /v1/orders?customerId= (newest first).
            order.HasIndex(o => new { o.CustomerId, o.CreatedAt });
            order.HasMany(o => o.Lines)
                .WithOne()
                .HasForeignKey(l => l.OrderId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<OrderLineItem>(line =>
        {
            line.HasKey(l => l.Id);
            line.Property(l => l.UnitPrice).HasColumnType("decimal(18,2)");
        });

        modelBuilder.Entity<EventGridOutboxMessage>(message =>
        {
            message.HasKey(m => m.EventId);
            message.Property(m => m.EventType).HasMaxLength(200).IsRequired();
            message.Property(m => m.Subject).HasMaxLength(200);
            // "00-<32 hex>-<16 hex>-<2 hex>" is 55 characters; room for a future version.
            message.Property(m => m.TraceParent).HasMaxLength(128);
            message.Property(m => m.PayloadJson).IsRequired();
            message.HasIndex(m => m.DispatchedAtUtc);
        });

        modelBuilder.Entity<Idempotency.IdempotencyRecord>(record =>
        {
            record.ToTable(IdempotencyKeysTable);
            // Keys are per client; the primary key is the unique constraint that picks one winner
            // when duplicate requests race.
            record.HasKey(k => new { k.ClientId, k.Key });
            record.Property(k => k.ClientId).HasMaxLength(PartnerClientIdMaxLength);
            // Binary collation: a key is an opaque, case-sensitive value ("abc" and "ABC" are two
            // keys), whatever the database's default (case-insensitive) collation is.
            record.Property(k => k.Key).HasMaxLength(Idempotency.IdempotencyRecord.MaxKeyLength).UseCollation("Latin1_General_100_BIN2");
            record.Property(k => k.RequestHash).HasMaxLength(64).IsFixedLength().IsUnicode(false);
            record.Property(k => k.ResponseBody).IsRequired();
            // For the cleanup sweep.
            record.HasIndex(k => k.ExpiresAtUtc);
        });

        modelBuilder.AddInboxStateEntity();
        modelBuilder.AddOutboxMessageEntity();
        modelBuilder.AddOutboxStateEntity();
    }
}
