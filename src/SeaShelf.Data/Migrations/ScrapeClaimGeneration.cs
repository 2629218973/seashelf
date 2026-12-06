using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace SeaShelf.Data.Migrations;

[DbContext(typeof(SeaShelfDbContext))]
[Migration("20261207000200_ScrapeClaimGeneration")]
public sealed class ScrapeClaimGeneration : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        ALTER TABLE scrape_queue ADD COLUMN generation INTEGER NOT NULL DEFAULT 0;
        ALTER TABLE scrape_queue ADD COLUMN rerun_requested INTEGER NOT NULL DEFAULT 0;
        PRAGMA user_version = 3;
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        ALTER TABLE scrape_queue DROP COLUMN rerun_requested;
        ALTER TABLE scrape_queue DROP COLUMN generation;
        PRAGMA user_version = 2;
        """);
}
