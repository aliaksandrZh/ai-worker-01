using Microsoft.EntityFrameworkCore;
using PiAgent.Persistence.Entities;

namespace PiAgent.Persistence;

public sealed class AppDbContext(DbContextOptions<AppDbContext> options) : DbContext(options)
{
    public DbSet<WorkflowEntity> Workflows => Set<WorkflowEntity>();
    public DbSet<TaskEntity> Tasks => Set<TaskEntity>();
    public DbSet<RunEntity> Runs => Set<RunEntity>();
    public DbSet<EventEntity> Events => Set<EventEntity>();
    public DbSet<DeadLetterEntity> DeadLetters => Set<DeadLetterEntity>();
    public DbSet<RunContainerEntity> RunContainers => Set<RunContainerEntity>();
    public DbSet<PublishMarkerEntity> PublishMarkers => Set<PublishMarkerEntity>();

    protected override void OnModelCreating(ModelBuilder modelBuilder) => ConfigureModel(modelBuilder);

    internal static void ConfigureModel(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<WorkflowEntity>(entity =>
        {
            entity.ToTable("orch_workflow");
            entity.Property(x => x.Id).HasColumnName("id").UseIdentityByDefaultColumn();
            entity.Property(x => x.Owner).HasColumnName("owner");
            entity.Property(x => x.Repo).HasColumnName("repo");
            entity.Property(x => x.ItemNumber).HasColumnName("item_number");
            entity.Property(x => x.NodeId).HasColumnName("node_id");
            entity.Property(x => x.Status).HasColumnName("status");
            entity.Property(x => x.PlanApproved).HasColumnName("plan_approved");
            entity.Property(x => x.ReviewRounds).HasColumnName("review_rounds");
            entity.Property(x => x.AgentBranch).HasColumnName("agent_branch");
            entity.Property(x => x.HeadSha).HasColumnName("head_sha");
            entity.Property(x => x.HeadPrNumber).HasColumnName("head_pr_number");
            entity.Property(x => x.CreatedAt).HasColumnName("created_at");
            entity.HasKey(x => x.Id).HasName("pk_orch_workflow");
            entity.Property(x => x.Owner).IsRequired();
            entity.Property(x => x.Repo).IsRequired();
            entity.Property(x => x.Status).IsRequired();
            entity.Property(x => x.PlanApproved).HasDefaultValue(false);
            entity.Property(x => x.ReviewRounds).HasDefaultValue(0);
            entity.Property(x => x.CreatedAt).HasColumnType("timestamp with time zone").HasDefaultValueSql("now()");
            entity.HasAlternateKey(x => new { x.Owner, x.Repo, x.ItemNumber })
                .HasName("orch_workflow_owner_repo_item_number_key");
        });

        modelBuilder.Entity<TaskEntity>(entity =>
        {
            entity.ToTable("orch_task");
            entity.Property(x => x.Id).HasColumnName("id").UseIdentityByDefaultColumn();
            entity.Property(x => x.WorkflowId).HasColumnName("workflow_id");
            entity.Property(x => x.Seq).HasColumnName("seq");
            entity.Property(x => x.Type).HasColumnName("type");
            entity.Property(x => x.Status).HasColumnName("status");
            entity.Property(x => x.CreatedAt).HasColumnName("created_at");
            entity.HasKey(x => x.Id).HasName("pk_orch_task");
            entity.Property(x => x.Type).IsRequired();
            entity.Property(x => x.Status).IsRequired();
            entity.Property(x => x.CreatedAt).HasColumnType("timestamp with time zone").HasDefaultValueSql("now()");
            entity.HasAlternateKey(x => new { x.WorkflowId, x.Seq })
                .HasName("orch_task_workflow_id_seq_key");
            entity.HasOne<WorkflowEntity>()
                .WithMany()
                .HasForeignKey(x => x.WorkflowId)
                .OnDelete(DeleteBehavior.Restrict)
                .HasConstraintName("fk_orch_task_orch_workflow_workflow_id");
        });

        modelBuilder.Entity<RunEntity>(entity =>
        {
            entity.ToTable("orch_run");
            entity.Property(x => x.Id).HasColumnName("id").UseIdentityByDefaultColumn();
            entity.Property(x => x.TaskId).HasColumnName("task_id");
            entity.Property(x => x.Status).HasColumnName("status");
            entity.Property(x => x.Input).HasColumnName("input");
            entity.Property(x => x.CreatedAt).HasColumnName("created_at");
            entity.HasKey(x => x.Id).HasName("pk_orch_run");
            entity.Property(x => x.Status).IsRequired();
            entity.Property(x => x.Input).HasColumnType("jsonb").IsRequired();
            entity.Property(x => x.CreatedAt).HasColumnType("timestamp with time zone").HasDefaultValueSql("now()");
            entity.HasIndex(x => x.TaskId).HasDatabaseName("ix_orch_run_task_id");
            entity.HasOne<TaskEntity>()
                .WithMany()
                .HasForeignKey(x => x.TaskId)
                .OnDelete(DeleteBehavior.Restrict)
                .HasConstraintName("fk_orch_run_orch_task_task_id");
        });

        modelBuilder.Entity<EventEntity>(entity =>
        {
            entity.ToTable("events");
            entity.Property(x => x.Id).HasColumnName("id").UseIdentityByDefaultColumn();
            entity.Property(x => x.Stream).HasColumnName("stream");
            entity.Property(x => x.Type).HasColumnName("type");
            entity.Property(x => x.Payload).HasColumnName("payload");
            entity.Property(x => x.NotBefore).HasColumnName("not_before");
            entity.Property(x => x.CreatedAt).HasColumnName("created_at");
            entity.Property(x => x.ProcessedAt).HasColumnName("processed_at");
            entity.Property(x => x.ClaimedUntil).HasColumnName("claimed_until");
            entity.Property(x => x.Attempts).HasColumnName("attempts");
            entity.Property(x => x.WorkflowId).HasColumnName("workflow_id");
            entity.Property(x => x.TaskId).HasColumnName("task_id");
            entity.Property(x => x.RunId).HasColumnName("run_id");
            entity.Property(x => x.CausationId).HasColumnName("causation_id");
            entity.HasKey(x => x.Id).HasName("pk_events");
            entity.Property(x => x.Stream).IsRequired();
            entity.Property(x => x.Type).IsRequired();
            entity.Property(x => x.Payload).HasColumnType("jsonb").IsRequired();
            entity.Property(x => x.CreatedAt).HasColumnType("timestamp with time zone").HasDefaultValueSql("now()");
            entity.Property(x => x.NotBefore).HasColumnType("timestamp with time zone");
            entity.Property(x => x.ProcessedAt).HasColumnType("timestamp with time zone");
            entity.Property(x => x.ClaimedUntil).HasColumnType("timestamp with time zone");
            entity.Property(x => x.Attempts).HasDefaultValue(0);
            entity.HasIndex(x => new { x.Stream, x.Id })
                .HasFilter("processed_at IS NULL")
                .HasDatabaseName("ix_events_claim");
            entity.HasIndex(x => x.WorkflowId).HasDatabaseName("ix_events_workflow");
            entity.HasIndex(x => x.TaskId).HasDatabaseName("ix_events_task");
            entity.HasIndex(x => x.RunId).HasDatabaseName("ix_events_run");
            // ux_events_type_event_id ((payload ->> 'eventId')) is an expression index the Fluent API
            // cannot declare; it lives only in the raw SQL of the initial migration. EF diffs models,
            // not the live schema, so it must not be added to the snapshot by hand.

            entity.HasOne<WorkflowEntity>()
                .WithMany()
                .HasForeignKey(x => x.WorkflowId)
                .OnDelete(DeleteBehavior.Restrict)
                .HasConstraintName("fk_events_orch_workflow_workflow_id");
            entity.HasOne<TaskEntity>()
                .WithMany()
                .HasForeignKey(x => x.TaskId)
                .OnDelete(DeleteBehavior.Restrict)
                .HasConstraintName("fk_events_orch_task_task_id");
            entity.HasOne<RunEntity>()
                .WithMany()
                .HasForeignKey(x => x.RunId)
                .OnDelete(DeleteBehavior.Restrict)
                .HasConstraintName("fk_events_orch_run_run_id");
        });

        modelBuilder.Entity<DeadLetterEntity>(entity =>
        {
            entity.ToTable("dead_letter");
            entity.Property(x => x.Id).HasColumnName("id").UseIdentityByDefaultColumn();
            entity.Property(x => x.Stream).HasColumnName("stream");
            entity.Property(x => x.Type).HasColumnName("type");
            entity.Property(x => x.Payload).HasColumnName("payload");
            entity.Property(x => x.Attempts).HasColumnName("attempts");
            entity.Property(x => x.LastError).HasColumnName("last_error");
            entity.Property(x => x.DeadAt).HasColumnName("dead_at");
            entity.Property(x => x.WorkflowId).HasColumnName("workflow_id");
            entity.Property(x => x.TaskId).HasColumnName("task_id");
            entity.Property(x => x.RunId).HasColumnName("run_id");
            entity.HasKey(x => x.Id).HasName("pk_dead_letter");
            entity.Property(x => x.Stream).IsRequired();
            entity.Property(x => x.Type).IsRequired();
            entity.Property(x => x.Payload).HasColumnType("jsonb").IsRequired();
            entity.Property(x => x.DeadAt).HasColumnType("timestamp with time zone").HasDefaultValueSql("now()");
            entity.Property(x => x.Attempts).IsRequired();
            entity.HasIndex(x => x.WorkflowId).HasDatabaseName("ix_dead_letter_workflow");
            entity.HasIndex(x => x.TaskId).HasDatabaseName("ix_dead_letter_task");
            entity.HasIndex(x => x.RunId).HasDatabaseName("ix_dead_letter_run");
            entity.HasOne<WorkflowEntity>()
                .WithMany()
                .HasForeignKey(x => x.WorkflowId)
                .OnDelete(DeleteBehavior.Restrict)
                .HasConstraintName("fk_dead_letter_orch_workflow_workflow_id");
            entity.HasOne<TaskEntity>()
                .WithMany()
                .HasForeignKey(x => x.TaskId)
                .OnDelete(DeleteBehavior.Restrict)
                .HasConstraintName("fk_dead_letter_orch_task_task_id");
            entity.HasOne<RunEntity>()
                .WithMany()
                .HasForeignKey(x => x.RunId)
                .OnDelete(DeleteBehavior.Restrict)
                .HasConstraintName("fk_dead_letter_orch_run_run_id");
        });

        modelBuilder.Entity<RunContainerEntity>(entity =>
        {
            entity.ToTable("run_container");
            entity.Property(x => x.RunId).HasColumnName("run_id").ValueGeneratedNever();
            entity.Property(x => x.ContainerId).HasColumnName("container_id");
            entity.Property(x => x.CallbackToken).HasColumnName("callback_token");
            entity.Property(x => x.WorkflowId).HasColumnName("workflow_id");
            entity.Property(x => x.StartedAt).HasColumnName("started_at");
            entity.Property(x => x.FinishedAt).HasColumnName("finished_at");
            entity.HasKey(x => x.RunId).HasName("pk_run_container");
            entity.Property(x => x.ContainerId).IsRequired();
            entity.Property(x => x.CallbackToken).IsRequired();
            entity.Property(x => x.StartedAt).HasColumnType("timestamp with time zone");
            entity.Property(x => x.FinishedAt).HasColumnType("timestamp with time zone");
            entity.HasOne<RunEntity>()
                .WithMany()
                .HasForeignKey(x => x.RunId)
                .OnDelete(DeleteBehavior.Restrict)
                .HasConstraintName("fk_run_container_orch_run_run_id");
        });

        modelBuilder.Entity<PublishMarkerEntity>(entity =>
        {
            entity.ToTable("publish_marker");
            entity.Property(x => x.Key).HasColumnName("key");
            entity.Property(x => x.PublishedAt).HasColumnName("published_at");
            entity.HasKey(x => x.Key).HasName("pk_publish_marker");
            entity.Property(x => x.PublishedAt).HasColumnType("timestamp with time zone").HasDefaultValueSql("now()");
        });
    }
}
