using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace SeaShelf.Data.Migrations;

[DbContext(typeof(SeaShelfDbContext))]
[Migration("20261206000100_InitialSchema")]
public sealed class InitialSchema : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE TABLE libraries (
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            type TEXT NOT NULL CONSTRAINT ck_libraries_type CHECK (type IN ('video','music','game')),
            root_path TEXT COLLATE NOCASE NOT NULL,
            enabled INTEGER NOT NULL DEFAULT 1,
            created_at TEXT NOT NULL
        );
        CREATE UNIQUE INDEX ux_libraries_type_root ON libraries(type, root_path);

        CREATE TABLE items (
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            type TEXT NOT NULL CONSTRAINT ck_items_type CHECK (type IN ('movie','series','season','episode','album','track','game')),
            library_id INTEGER NOT NULL REFERENCES libraries(id) ON DELETE CASCADE,
            parent_id INTEGER REFERENCES items(id) ON DELETE CASCADE,
            title TEXT NOT NULL,
            original_title TEXT,
            sort_title TEXT,
            artist TEXT,
            year INTEGER,
            overview TEXT,
            genres TEXT,
            poster_path TEXT,
            backdrop_path TEXT,
            season_number INTEGER,
            episode_number INTEGER,
            match_state TEXT NOT NULL DEFAULT 'unmatched',
            match_confidence REAL,
            provider TEXT,
            provider_id TEXT,
            created_at TEXT NOT NULL,
            updated_at TEXT NOT NULL
        );
        CREATE INDEX ix_items_type ON items(type);
        CREATE INDEX ix_items_parent ON items(parent_id);
        CREATE INDEX ix_items_match_state ON items(match_state);
        CREATE INDEX ix_items_library ON items(library_id);
        CREATE INDEX ix_items_created ON items(created_at DESC);
        CREATE INDEX ix_items_provider ON items(library_id, type, provider, provider_id);
        CREATE INDEX ix_items_recognition ON items(library_id, type, year, sort_title);

        CREATE TABLE files (
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            item_id INTEGER NOT NULL REFERENCES items(id) ON DELETE CASCADE,
            path TEXT NOT NULL,
            path_key TEXT NOT NULL,
            size_bytes INTEGER NOT NULL,
            mtime_utc TEXT NOT NULL,
            duration_ms INTEGER,
            width INTEGER,
            height INTEGER,
            video_codec TEXT,
            audio_codec TEXT,
            container TEXT,
            audio_tracks TEXT,
            subtitle_tracks TEXT,
            last_probed_at TEXT
        );
        CREATE UNIQUE INDEX ux_files_path_key ON files(path_key);
        CREATE INDEX ix_files_item ON files(item_id);
        CREATE INDEX ix_files_mtime ON files(mtime_utc);

        CREATE TABLE progress (
            item_id INTEGER PRIMARY KEY REFERENCES items(id) ON DELETE CASCADE,
            position_ms INTEGER NOT NULL DEFAULT 0,
            duration_ms INTEGER,
            play_count INTEGER NOT NULL DEFAULT 0,
            completed INTEGER NOT NULL DEFAULT 0,
            updated_at TEXT NOT NULL
        );
        CREATE INDEX ix_progress_updated ON progress(updated_at DESC);

        CREATE TABLE games (
            item_id INTEGER PRIMARY KEY REFERENCES items(id) ON DELETE CASCADE,
            source TEXT NOT NULL CONSTRAINT ck_games_source CHECK (source IN ('steam','manual')),
            steam_appid TEXT,
            launch_target TEXT NOT NULL,
            working_dir TEXT,
            cover_remote TEXT,
            playtime_seconds INTEGER NOT NULL DEFAULT 0,
            last_played_at TEXT,
            running_since_utc TEXT,
            installed_dir TEXT
        );
        CREATE INDEX ix_games_last_played ON games(last_played_at DESC);

        CREATE TABLE scrape_queue (
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            item_id INTEGER NOT NULL REFERENCES items(id) ON DELETE CASCADE,
            provider TEXT NOT NULL,
            state TEXT NOT NULL DEFAULT 'pending',
            priority INTEGER NOT NULL DEFAULT 100,
            attempts INTEGER NOT NULL DEFAULT 0,
            last_error TEXT,
            next_attempt_at TEXT,
            created_at TEXT NOT NULL,
            updated_at TEXT NOT NULL
        );
        CREATE UNIQUE INDEX ux_scrape_item ON scrape_queue(item_id, provider);
        CREATE INDEX ix_scrape_state_next ON scrape_queue(state, next_attempt_at);

        CREATE TABLE match_bindings (
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            library_id INTEGER NOT NULL REFERENCES libraries(id) ON DELETE CASCADE,
            relative_path TEXT NOT NULL,
            size_bytes INTEGER NOT NULL,
            item_id INTEGER NOT NULL REFERENCES items(id) ON DELETE CASCADE,
            confidence REAL NOT NULL,
            bound_by TEXT NOT NULL CONSTRAINT ck_bindings_source CHECK (bound_by IN ('auto','manual')),
            created_at TEXT NOT NULL
        );
        CREATE UNIQUE INDEX ux_bindings_path_size ON match_bindings(library_id, relative_path, size_bytes);
        CREATE INDEX ix_bindings_item ON match_bindings(item_id);
        PRAGMA user_version = 1;
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DROP TRIGGER IF EXISTS items_ai;
        DROP TRIGGER IF EXISTS items_ad;
        DROP TRIGGER IF EXISTS items_au;
        DROP TABLE IF EXISTS items_fts;
        DROP TABLE match_bindings;
        DROP TABLE scrape_queue;
        DROP TABLE games;
        DROP TABLE progress;
        DROP TABLE files;
        DROP TABLE items;
        DROP TABLE libraries;
        PRAGMA user_version = 0;
        """);
}
