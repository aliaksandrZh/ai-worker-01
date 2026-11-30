using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Migrations;
using PiAgent.Persistence;
using PiAgent.Persistence.Entities;

namespace PiAgent.Persistence.Migrations;

[DbContext(typeof(AppDbContext))]
[Migration("20261130000000_DedupScopeRunId")]
public sealed class DedupScopeRunId : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        // Dedup scope fix (docs/run-session-id.md): a continued session legitimately reuses one
        // pi session id across resumed runs, so terminal callbacks of DIFFERENT runs collided on
        // the global (type, eventId) index — a later run's terminal was swallowed as a redelivery
        // of an earlier run's (its report_completion was never processed; the run failed via the
        // exit-monitor fallback). Run-scoped events dedup on (type, run_id, eventId); run-less
        // events (the git-sync content fingerprints) keep the global key. Raw SQL like the
        // initial migration: the expression indexes are outside the Fluent API's reach.
        migrationBuilder.Sql("""
            DROP INDEX ux_events_type_event_id;
            CREATE UNIQUE INDEX ux_events_type_event_id
                ON events (type, (payload ->> 'eventId')) WHERE run_id IS NULL;
            CREATE UNIQUE INDEX ux_events_run_event_id
                ON events (type, run_id, (payload ->> 'eventId')) WHERE run_id IS NOT NULL;
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            DROP INDEX ux_events_run_event_id;
            DROP INDEX ux_events_type_event_id;
            CREATE UNIQUE INDEX ux_events_type_event_id ON events (type, (payload ->> 'eventId'));
            """);
    }

    // the model is unchanged by this migration (the dedup indexes are raw-SQL-only, see the
    // AppDbContext comment): the target model is the shared configuration plus the snapshot
    // annotations, so future EF diffs see no model delta
    protected override void BuildTargetModel(ModelBuilder modelBuilder)
    {
        modelBuilder.HasAnnotation("ProductVersion", "10.0.15");
        modelBuilder.HasAnnotation("Relational:MaxIdentifierLength", 63);
        NpgsqlModelBuilderExtensions.UseIdentityByDefaultColumns(modelBuilder);
        AppDbContext.ConfigureModel(modelBuilder);
    }
}
