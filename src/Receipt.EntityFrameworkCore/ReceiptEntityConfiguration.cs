using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Receipt.EntityFrameworkCore;

public sealed class ReceiptRecordEntityConfiguration : IEntityTypeConfiguration<ReceiptRecordEntity>
{
    public void Configure(EntityTypeBuilder<ReceiptRecordEntity> builder)
    {
        builder.ToTable("receipt_records");

        builder.HasKey(x => x.Id);

        builder
            .Property(x => x.OperationName)
            .HasColumnName("operation_name")
            .IsRequired()
            .HasMaxLength(256);

        builder.Property(x => x.ScopeKey).HasColumnName("scope_key").IsRequired().HasMaxLength(256);

        builder
            .Property(x => x.IdempotencyKey)
            .HasColumnName("idempotency_key")
            .IsRequired()
            .HasMaxLength(256);

        builder
            .Property(x => x.FingerprintHash)
            .HasColumnName("fingerprint_hash")
            .IsRequired()
            .HasMaxLength(128);

        builder.Property(x => x.Status).HasColumnName("status").IsRequired();

        builder.Property(x => x.OutcomePayload).HasColumnName("outcome_payload");

        builder
            .Property(x => x.PrimaryResourceType)
            .HasColumnName("primary_resource_type")
            .HasMaxLength(256);

        builder
            .Property(x => x.PrimaryResourceId)
            .HasColumnName("primary_resource_id")
            .HasMaxLength(256);

        builder.Property(x => x.CreatedAt).HasColumnName("created_at").IsRequired();

        builder.Property(x => x.UpdatedAt).HasColumnName("updated_at").IsRequired();

        builder.Property(x => x.CompletedAt).HasColumnName("completed_at");

        builder.Property(x => x.ExpiresAt).HasColumnName("expires_at").IsRequired();

        builder.Property(x => x.ErrorCode).HasColumnName("error_code").HasMaxLength(128);

        builder.Property(x => x.ErrorJson).HasColumnName("error_json").HasColumnType("TEXT");

        builder
            .HasIndex(x => new
            {
                x.OperationName,
                x.ScopeKey,
                x.IdempotencyKey,
            })
            .IsUnique()
            .HasDatabaseName("uq_receipt_operation_scope_key");

        builder.HasIndex(x => x.ExpiresAt).HasDatabaseName("ix_receipt_expires_at");

        builder.HasIndex(x => x.Status).HasDatabaseName("ix_receipt_status");

        builder
            .HasMany(x => x.Consequences)
            .WithOne(x => x.Receipt)
            .HasForeignKey(x => x.ReceiptId)
            .OnDelete(DeleteBehavior.Cascade);
    }
}

public sealed class ReceiptConsequenceEntityConfiguration
    : IEntityTypeConfiguration<ReceiptConsequenceEntity>
{
    public void Configure(EntityTypeBuilder<ReceiptConsequenceEntity> builder)
    {
        builder.ToTable("receipt_consequences");

        builder.HasKey(x => x.Id);

        builder.Property(x => x.ReceiptId).HasColumnName("receipt_id").IsRequired();

        builder.Property(x => x.Kind).HasColumnName("kind").IsRequired().HasMaxLength(64);

        builder.Property(x => x.TypeName).HasColumnName("type_name").HasMaxLength(256);

        builder.Property(x => x.Code).HasColumnName("code").HasMaxLength(256);

        builder.Property(x => x.Resource).HasColumnName("resource").HasMaxLength(512);

        builder.Property(x => x.ConsequenceId).HasColumnName("consequence_id").HasMaxLength(256);

        builder.Property(x => x.PayloadJson).HasColumnName("payload_json").HasColumnType("TEXT");

        builder.Property(x => x.Status).HasColumnName("status").IsRequired().HasMaxLength(32);

        builder.Property(x => x.CreatedAt).HasColumnName("created_at").IsRequired();

        builder.Property(x => x.CompletedAt).HasColumnName("completed_at");

        builder.HasIndex(x => x.ReceiptId).HasDatabaseName("ix_receipt_consequences_receipt_id");

        builder.HasIndex(x => x.Kind).HasDatabaseName("ix_receipt_consequences_kind");
    }
}
