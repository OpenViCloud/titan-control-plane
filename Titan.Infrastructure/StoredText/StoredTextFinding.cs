using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Metadata.Builders;

namespace Titan.Infrastructure.StoredText;

/// One stored value that looks like an attack, by where it is; the value itself is never copied here
/// (titan-ops architecture/background-jobs.md#background-jobs). Not a domain aggregate.
public class StoredTextFinding
{
    public Guid Id { get; set; }
    public string TableName { get; set; } = "";
    public string ColumnName { get; set; } = "";
    /// The row's primary key, or "sha256:" and its hash when the key is long or is itself text that may not be repeated.
    public string RowKey { get; set; } = "";
    public string Kind { get; set; } = "";
    /// The rule of StoredTextRules the value breaks; null on a finding older than this column, until a pass finds it again.
    public string? Rule { get; set; }
    /// Tells a value that changed, which is a finding of its own.
    public string ValueSha256 { get; set; } = "";
    public DateTimeOffset FirstSeenAt { get; set; }
    public DateTimeOffset? AcceptedAt { get; set; }
}

public class StoredTextFindingConfiguration : IEntityTypeConfiguration<StoredTextFinding>
{
    public void Configure(EntityTypeBuilder<StoredTextFinding> builder)
    {
        builder.ToTable("stored_text_findings");
        builder.HasKey(f => f.Id);
        builder.Property(f => f.Id).HasColumnName("id").ValueGeneratedNever();
        builder.Property(f => f.TableName).HasColumnName("table_name").IsRequired();
        builder.Property(f => f.ColumnName).HasColumnName("column_name").IsRequired();
        builder.Property(f => f.RowKey).HasColumnName("row_key").IsRequired();
        builder.Property(f => f.Kind).HasColumnName("kind").IsRequired();
        builder.Property(f => f.Rule).HasColumnName("rule");
        builder.Property(f => f.ValueSha256).HasColumnName("value_sha256").IsRequired();
        builder.Property(f => f.FirstSeenAt).HasColumnName("first_seen_at").IsRequired();
        builder.Property(f => f.AcceptedAt).HasColumnName("accepted_at");
        builder.HasIndex(f => new { f.TableName, f.ColumnName, f.RowKey }).IsUnique();
    }
}
