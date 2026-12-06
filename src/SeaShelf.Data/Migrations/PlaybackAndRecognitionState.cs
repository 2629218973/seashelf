using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace SeaShelf.Data.Migrations;

[DbContext(typeof(SeaShelfDbContext))]
[Migration("20261207000100_PlaybackAndRecognitionState")]
public sealed class PlaybackAndRecognitionState : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        ALTER TABLE files ADD COLUMN missing INTEGER NOT NULL DEFAULT 0;
        ALTER TABLE items ADD COLUMN recognition_dismissed INTEGER NOT NULL DEFAULT 0;
        ALTER TABLE items ADD COLUMN poster_locked INTEGER NOT NULL DEFAULT 0;
        ALTER TABLE items ADD COLUMN disc_number INTEGER;
        ALTER TABLE items ADD COLUMN track_number INTEGER;
        ALTER TABLE items ADD COLUMN grouping_key TEXT;
        ALTER TABLE progress ADD COLUMN last_file_id INTEGER REFERENCES files(id) ON DELETE SET NULL;
        ALTER TABLE games ADD COLUMN session_heartbeat_utc TEXT;
        CREATE INDEX ix_items_grouping ON items(library_id, type, grouping_key);
        CREATE INDEX ix_progress_last_file ON progress(last_file_id);
        PRAGMA user_version = 2;
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DROP INDEX ix_progress_last_file;
        DROP INDEX ix_items_grouping;
        ALTER TABLE games DROP COLUMN session_heartbeat_utc;
        ALTER TABLE progress DROP COLUMN last_file_id;
        ALTER TABLE items DROP COLUMN grouping_key;
        ALTER TABLE items DROP COLUMN track_number;
        ALTER TABLE items DROP COLUMN disc_number;
        ALTER TABLE items DROP COLUMN poster_locked;
        ALTER TABLE items DROP COLUMN recognition_dismissed;
        ALTER TABLE files DROP COLUMN missing;
        PRAGMA user_version = 1;
        """);
}
