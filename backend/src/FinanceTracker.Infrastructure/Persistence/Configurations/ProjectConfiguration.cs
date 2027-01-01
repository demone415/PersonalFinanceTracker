using FinanceTracker.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace FinanceTracker.Infrastructure.Persistence.Configurations;

internal sealed class ProjectConfiguration : IEntityTypeConfiguration<Project>
{
    public void Configure(EntityTypeBuilder<Project> builder)
    {
        builder.ToTable("projects");
        builder.HasKey(p => p.Id);
        builder.Property(p => p.Id).ValueGeneratedNever();
        builder.Property(p => p.Name).IsRequired().HasMaxLength(150);
        builder.Property(p => p.Description).HasMaxLength(1000);
        builder.Property(p => p.Color).HasMaxLength(7);
        builder.Property(p => p.Icon).HasMaxLength(64);
        builder.Property(p => p.DefaultCurrency).HasMaxLength(3);
        builder.Property(p => p.DefaultExchangeRate).HasPrecision(18, 6);
        builder.HasIndex(p => new { p.UserId, p.IsArchived });

        // xmin is a PostgreSQL system column, not a migrated column.
        builder.Property<uint>("xmin")
            .HasColumnType("xid")
            .HasColumnName("xmin")
            .ValueGeneratedOnAddOrUpdate()
            .IsConcurrencyToken();
    }
}
