using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using AccessDesk.Domain.Entities;

namespace AccessDesk.Infrastructure.Persistence.Configurations;

public class ProvisioningTargetConfiguration : IEntityTypeConfiguration<ProvisioningTarget>
{
    public void Configure(EntityTypeBuilder<ProvisioningTarget> builder)
    {
        builder.ToTable("ProvisioningTargets");

        builder.Property(t => t.Name).HasMaxLength(ProvisioningTarget.MaxNameLength).IsRequired();
        builder.Property(t => t.BaseUrl).HasMaxLength(ProvisioningTarget.MaxBaseUrlLength).IsRequired();
        builder.Property(t => t.CredentialReference).HasMaxLength(200);
        builder.Property(t => t.GroupDisplayName).HasMaxLength(ProvisioningTarget.MaxGroupNameLength).IsRequired();

        // An application is retired by soft delete, never by removing the row, so this is a
        // reference and not an ownership edge.
        builder.HasOne(t => t.Application)
            .WithMany()
            .HasForeignKey(t => t.ApplicationId)
            .OnDelete(DeleteBehavior.Restrict);

        // One target per application: two connections to the same application would provision the
        // same person twice and reconcile against two different truths.
        builder.HasIndex(t => t.ApplicationId).IsUnique();
    }
}

public class ProvisionedIdentityConfiguration : IEntityTypeConfiguration<ProvisionedIdentity>
{
    public void Configure(EntityTypeBuilder<ProvisionedIdentity> builder)
    {
        builder.ToTable("ProvisionedIdentities");

        builder.Property(l => l.ExternalId).HasMaxLength(ProvisionedIdentity.MaxExternalIdLength);
        builder.Property(l => l.UserName).HasMaxLength(ProvisionedIdentity.MaxUserNameLength).IsRequired();
        builder.Property(l => l.ObservedGroups).HasMaxLength(ProvisionedIdentity.MaxObservedGroupsLength).IsRequired();
        builder.Property(l => l.LastOperationKey).HasMaxLength(ProvisionedIdentity.MaxOperationKeyLength);
        builder.Property(l => l.LastOperation).HasConversion<string>().HasMaxLength(30);
        builder.Property(l => l.LastError).HasMaxLength(ProvisionedIdentity.MaxErrorLength);

        // One link per person per target. This is the row the idempotency key lives on, so a
        // duplicate would let the same operation apply twice.
        builder.HasIndex(l => new { l.UserId, l.ProvisioningTargetId }).IsUnique();

        // Deleting a person or a target removes the links that described them; neither row is
        // deleted in the product, so this is the graph a hard delete would need.
        builder.HasOne(l => l.User)
            .WithMany()
            .HasForeignKey(l => l.UserId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasOne(l => l.ProvisioningTarget)
            .WithMany()
            .HasForeignKey(l => l.ProvisioningTargetId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}
