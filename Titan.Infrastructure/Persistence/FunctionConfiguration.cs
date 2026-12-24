using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Metadata.Builders;
using Microsoft.EntityFrameworkCore.Storage.ValueConversion;
using Titan.Domain.Aggregates.Function;

namespace Titan.Infrastructure.Persistence;

// A customer's function and its versions (titan-ops features/ovc-function/design.md#function-lifecycle).
public class FunctionConfiguration : IEntityTypeConfiguration<Function>
{
    public void Configure(EntityTypeBuilder<Function> builder)
    {
        builder.ToTable("functions");
        builder.HasKey(f => f.Id);
        builder.Property(f => f.Id).HasColumnName("id");
        builder.Property(f => f.TenantId).HasColumnName("tenant_id");
        builder.Property(f => f.ClusterId).HasColumnName("cluster_id").HasColumnType("text").IsRequired();
        builder.Property(f => f.Name).HasColumnName("name").IsRequired().HasMaxLength(Function.NameMaxLength);
        builder.Property(f => f.ExternalId).HasColumnName("external_id").HasColumnType("text");
        // The request columns of the other provisioned tables, so core.pending_requests reads a waiting deploy or delete
        // the same way; observed_state is what the cluster was last seen holding while one waits.
        builder.Property(f => f.Status).HasColumnName("status").HasConversion<string>().IsRequired();
        builder.OwnsOne(f => f.Operation, o =>
        {
            o.Property(x => x.PendingId).HasColumnName("pending_request_id");
            o.Property(x => x.AskedAt).HasColumnName("pending_request_asked_at");
            o.Property(x => x.FailureReason).HasColumnName("request_failure_reason").HasColumnType("text");
            o.Property(x => x.FailureDetail).HasColumnName("request_failure_detail").HasColumnType("text");
            o.Property(x => x.FailedAt).HasColumnName("request_failed_at");
            o.Property(x => x.LastSeenStatus).HasColumnName("observed_state").HasConversion<string>();
        });
        // The suspension's own request, beside the deploy's or delete's: core.pending_requests does not read it.
        builder.Property(f => f.Suspended).HasColumnName("suspended").HasDefaultValue(false);
        builder.Property(f => f.SuspensionSent).HasColumnName("suspension_sent").HasDefaultValue(false);
        builder.OwnsOne(f => f.SuspensionOperation, o =>
        {
            o.Property(x => x.PendingId).HasColumnName("suspension_request_id");
            o.Property(x => x.AskedAt).HasColumnName("suspension_request_asked_at");
            o.Property(x => x.FailureReason).HasColumnName("suspension_failure_reason").HasColumnType("text");
            o.Property(x => x.FailureDetail).HasColumnName("suspension_failure_detail").HasColumnType("text");
            o.Property(x => x.FailedAt).HasColumnName("suspension_failed_at");
            o.Ignore(x => x.LastSeenStatus);
        });
        // The key that locks the URL (titan-ops features/ovc-function/design.md#function-url): the generation and hash the
        // cluster holds, the highest generation ever asked, and the change the waiting deploy carries.
        builder.Property(f => f.KeyGeneration).HasColumnName("key_generation").HasDefaultValue(0);
        builder.Property(f => f.KeyGenerationAsked).HasColumnName("key_generation_asked").HasDefaultValue(0);
        builder.Property(f => f.KeySha256).HasColumnName("key_sha256").HasColumnType("text");
        builder.Property(f => f.DeployingKeyGeneration).HasColumnName("deploying_key_generation");
        builder.Property(f => f.DeployingKeySha256).HasColumnName("deploying_key_sha256").HasColumnType("text");
        builder.Ignore(f => f.HasKey);
        builder.Ignore(f => f.KeyVersion);
        builder.Ignore(f => f.KeyForDeploy);
        builder.Property(f => f.RunningVersionId).HasColumnName("running_version_id");
        builder.Property(f => f.DeployingVersionId).HasColumnName("deploying_version_id");
        builder.Property(f => f.CreatedAt).HasColumnName("created_at");
        builder.Ignore(f => f.IsSeenOnTheCluster);
        builder.Ignore(f => f.IsReconcilable);
        builder.Ignore(f => f.VersionsToClean);

        builder.HasMany(f => f.Versions).WithOne().HasForeignKey(v => v.FunctionId).OnDelete(DeleteBehavior.Cascade);
        builder.Navigation(f => f.Versions).UsePropertyAccessMode(PropertyAccessMode.Field);
        // The hostnames are the function's (titan-ops architecture/code-structure.md#child-entity): loaded and saved with it,
        // through the backing field.
        builder.HasMany(f => f.Hostnames).WithOne().HasForeignKey(h => h.FunctionId).OnDelete(DeleteBehavior.Cascade);
        builder.Navigation(f => f.Hostnames).UsePropertyAccessMode(PropertyAccessMode.Field);

        // ListByTenantAsync and the quota count.
        builder.HasIndex(f => f.TenantId);
    }
}

