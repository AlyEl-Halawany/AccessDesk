using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using AccessDesk.Domain.Entities;

namespace AccessDesk.Infrastructure.Persistence.Configurations;

public class SodConflictConfiguration : IEntityTypeConfiguration<SodConflict>
{
    public void Configure(EntityTypeBuilder<SodConflict> builder)
    {
        builder.ToTable("SodConflicts");

        builder.Property(s => s.Description).HasMaxLength(500).IsRequired();
        builder.Property(s => s.FirstLevel).HasConversion<string>().HasMaxLength(20);
        builder.Property(s => s.SecondLevel).HasConversion<string>().HasMaxLength(20);

        builder.HasOne(s => s.FirstApplication)
            .WithMany(a => a.SodConflictsAsFirst)
            .HasForeignKey(s => s.FirstApplicationId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasOne(s => s.SecondApplication)
            .WithMany(a => a.SodConflictsAsSecond)
            .HasForeignKey(s => s.SecondApplicationId)
            .OnDelete(DeleteBehavior.Restrict);
    }
}

public class NotificationConfiguration : IEntityTypeConfiguration<Notification>
{
    public void Configure(EntityTypeBuilder<Notification> builder)
    {
        builder.ToTable("Notifications");

        builder.Property(n => n.Message).HasMaxLength(1000).IsRequired();
        builder.Property(n => n.Link).HasMaxLength(500);
        builder.Property(n => n.Type).HasConversion<string>().HasMaxLength(50);

        builder.HasOne(n => n.Recipient)
            .WithMany(u => u.Notifications)
            .HasForeignKey(n => n.RecipientId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasIndex(n => new { n.RecipientId, n.IsRead });
    }
}

public class AccessReviewConfiguration : IEntityTypeConfiguration<AccessReview>
{
    public void Configure(EntityTypeBuilder<AccessReview> builder)
    {
        builder.ToTable("AccessReviews");

        builder.Property(r => r.Name).HasMaxLength(200).IsRequired();
        builder.Property(r => r.Scope).HasConversion<string>().HasMaxLength(30).IsRequired();
        builder.Property(r => r.ClosureReason).HasMaxLength(40);
        builder.Ignore(r => r.IsCompleted);
        builder.Ignore(r => r.IsOverdue);
        builder.Ignore(r => r.AcceptsDecisions);

        builder.HasOne(r => r.InitiatedBy)
            .WithMany()
            .HasForeignKey(r => r.InitiatedById)
            .OnDelete(DeleteBehavior.Restrict);
    }
}

public class AccessReviewItemConfiguration : IEntityTypeConfiguration<AccessReviewItem>
{
    public void Configure(EntityTypeBuilder<AccessReviewItem> builder)
    {
        builder.ToTable("AccessReviewItems");

        builder.Property(i => i.ReviewNote).HasMaxLength(1000);
        builder.Property(i => i.Decision).HasConversion<string>().HasMaxLength(20);

        builder.HasOne(i => i.AccessReview)
            .WithMany(r => r.Items)
            .HasForeignKey(i => i.AccessReviewId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasOne(i => i.AccessRequest)
            .WithMany()
            .HasForeignKey(i => i.AccessRequestId)
            .OnDelete(DeleteBehavior.Restrict);

        builder.HasOne(i => i.Reviewer)
            .WithMany()
            .HasForeignKey(i => i.ReviewerId)
            .OnDelete(DeleteBehavior.Restrict);
    }
}

public class RefreshTokenConfiguration : IEntityTypeConfiguration<RefreshToken>
{
    public void Configure(EntityTypeBuilder<RefreshToken> builder)
    {
        builder.ToTable("RefreshTokens");

        builder.Property(t => t.TokenHash).HasColumnType("char(64)").IsRequired();
        builder.Property(t => t.ReplacedByTokenHash).HasColumnType("char(64)");
        builder.Property(t => t.RevokedReason).HasMaxLength(64);

        // Rotation is a conditional update on Version: the instance that loses the race gets a
        // concurrency failure instead of writing a second successor into the same family.
        builder.Property(t => t.Version).IsConcurrencyToken();

        builder.Ignore(t => t.IsExpired);
        builder.Ignore(t => t.IsRevoked);
        builder.Ignore(t => t.IsActive);
        builder.Ignore(t => t.WasRotated);

        // The session owns the token family: a token cannot outlive the session that names it,
        // so removing the session removes its tokens. This is the only cascading path into
        // RefreshTokens.
        builder.HasOne<UserSession>()
            .WithMany()
            .HasForeignKey(t => t.SessionId)
            .OnDelete(DeleteBehavior.Cascade);

        builder.HasIndex(t => t.SessionId);

        // UserId is a denormalised copy of the session's user, kept so a token can be found and
        // revoked per user without joining through the session. It is a reference, not an
        // ownership edge: the delete path from AspNetUsers to RefreshTokens runs through
        // UserSessions, and a second cascading path here is exactly what SQL Server refuses when
        // it creates the schema ("may cause cycles or multiple cascade paths", error 1785).
        // Restoring Cascade on this relationship makes every fresh database unbuildable;
        // SqlServerMigrationCascadePathTests fails on the generated DDL before a server sees it.
        builder.HasOne(t => t.User)
            .WithMany()
            .HasForeignKey(t => t.UserId)
            .OnDelete(DeleteBehavior.NoAction);

        builder.HasIndex(t => t.TokenHash).IsUnique();
    }
}

public class UserSessionConfiguration : IEntityTypeConfiguration<UserSession>
{
    public void Configure(EntityTypeBuilder<UserSession> builder)
    {
        builder.ToTable("UserSessions");

        builder.HasKey(s => s.Id);
        builder.Property(s => s.Id).ValueGeneratedNever();
        builder.Property(s => s.DeviceLabel).HasMaxLength(200);
        builder.Property(s => s.UserAgent).HasMaxLength(512);
        builder.Property(s => s.IpAddress).HasMaxLength(64);
        builder.Property(s => s.LastIpAddress).HasMaxLength(64);
        builder.Property(s => s.RevokedReason).HasMaxLength(64);

        builder.Ignore(s => s.IsActive);

        builder.HasOne(s => s.User)
            .WithMany()
            .HasForeignKey(s => s.UserId)
            .OnDelete(DeleteBehavior.Cascade);

        // The session list is always read per user, newest first.
        builder.HasIndex(s => new { s.UserId, s.RevokedAt });
    }
}
