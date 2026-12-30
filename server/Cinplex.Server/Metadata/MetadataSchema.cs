namespace Cinplex.Server.Metadata;

internal static class MetadataSchema
{
    // В транзакции каталога только помечаем затронутые карточки. Даже если
    // последнее место уже удалено каскадом, у OLD ещё известна цель связи.
    internal static readonly string Create = $$"""
        CREATE TABLE IF NOT EXISTS metadata_connections (
            provider TEXT PRIMARY KEY,
            revision INTEGER NOT NULL,
            secret BLOB,
            enabled INTEGER NOT NULL,
            allowance INTEGER NOT NULL,
            remaining INTEGER NOT NULL,
            reset_utc INTEGER NOT NULL,
            problem TEXT,
            resume_utc INTEGER,
            failures INTEGER NOT NULL DEFAULT 0
        );

        CREATE TABLE IF NOT EXISTS metadata_inputs (
            title_id INTEGER PRIMARY KEY REFERENCES titles(id) ON DELETE CASCADE,
            generation INTEGER NOT NULL DEFAULT 1,
            dirty INTEGER NOT NULL DEFAULT 1,
            active INTEGER NOT NULL DEFAULT 0,
            fingerprint TEXT,
            rules_version INTEGER
        );
        CREATE INDEX IF NOT EXISTS metadata_dirty ON metadata_inputs(title_id) WHERE dirty = 1;

        -- Состав последнего ручного обновления. Сами запросы остаются
        -- в обычных очередях карточек, сезонов и графики.
        CREATE TABLE IF NOT EXISTS metadata_refresh (
            title_id INTEGER PRIMARY KEY REFERENCES titles(id) ON DELETE CASCADE,
            state TEXT NOT NULL DEFAULT 'Queued'
        );
        CREATE INDEX IF NOT EXISTS refresh_queued ON metadata_refresh(state) WHERE state = 'Queued';

        CREATE TABLE IF NOT EXISTS metadata_jobs (
            title_id INTEGER NOT NULL REFERENCES metadata_inputs(title_id) ON DELETE CASCADE,
            provider TEXT NOT NULL,
            kind TEXT NOT NULL DEFAULT 'Title',
            season INTEGER NOT NULL DEFAULT -1,
            priority INTEGER NOT NULL,
            status TEXT NOT NULL CHECK (status IN ('Pending','Running','Ready','NoMatch','Retry')),
            reason TEXT,
            run_id TEXT,
            failures INTEGER NOT NULL DEFAULT 0,
            last_attempt_utc INTEGER,
            next_attempt_utc INTEGER,
            PRIMARY KEY (title_id, provider, kind, season),
            CHECK ((status = 'Running') = (run_id IS NOT NULL))
        );
        CREATE INDEX IF NOT EXISTS metadata_due
            ON metadata_jobs(provider, kind, season, next_attempt_utc) WHERE next_attempt_utc IS NOT NULL;

        CREATE TABLE IF NOT EXISTS metadata_links (
            title_id INTEGER NOT NULL REFERENCES metadata_inputs(title_id) ON DELETE CASCADE,
            provider TEXT NOT NULL,
            id_namespace TEXT NOT NULL,
            object_type TEXT NOT NULL,
            external_id TEXT NOT NULL,
            language TEXT NOT NULL,
            PRIMARY KEY (title_id, provider)
        );
        CREATE INDEX IF NOT EXISTS metadata_by_external
            ON metadata_links(id_namespace, object_type, external_id);
        CREATE TABLE IF NOT EXISTS metadata_snapshots (
            provider TEXT NOT NULL,
            id_namespace TEXT NOT NULL,
            object_type TEXT NOT NULL,
            external_id TEXT NOT NULL,
            role TEXT NOT NULL,
            language TEXT NOT NULL,
            name TEXT,
            original_name TEXT,
            year INTEGER,
            description TEXT,
            fetched_utc INTEGER NOT NULL,
            refresh_utc INTEGER,
            expires_utc INTEGER,
            etag TEXT,
            last_modified_utc INTEGER,
            PRIMARY KEY (provider, id_namespace, object_type, external_id, role, language)
        );
        CREATE INDEX IF NOT EXISTS metadata_expiry ON metadata_snapshots(expires_utc)
            WHERE expires_utc IS NOT NULL;

        -- У бессрочных полей нет плановой очистки. У двух локальных карточек
        -- может быть один внешний ID, поэтому ждём снятия последней связи.
        CREATE TRIGGER IF NOT EXISTS metadata_release_snapshot AFTER DELETE ON metadata_links BEGIN
            DELETE FROM metadata_snapshots
            WHERE provider = OLD.provider AND id_namespace = OLD.id_namespace AND object_type = OLD.object_type
              AND external_id = OLD.external_id AND language = OLD.language AND role = 'Title'
              AND expires_utc = {{DateTime.MaxValue.Ticks}}
              AND NOT EXISTS (SELECT 1 FROM metadata_links l WHERE l.provider = OLD.provider
                AND l.id_namespace = OLD.id_namespace AND l.object_type = OLD.object_type
                AND l.external_id = OLD.external_id AND l.language = OLD.language);
        END;

        CREATE TABLE IF NOT EXISTS metadata_series (
            title_id INTEGER NOT NULL,
            provider TEXT NOT NULL,
            info TEXT NOT NULL,
            PRIMARY KEY (title_id, provider),
            FOREIGN KEY (title_id, provider) REFERENCES metadata_links(title_id, provider) ON DELETE CASCADE
        );
        CREATE TABLE IF NOT EXISTS metadata_seasons (
            title_id INTEGER NOT NULL,
            provider TEXT NOT NULL,
            season INTEGER NOT NULL,
            snapshot TEXT NOT NULL,
            fetched_utc INTEGER NOT NULL,
            expires_utc INTEGER NOT NULL,
            PRIMARY KEY (title_id, provider, season),
            FOREIGN KEY (title_id, provider) REFERENCES metadata_series(title_id, provider) ON DELETE CASCADE
        );
        CREATE INDEX IF NOT EXISTS metadata_season_expiry ON metadata_seasons(expires_utc);
        CREATE TABLE IF NOT EXISTS metadata_season_translations (
            title_id INTEGER NOT NULL,
            provider TEXT NOT NULL,
            season INTEGER NOT NULL,
            source TEXT NOT NULL,
            external_id TEXT NOT NULL,
            expires_utc INTEGER NOT NULL,
            snapshot TEXT NOT NULL,
            PRIMARY KEY (title_id, provider, season),
            FOREIGN KEY (title_id, provider) REFERENCES metadata_series(title_id, provider) ON DELETE CASCADE
        );
        CREATE TABLE IF NOT EXISTS metadata_episode_links (
            title_id INTEGER NOT NULL,
            provider TEXT NOT NULL,
            season INTEGER NOT NULL,
            bindings TEXT NOT NULL,
            PRIMARY KEY (title_id, provider, season),
            FOREIGN KEY (title_id, provider, season)
                REFERENCES metadata_seasons(title_id, provider, season) ON DELETE CASCADE
        );

        -- Один исполнитель в MetadataQueue. До успешного завершения срок
        -- задания остаётся прежним, в том числе при аварийном выходе.
        CREATE TABLE IF NOT EXISTS artwork_jobs (
            title_id INTEGER NOT NULL REFERENCES metadata_inputs(title_id) ON DELETE CASCADE,
            season INTEGER NOT NULL DEFAULT -1,
            revision INTEGER NOT NULL DEFAULT 1,
            next_utc INTEGER NOT NULL DEFAULT 0,
            failures INTEGER NOT NULL DEFAULT 0,
            PRIMARY KEY (title_id, season)
        );
        CREATE INDEX IF NOT EXISTS artwork_due ON artwork_jobs(next_utc);
        CREATE TABLE IF NOT EXISTS artwork_galleries (
            title_id INTEGER NOT NULL,
            season INTEGER NOT NULL,
            provider TEXT NOT NULL,
            external_id TEXT NOT NULL,
            candidates TEXT NOT NULL,
            expires_utc INTEGER NOT NULL,
            PRIMARY KEY (title_id, season, provider),
            FOREIGN KEY (title_id, season) REFERENCES artwork_jobs(title_id, season) ON DELETE CASCADE
        );
        CREATE TABLE IF NOT EXISTS artwork_files (
            title_id INTEGER NOT NULL,
            season INTEGER NOT NULL,
            role TEXT NOT NULL,
            episode_id INTEGER NOT NULL,
            provider TEXT NOT NULL,
            external_id TEXT NOT NULL,
            language TEXT,
            score INTEGER NOT NULL,
            file_key TEXT NOT NULL,
            url_hash TEXT NOT NULL,
            mime TEXT NOT NULL,
            width INTEGER NOT NULL,
            height INTEGER NOT NULL,
            size INTEGER NOT NULL,
            fetched_utc INTEGER NOT NULL,
            refresh_utc INTEGER NOT NULL,
            expires_utc INTEGER NOT NULL,
            PRIMARY KEY (title_id, season, role, episode_id),
            FOREIGN KEY (title_id, season) REFERENCES artwork_jobs(title_id, season) ON DELETE CASCADE
        );
        CREATE INDEX IF NOT EXISTS artwork_expiry ON artwork_files(expires_utc);
        -- Draft хранит проверенный фон между запросами. Видимая пара меняется
        -- одной транзакцией, штатные файлы по-прежнему принадлежат ArtworkWorker.
        CREATE TABLE IF NOT EXISTS artwork_picks (
            title_id INTEGER NOT NULL,
            season INTEGER NOT NULL DEFAULT -1 CHECK(season = -1),
            role TEXT NOT NULL CHECK(role IN ('Draft','Backdrop','Logo')),
            provider TEXT NOT NULL,
            external_id TEXT NOT NULL,
            tmdb_image INTEGER NOT NULL,
            file_key TEXT NOT NULL,
            url_hash TEXT NOT NULL,
            mime TEXT NOT NULL,
            width INTEGER NOT NULL,
            height INTEGER NOT NULL,
            expires_utc INTEGER NOT NULL,
            refresh_utc INTEGER NOT NULL,
            prompt TEXT NOT NULL,
            ranking TEXT NOT NULL,
            PRIMARY KEY(title_id, role),
            FOREIGN KEY(title_id, season) REFERENCES artwork_jobs(title_id, season) ON DELETE CASCADE
        );
        CREATE INDEX IF NOT EXISTS picks_expiry ON artwork_picks(expires_utc);
        CREATE TRIGGER IF NOT EXISTS picks_unlinked AFTER DELETE ON metadata_links BEGIN
            DELETE FROM artwork_picks WHERE title_id = OLD.title_id AND provider = OLD.provider;
        END;
        CREATE TRIGGER IF NOT EXISTS picks_backdrop AFTER DELETE ON artwork_picks WHEN OLD.role = 'Backdrop' BEGIN
            DELETE FROM artwork_picks WHERE title_id = OLD.title_id AND role = 'Logo';
        END;
        CREATE TABLE IF NOT EXISTS artwork_budget (
            host TEXT PRIMARY KEY, requests INTEGER NOT NULL, reset_utc INTEGER NOT NULL
        );
        -- Короткая история входов для сверки повторных запросов.
        -- Хеши не удерживают изображения в кеше.
        CREATE TABLE IF NOT EXISTS artwork_selection_log (
            id INTEGER PRIMARY KEY,
            title_id INTEGER NOT NULL,
            season INTEGER NOT NULL DEFAULT -1 CHECK(season = -1),
            role TEXT NOT NULL,
            started_utc INTEGER NOT NULL,
            expires_utc INTEGER NOT NULL,
            prompt TEXT NOT NULL,
            model TEXT NOT NULL,
            protocol TEXT NOT NULL,
            effort TEXT NOT NULL,
            request_hash TEXT NOT NULL,
            inputs TEXT NOT NULL,
            outcome TEXT NOT NULL,
            evaluation TEXT,
            FOREIGN KEY (title_id, season) REFERENCES artwork_jobs(title_id, season) ON DELETE CASCADE
        );
        CREATE INDEX IF NOT EXISTS selection_history ON artwork_selection_log(title_id, role, id);
        CREATE INDEX IF NOT EXISTS selection_expiry ON artwork_selection_log(expires_utc);

        CREATE TRIGGER IF NOT EXISTS artwork_unlinked AFTER DELETE ON metadata_links BEGIN
            DELETE FROM artwork_jobs WHERE title_id = OLD.title_id AND NOT EXISTS (
                SELECT 1 FROM metadata_links WHERE title_id = OLD.title_id);
            DELETE FROM artwork_galleries WHERE title_id = OLD.title_id AND provider = OLD.provider;
            DELETE FROM artwork_files WHERE title_id = OLD.title_id AND provider = OLD.provider;
            UPDATE artwork_jobs SET revision = revision + 1, next_utc = 0 WHERE title_id = OLD.title_id;
        END;
        CREATE TRIGGER IF NOT EXISTS artwork_unbound AFTER DELETE ON metadata_episode_links BEGIN
            DELETE FROM artwork_jobs WHERE title_id = OLD.title_id AND season = OLD.season;
        END;
        INSERT OR IGNORE INTO artwork_jobs(title_id) SELECT DISTINCT title_id FROM metadata_links;
        INSERT OR IGNORE INTO artwork_jobs(title_id, season) SELECT title_id, season FROM metadata_episode_links;

        {{LinkTrigger("INSERT", "NEW")}}
        {{LinkTrigger("DELETE", "OLD")}}

        -- Даже без тегов запись в прежний файл меняет ревизию данных.
        CREATE TRIGGER IF NOT EXISTS metadata_written AFTER UPDATE OF data_revision ON media_entries
        WHEN OLD.kind = 'Video' AND NEW.data_revision <> OLD.data_revision BEGIN
            INSERT INTO metadata_inputs(title_id)
            SELECT COALESCE(c.title_id, ep.series_id)
            FROM catalog_links c LEFT JOIN episodes ep ON ep.id = c.episode_id
            WHERE c.entry_id = NEW.id AND c.ordinal = 0 AND c.role <> 'Extra'
            {{Mark}};
        END;

        -- При отключении связи остаются в базе, но перестают участвовать в выборе.
        CREATE TRIGGER IF NOT EXISTS metadata_enabled AFTER UPDATE OF enabled ON media_folders
        WHEN NEW.enabled <> OLD.enabled BEGIN
            INSERT INTO metadata_inputs(title_id)
            SELECT DISTINCT COALESCE(c.title_id, ep.series_id)
            FROM media_entries e JOIN catalog_links c ON c.entry_id = e.id
            LEFT JOIN episodes ep ON ep.id = c.episode_id
            WHERE e.source_id = NEW.id AND e.present AND c.ordinal = 0 AND c.role <> 'Extra'
            {{Mark}};
        END;
        """;

    private const string Mark = """
        ON CONFLICT(title_id) DO UPDATE SET dirty = 1, generation = generation + 1 WHERE dirty = 0
        """;

    private static string LinkTrigger(string operation, string row) => $$"""
        CREATE TRIGGER IF NOT EXISTS metadata_{{operation}} AFTER {{operation}} ON catalog_links
        WHEN {{row}}.ordinal = 0 AND {{row}}.role <> 'Extra' BEGIN
            INSERT INTO metadata_inputs(title_id)
            VALUES (COALESCE({{row}}.title_id, (SELECT series_id FROM episodes WHERE id = {{row}}.episode_id)))
            {{Mark}};
        END;
        """;
}