public class FunctionVersionConfiguration : IEntityTypeConfiguration<FunctionVersion>
{
    public void Configure(EntityTypeBuilder<FunctionVersion> builder)
    {
        builder.ToTable("function_versions");
        builder.HasKey(v => v.Id);
        // The upload chooses the id before the row exists (it names the zip and the image tag). Left "generated on add",
        // EF reads a version added to a tracked function as one already saved and updates it: 0 rows.
        builder.Property(v => v.Id).HasColumnName("id").ValueGeneratedNever();
        builder.Property(v => v.FunctionId).HasColumnName("function_id").IsRequired();
        builder.Property(v => v.Number).HasColumnName("number");
        builder.Property(v => v.RuntimeId).HasColumnName("runtime_id");
        builder.Property(v => v.RuntimeName).HasColumnName("runtime_name").HasColumnType("text").IsRequired();
        builder.Property(v => v.RuntimeImage).HasColumnName("runtime_image").HasColumnType("text").IsRequired();
        // No store default, as is_listed: the migration backfills false for versions uploaded before.
        builder.Property(v => v.RuntimeChecksKey).HasColumnName("runtime_checks_key").IsRequired();
        builder.Property(v => v.Handler).HasColumnName("handler").HasColumnType("text");
        builder.Property(v => v.MemoryMiB).HasColumnName("memory_mib");
        builder.Property(v => v.TimeoutSeconds).HasColumnName("timeout_seconds");
        // No store default: the migration backfills every version with its own timeout.
        builder.Property(v => v.CronTimeoutSeconds).HasColumnName("cron_timeout_seconds");
        // No store default, as runtime_checks_key: the migration adds the columns with the values every version had
        // before (none kept running, a ceiling of ten).
        builder.Property(v => v.MinInstances).HasColumnName("min_instances");
        builder.Property(v => v.MaxInstances).HasColumnName("max_instances");
        builder.Property(v => v.CodeKey).HasColumnName("code_key").HasColumnType("text").IsRequired();
        builder.Property(v => v.CodeSha256).HasColumnName("code_sha256").HasColumnType("text").IsRequired();
        builder.Property(v => v.CodeBytes).HasColumnName("code_bytes");
        builder.Property(v => v.UnpackedBytes).HasColumnName("unpacked_bytes");
        builder.Property(v => v.FileCount).HasColumnName("file_count");
        builder.Property(v => v.ImageDigest).HasColumnName("image_digest").HasColumnType("text").IsRequired();
        builder.Property(v => v.Image).HasColumnName("image").HasColumnType("text").IsRequired();
        // The configuration of titan-ops features/ovc-function/design.md#function-config, read whole with the version and
        // never queried by its content: jsonb, an object of variables and an array of pinned secrets.
        builder.Property(v => v.Env).HasColumnName("env").HasColumnType("jsonb").IsRequired()
            .HasDefaultValueSql("'{}'::jsonb")
            .HasConversion(EnvConversion.Converter, EnvConversion.Comparer);
        builder.Property(v => v.SecretRefs).HasColumnName("secret_refs").HasColumnType("jsonb").IsRequired()
            .HasDefaultValueSql("'[]'::jsonb")
            .HasConversion(SecretRefsConversion.Converter, SecretRefsConversion.Comparer);
        builder.Property(v => v.Schedule).HasColumnName("schedule").HasColumnType("text");
        builder.Property(v => v.CreatedAt).HasColumnName("created_at");
        builder.Property(v => v.DiscardedAt).HasColumnName("discarded_at");
        builder.Ignore(v => v.CpuMillicores);
        builder.Ignore(v => v.IsDiscarded);

        // One number per function: two uploads take turns on the function's row, and this is the second net.
        builder.HasIndex(v => new { v.FunctionId, v.Number }).IsUnique();
    }
}

