using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using AccessDesk.Domain.Entities;

namespace AccessDesk.Infrastructure.Persistence.Configurations;

public class ApplicationUserConfiguration : IEntityTypeConfiguration<ApplicationUser>
{
    public void Configure(EntityTypeBuilder<ApplicationUser> builder)
    {
        builder.Property(u => u.FirstName).HasMaxLength(100).IsRequired();
        builder.Property(u => u.LastName).HasMaxLength(100).IsRequired();
        builder.Property(u => u.ExternalProvider).HasMaxLength(64);
        builder.Property(u => u.ExternalSubject).HasMaxLength(256);
        builder.Property(u => u.TrustBoundary).HasConversion<string>().HasMaxLength(20).IsRequired();

        // One external subject maps to one local account. Filtered so the many local-only
        // accounts (both columns null) do not collide.
        builder.HasIndex(u => new { u.ExternalProvider, u.ExternalSubject })
            .IsUnique()
            .HasFilter("[ExternalProvider] IS NOT NULL AND [ExternalSubject] IS NOT NULL");

        // Self-referencing relationship: each user can have a manager (who is also a user)
        builder.HasOne(u => u.Manager)
            .WithMany(u => u.DirectReports)
            .HasForeignKey(u => u.ManagerId)
            .OnDelete(DeleteBehavior.Restrict); // Don't cascade delete if a manager is removed
    }
}
