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
        // The status is the concurrency token. Every state transition is conditional on the
        // status the caller read, so a replay (or a processor finishing a row) that races
        // another writer loses the update instead of overwriting it.
        builder.Property(m => m.Status)
            .HasConversion<string>()
            .HasMaxLength(20)
            .IsRequired()
            .IsConcurrencyToken();
        builder.Property(m => m.LastError).HasMaxLength(OutboxMessage.MaxErrorLength);
        builder.Property(m => m.LockedBy).HasMaxLength(OutboxMessage.MaxProcessorIdLength);
        builder.Property(m => m.CorrelationId).HasMaxLength(OutboxMessage.MaxCorrelationIdLength);
        builder.Property(m => m.TraceParent).HasMaxLength(OutboxMessage.MaxTraceParentLength);

        // An incident starts from one correlation id and walks forward, so the processor's
        // "what did this request leave behind" query has to be cheap.
        builder.HasIndex(m => m.CorrelationId);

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
