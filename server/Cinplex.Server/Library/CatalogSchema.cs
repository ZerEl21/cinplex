namespace Cinplex.Server.Library;

internal static class CatalogSchema
{
    internal const string Create = """
        CREATE TABLE IF NOT EXISTS titles (
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            kind TEXT NOT NULL CHECK (kind IN ('Movie', 'Series')),
            year INTEGER,
            signature TEXT NOT NULL UNIQUE
        );
        CREATE TABLE IF NOT EXISTS title_names (
            title_id INTEGER NOT NULL REFERENCES titles(id) ON DELETE CASCADE,
            name_key TEXT NOT NULL,
            name TEXT NOT NULL,
            script TEXT NOT NULL,
            language TEXT,
            role TEXT NOT NULL CHECK (role IN ('Display', 'Alternate')),
            source TEXT NOT NULL,
            PRIMARY KEY (title_id, name_key),
            UNIQUE (title_id, role)
        );
        CREATE TABLE IF NOT EXISTS episodes (
            id INTEGER PRIMARY KEY AUTOINCREMENT,
            series_id INTEGER NOT NULL REFERENCES titles(id) ON DELETE CASCADE,
            season_no INTEGER NOT NULL CHECK (season_no >= 0),
            episode_no INTEGER NOT NULL CHECK (episode_no > 0),
            name TEXT,
            UNIQUE (series_id, season_no, episode_no)
        );
        CREATE TABLE IF NOT EXISTS recognition_results (
            entry_id INTEGER PRIMARY KEY REFERENCES media_entries(id) ON DELETE CASCADE,
            asset_id INTEGER NOT NULL REFERENCES assets(id),
            variant_id INTEGER REFERENCES video_variants(id),
            root_name TEXT NOT NULL,
            relative_path TEXT NOT NULL,
            kind TEXT NOT NULL,
            present INTEGER NOT NULL,
            playlist TEXT,
            rules_version INTEGER NOT NULL,
            revision INTEGER NOT NULL,
            evidence TEXT NOT NULL,
            decision TEXT NOT NULL,
            recognized INTEGER NOT NULL DEFAULT 0,
            reason TEXT NOT NULL,
            UNIQUE (entry_id, variant_id)
        );
        CREATE TABLE IF NOT EXISTS recognition_keys (
            entry_id INTEGER NOT NULL REFERENCES recognition_results(entry_id) ON DELETE CASCADE,
            match_key TEXT NOT NULL,
            PRIMARY KEY (entry_id, match_key)
        );
        CREATE INDEX IF NOT EXISTS recognition_by_key ON recognition_keys(match_key, entry_id);
        CREATE INDEX IF NOT EXISTS recognition_by_variant ON recognition_results(variant_id);
        CREATE TABLE IF NOT EXISTS catalog_links (
            entry_id INTEGER NOT NULL,
            variant_id INTEGER NOT NULL REFERENCES video_variants(id),
            ordinal INTEGER NOT NULL CHECK (ordinal >= 0),
            role TEXT NOT NULL CHECK (role IN ('Movie', 'Episode', 'Extra')),
            title_id INTEGER REFERENCES titles(id),
            episode_id INTEGER REFERENCES episodes(id),
            edition TEXT,
            disc_number INTEGER,
            PRIMARY KEY (entry_id, ordinal),
            FOREIGN KEY (entry_id, variant_id) REFERENCES recognition_results(entry_id, variant_id) ON DELETE CASCADE,
            CHECK ((title_id IS NULL) = (role = 'Episode') AND (episode_id IS NOT NULL) = (role = 'Episode'))
        );
        CREATE INDEX IF NOT EXISTS links_by_title ON catalog_links(title_id);
        CREATE INDEX IF NOT EXISTS links_by_episode ON catalog_links(episode_id);
        CREATE INDEX IF NOT EXISTS links_by_variant ON catalog_links(variant_id);
        """;
}
