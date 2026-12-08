using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;
using PiAgent.Persistence;

namespace PiAgent.Persistence.Migrations;

/// <summary>
/// The repository registry (ADR-0011): registered repositories as Postgres rows —
/// owner/name identity, the sync's enabled flag, the comment-author allowlist, and the
/// PR base branch (GLOSSARY "Repository settings"). The registry is the only
/// configuration that lives in Postgres. The existing single registered repository
/// (the deleted deploy/config/repositories.json's row) seeds the baseline so the
/// deployed sync keeps its polling set.
/// </summary>
[DbContext(typeof(AppDbContext))]
[Migration("20261208082003_RepositoryRegistry")]
public sealed class RepositoryRegistry : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            CREATE TABLE repository (
                owner text NOT NULL,
                name text NOT NULL,
                enabled boolean NOT NULL,
                allowlist text[],
                default_branch text,
                CONSTRAINT pk_repository PRIMARY KEY (owner, name)
            );

            -- the existing registered repository (the row of the deleted
            -- deploy/config/repositories.json); removing it is a data operation
            INSERT INTO repository (owner, name, enabled)
            VALUES ('aliaksandrZh', '04', true)
            ON CONFLICT (owner, name) DO NOTHING;
            """);
    }

    protected override void BuildTargetModel(ModelBuilder modelBuilder)
    {
        modelBuilder.HasAnnotation("ProductVersion", "10.0.15");
        modelBuilder.HasAnnotation("Relational:MaxIdentifierLength", 63);
        NpgsqlModelBuilderExtensions.UseIdentityByDefaultColumns(modelBuilder);
        AppDbContext.ConfigureModel(modelBuilder);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.Sql("""
            DROP TABLE repository;
            """);
    }
}
