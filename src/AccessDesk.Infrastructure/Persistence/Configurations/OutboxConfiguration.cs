using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using AccessDesk.Domain.Entities;

namespace AccessDesk.Infrastructure.Persistence.Configurations;

public class OutboxMessageConfiguration : IEntityTypeConfiguration<OutboxMessage>
{
    public void Configure(EntityTypeBuilder<OutboxMessage> builder)
    {
        builder.ToTable("OutboxMessages");

        builder.HasKey(m => m.Id);
        builder.Property(m => m.EventType).HasMaxLength(OutboxMessage.MaxEventTypeLength).IsRequired();
        builder.Property(m => m.Payload).IsRequired();
        builder.Property(m => m.Status).HasConversion<string>().HasMaxLength(20).IsRequired();
        builder.Property(m => m.LastError).HasMaxLength(OutboxMessage.MaxErrorLength);
        builder.Property(m => m.LockedBy).HasMaxLength(OutboxMessage.MaxProcessorIdLength);

        // The processor's claim query: pending rows whose backoff has elapsed, oldest first.
        builder.HasIndex(m => new { m.Status, m.NextAttemptAt });
        builder.HasIndex(m => m.LockedUntil);
    }
}

public class OutboxDeliveryReceiptConfiguration : IEntityTypeConfiguration<OutboxDeliveryReceipt>
{
    public void Configure(EntityTypeBuilder<OutboxDeliveryReceipt> builder)
    {
        builder.ToTable("OutboxDeliveryReceipts");

        builder.HasKey(r => r.Id);
        builder.Property(r => r.HandlerName).HasMaxLength(OutboxDeliveryReceipt.MaxHandlerNameLength).IsRequired();

        // The dedupe key. A redelivered message cannot record a second receipt for the
        // same handler, which is what keeps the side effect to exactly one.
        builder.HasIndex(r => new { r.OutboxMessageId, r.HandlerName }).IsUnique();

        builder.HasOne<OutboxMessage>()
            .WithMany()
            .HasForeignKey(r => r.OutboxMessageId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}