// A version's variables as one jsonb object, names as given.
internal static class EnvConversion
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.General);

    internal static readonly ValueConverter<IReadOnlyDictionary<string, string>, string> Converter = new(
        env => JsonSerializer.Serialize(env, Json),
        json => JsonSerializer.Deserialize<Dictionary<string, string>>(json, Json) ?? new Dictionary<string, string>());

    internal static readonly ValueComparer<IReadOnlyDictionary<string, string>> Comparer = new(
        (a, b) => a!.Count == b!.Count && a.All(p => b.ContainsKey(p.Key) && b[p.Key] == p.Value),
        env => env.Aggregate(0, (hash, p) => HashCode.Combine(hash, p.Key, p.Value)),
        env => new Dictionary<string, string>(env, StringComparer.Ordinal));
}

// A version's pinned secrets as one jsonb array of {envName, secretId, secretName, version}; FunctionSecretRef.Of reads
// each back, so a stored version below 1 throws on read instead of being deployed.
internal static class SecretRefsConversion
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    private sealed record Row(string EnvName, Guid SecretId, string SecretName, int Version);

    internal static readonly ValueConverter<IReadOnlyList<FunctionSecretRef>, string> Converter = new(
        refs => JsonSerializer.Serialize(refs.Select(r => new Row(r.EnvName, r.SecretId, r.SecretName, r.Version)).ToList(), Json),
        json => Read(json));

    internal static readonly ValueComparer<IReadOnlyList<FunctionSecretRef>> Comparer = new(
        (a, b) => a!.SequenceEqual(b!),
        refs => refs.Aggregate(0, (hash, r) => HashCode.Combine(hash, r)),
        refs => refs.ToList());

    private static IReadOnlyList<FunctionSecretRef> Read(string json) =>
        (JsonSerializer.Deserialize<List<Row>>(json, Json) ?? [])
        .Select(r => FunctionSecretRef.Of(r.EnvName, r.SecretId, r.SecretName, r.Version))
        .ToList();
}

public class FunctionHostnameConfiguration : IEntityTypeConfiguration<FunctionHostname>
{
    /// One hostname over Titan, every tenant, until its remove is done (titan-ops features/ovc-function/design.md#function-custom-domain):
    /// two adds of one name at once meet here, and ErrorStatus answers the loser as the handler answers a name taken.
    public const string HostnameIndexName = "IX_function_hostnames_hostname";

    public void Configure(EntityTypeBuilder<FunctionHostname> builder)
    {
        builder.ToTable("function_hostnames");
        builder.HasKey(h => h.Id);
        // The function sets the id. Left "generated on add", EF reads a hostname added to a tracked function as one already
        // saved and updates it (the trap FirewallRuleConfiguration names).
        builder.Property(h => h.Id).HasColumnName("id").ValueGeneratedNever();
        builder.Property(h => h.FunctionId).HasColumnName("function_id");
        builder.Property(h => h.TenantId).HasColumnName("tenant_id");
        builder.Property(h => h.Hostname).HasColumnName("hostname").HasMaxLength(CustomHostname.MaxLength).IsRequired();
        builder.Property(h => h.Status).HasColumnName("status").HasConversion<string>().IsRequired();
        // The hostname's own waiting operation and last failure, never null, with observed_state the state the worker read
        // while an operation waits.
        builder.OwnsOne(h => h.Operation, o =>
        {
            o.Property(x => x.PendingId).HasColumnName("pending_request_id");
            o.Property(x => x.AskedAt).HasColumnName("pending_request_asked_at");
            o.Property(x => x.FailureReason).HasColumnName("request_failure_reason");
            o.Property(x => x.FailureDetail).HasColumnName("request_failure_detail").HasColumnType("text");
            o.Property(x => x.FailedAt).HasColumnName("request_failed_at");
            o.Property(x => x.LastSeenStatus).HasColumnName("observed_state").HasConversion<string>();
        });
        builder.Ignore(h => h.InstanceStatus);
        builder.Ignore(h => h.IsDeleted);
        builder.Ignore(h => h.IsWaiting);
        builder.Ignore(h => h.IsDeletedOrDeleting);
        builder.Ignore(h => h.OccupiesQuota);
        builder.Property(h => h.CreatedAt).HasColumnName("created_at");
        builder.Property(h => h.ActivatedAt).HasColumnName("activated_at");
        builder.HasIndex(h => h.Hostname).IsUnique().HasFilter("status <> 'Deleted'").HasDatabaseName(HostnameIndexName);
        // The tenant's count.
        builder.HasIndex(h => h.TenantId);
    }
}
