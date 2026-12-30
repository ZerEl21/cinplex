using Cinplex.Server.Library;
using Cinplex.Server.Metadata;
using Microsoft.Data.Sqlite;

namespace Cinplex.Server.Sources;

public sealed class FolderStore
{
    private readonly string connectionString;
    private readonly string dataDirectory;
    internal bool Development { get; init; }
    internal string ReportsDirectory => Path.Combine(dataDirectory, "Reports");
    internal PosterCache Posters { get; }
    internal ArtworkCache Artwork { get; }
    internal event Action<long?>? CatalogChanged;
    internal void NotifyCatalog(long? opened = null) => CatalogChanged?.Invoke(opened);

    private readonly Dictionary<long, CancellationTokenSource> transfers = [];

    internal CancellationToken TransferToken(long id)
    {
        lock (transfers)
        {
            if (!transfers.TryGetValue(id, out var source))
                transfers.Add(id, source = new CancellationTokenSource());
            return source.Token;
        }
    }

    internal void StopTransfers(long id)
    {
        CancellationTokenSource? source;
        lock (transfers)
            transfers.Remove(id, out source);
        using (source)
            source?.Cancel();
    }

    public FolderStore(string dataDirectory)
    {
        this.dataDirectory = Directory.CreateDirectory(dataDirectory).FullName;
        connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(dataDirectory, "cinplex.db"),
            Pooling = false,
            ForeignKeys = true
        }.ToString();

        using var db = Open();
        using var command = db.CreateCommand();
        command.CommandText = "PRAGMA journal_mode = WAL";
        command.ExecuteNonQuery();
        using var transaction = db.BeginTransaction();
        command.Transaction = transaction;
        command.CommandText = """
            CREATE TABLE IF NOT EXISTS media_folders (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                path TEXT NOT NULL UNIQUE,
                enabled INTEGER NOT NULL DEFAULT 1 CHECK (enabled IN (0, 1))
            );
            CREATE TABLE IF NOT EXISTS media_entries (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                source_id INTEGER NOT NULL REFERENCES media_folders(id) ON DELETE CASCADE,
                path_key TEXT NOT NULL,
                parent_key TEXT,
                relative_path TEXT NOT NULL,
                kind TEXT NOT NULL CHECK (kind IN ('Folder', 'BluRay', 'Video', 'Clip')),
                size INTEGER,
                modified_utc INTEGER,
                seen INTEGER NOT NULL,
                present INTEGER NOT NULL DEFAULT 1,
                unreadable INTEGER NOT NULL DEFAULT 0,
                UNIQUE (source_id, path_key)
            );
            CREATE INDEX IF NOT EXISTS entries_by_parent ON media_entries(source_id, parent_key, present);
            CREATE INDEX IF NOT EXISTS entries_by_scan ON media_entries(source_id, seen) WHERE kind = 'Video';
            CREATE TABLE IF NOT EXISTS home_identity (
                id INTEGER PRIMARY KEY CHECK (id = 1),
                protected_key BLOB NOT NULL
            );
            CREATE TABLE IF NOT EXISTS home_fallback (
                id INTEGER PRIMARY KEY CHECK (id = 1),
                port INTEGER NOT NULL CHECK (port BETWEEN 1024 AND 65535)
            );
            CREATE TABLE IF NOT EXISTS home_settings (
                id INTEGER PRIMARY KEY CHECK (id = 1),
                enabled INTEGER NOT NULL CHECK (enabled IN (0, 1)),
                adapter TEXT NOT NULL
            );
            CREATE TABLE IF NOT EXISTS home_devices (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                name TEXT NOT NULL,
                approved_utc INTEGER NOT NULL,
                token_hash BLOB NOT NULL UNIQUE CHECK(length(token_hash) = 32)
            );
            CREATE TABLE IF NOT EXISTS scan_settings (
                id INTEGER PRIMARY KEY CHECK (id = 1),
                interval_hours INTEGER NOT NULL CHECK (interval_hours BETWEEN 1 AND 168)
            );
            INSERT OR IGNORE INTO scan_settings(id, interval_hours) VALUES(1, 6);
            CREATE TABLE IF NOT EXISTS video_analysis (
                entry_id INTEGER PRIMARY KEY REFERENCES media_entries(id) ON DELETE CASCADE,
                size INTEGER NOT NULL,
                modified_utc INTEGER NOT NULL,
                video TEXT,
                tracks TEXT,
                issue TEXT,
                CHECK ((video IS NULL) = (tracks IS NULL) AND (video IS NULL) <> (issue IS NULL))
            );
            CREATE INDEX IF NOT EXISTS analysis_issues ON video_analysis(issue) WHERE issue IS NOT NULL;
            CREATE TABLE IF NOT EXISTS bluray_discs (
                entry_id INTEGER PRIMARY KEY REFERENCES media_entries(id) ON DELETE CASCADE,
                analysis TEXT NOT NULL,
                manual_number TEXT,
                manual_key TEXT,
                CHECK ((manual_number IS NULL) = (manual_key IS NULL))
            );
            CREATE TABLE IF NOT EXISTS scan_results (
                source_id INTEGER PRIMARY KEY REFERENCES media_folders(id) ON DELETE CASCADE,
                state TEXT NOT NULL,
                checked_utc INTEGER NOT NULL,
                folders INTEGER NOT NULL,
                videos INTEGER NOT NULL,
                discs INTEGER NOT NULL,
                errors INTEGER NOT NULL
            );
            CREATE TABLE IF NOT EXISTS assets (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                is_disc INTEGER NOT NULL CHECK (is_disc IN (0, 1)),
                volume INTEGER,
                file_id TEXT,
                created_utc INTEGER,
                size INTEGER,
                modified_utc INTEGER,
                CHECK (file_id IS NULL OR volume IS NOT NULL)
            );
            CREATE INDEX IF NOT EXISTS assets_by_file ON assets(volume, file_id, created_utc)
                WHERE file_id IS NOT NULL;
            CREATE TABLE IF NOT EXISTS video_variants (
                id INTEGER PRIMARY KEY AUTOINCREMENT,
                redirect_id INTEGER REFERENCES video_variants(id),
                CHECK (redirect_id <> id)
            );
            CREATE INDEX IF NOT EXISTS variants_by_redirect ON video_variants(redirect_id) WHERE redirect_id IS NOT NULL;
            CREATE TABLE IF NOT EXISTS watch_progress (
                variant_id INTEGER PRIMARY KEY REFERENCES video_variants(id),
                position_ms INTEGER NOT NULL DEFAULT 0 CHECK(position_ms >= 0),
                watched INTEGER NOT NULL DEFAULT 0 CHECK(watched IN (0, 1) AND (NOT watched OR position_ms = 0)),
                last_played_utc INTEGER,
                session_id TEXT,
                device_id INTEGER,
                video_version TEXT,
                sequence INTEGER NOT NULL DEFAULT 0
            );
            CREATE TABLE IF NOT EXISTS variant_sources (
                asset_id INTEGER NOT NULL REFERENCES assets(id),
                timeline_key TEXT NOT NULL,
                clip_ids TEXT NOT NULL,
                variant_id INTEGER NOT NULL UNIQUE REFERENCES video_variants(id),
                PRIMARY KEY (asset_id, timeline_key, clip_ids),
                UNIQUE (asset_id, variant_id)
            );
            CREATE TABLE IF NOT EXISTS asset_locations (
                entry_id INTEGER PRIMARY KEY REFERENCES media_entries(id) ON DELETE CASCADE,
                asset_id INTEGER NOT NULL REFERENCES assets(id),
                variant_id INTEGER,
                FOREIGN KEY (asset_id, variant_id) REFERENCES variant_sources(asset_id, variant_id)
            );
            CREATE INDEX IF NOT EXISTS locations_by_asset ON asset_locations(asset_id);
            """;
        command.ExecuteNonQuery();
        // У индекса и прежнего кеша 3.2 общая начальная ревизия. Обновление
        // обеих таблиц и создание новой базы проходят в одной транзакции.
        AddColumn("media_entries", "data_revision", "INTEGER NOT NULL DEFAULT 0");
        AddColumn("video_analysis", "data_revision", "INTEGER NOT NULL DEFAULT 0");
        AddColumn("home_settings", "firewall_requested", "INTEGER NOT NULL DEFAULT 0");
        command.CommandText = CatalogSchema.Create;
        command.ExecuteNonQuery();
        AddColumn("video_analysis", "embedded", "TEXT");
        if (AddColumn("video_analysis", "preview", "TEXT"))
        {
            // Старая версия запоминала MKV с ещё пустым началом как Invalid.
            // Дать этим файлам одну проверку, не трогая успешный анализ.
            command.CommandText = """
                UPDATE video_analysis SET issue = 'Waiting'
                WHERE issue = 'Invalid' AND entry_id IN (
                    SELECT id FROM media_entries WHERE kind = 'Video' AND relative_path LIKE '%.mkv')
                """;
            command.ExecuteNonQuery();
        }
        AddColumn("media_folders", "analysis_generation", "INTEGER NOT NULL DEFAULT 0");
        AddColumn("recognition_results", "embedded_revision", "INTEGER");
        AddColumn("recognition_results", "last_title_id", "INTEGER REFERENCES titles(id)");
        command.CommandText = MetadataSchema.Create;
        command.ExecuteNonQuery();
        AddColumn("metadata_inputs", "episode_fingerprint", "TEXT");
        AddColumn("metadata_inputs", "namesake_ms", "INTEGER");
        AddColumn("metadata_inputs", "movie_search", "TEXT");
        AddColumn("metadata_snapshots", "imdb_id", "TEXT");
        AddColumn("metadata_snapshots", "backdrop", "TEXT");
        AddColumn("metadata_snapshots", "tmdb_id", "TEXT");
        AddColumn("metadata_snapshots", "aliases", "TEXT");
        AddColumn("metadata_connections", "api_base", "BLOB");
        AddColumn("metadata_connections", "requests", "INTEGER NOT NULL DEFAULT 0");
        AddColumn("metadata_connections", "llm_recognition", "INTEGER NOT NULL DEFAULT 1");
        AddColumn("metadata_connections", "llm_artwork", "INTEGER NOT NULL DEFAULT 0");
        AddColumn("metadata_connections", "llm_effort", "TEXT NOT NULL DEFAULT 'xhigh'");
        AddColumn("metadata_connections", "llm_art_problem", "TEXT");
        AddColumn("metadata_connections", "llm_art_revision", "INTEGER NOT NULL DEFAULT 0");
        AddColumn("metadata_refresh", "recognition_calls", "INTEGER");
        AddColumn("metadata_refresh", "artwork_calls", "INTEGER");
        AddColumn("metadata_jobs", "candidates", "TEXT");
        AddColumn("metadata_jobs", "match_issue", "TEXT");
        AddColumn("metadata_jobs", "lookup_version", "INTEGER NOT NULL DEFAULT 1");
        AddColumn("metadata_jobs", "translation", "TEXT");
        AddColumn("metadata_jobs", "manual", "INTEGER NOT NULL DEFAULT 0");
        AddColumn("metadata_jobs", "duration_ms", "INTEGER");
        AddColumn("metadata_jobs", "llm_outcome", "TEXT");
        AddColumn("artwork_jobs", "manual_utc", "INTEGER");
        AddColumn("artwork_jobs", "improve_stage", "TEXT");
        AddColumn("artwork_jobs", "improve_manual", "INTEGER NOT NULL DEFAULT 0");
        AddColumn("artwork_jobs", "improve_retry_utc", "INTEGER");
        AddColumn("artwork_jobs", "improve_failures", "INTEGER NOT NULL DEFAULT 0");
        command.CommandText = """
            CREATE INDEX IF NOT EXISTS artwork_improve ON artwork_jobs(improve_stage, title_id)
                WHERE improve_stage IN ('Backdrop', 'Logo');
            """;
        command.ExecuteNonQuery();
        AddColumn("artwork_jobs", "selection_version", "INTEGER NOT NULL DEFAULT 1");
        AddColumn("artwork_files", "tmdb_image", "INTEGER");
        // Расширение поиска не отменяет проверенных карточек и их сроков.
        // Подбираем старые отказы один раз, даже если срок повтора не задан.
        command.CommandText = """
            -- При ручном обновлении старый отказ КП мог сбросить дату уже
            -- назначенного повтора TMDB. Действующие сроки не сокращаем.
            UPDATE metadata_jobs AS j SET next_attempt_utc = 0, lookup_version = $version
            WHERE j.provider = $tmdb AND j.kind = 'Title' AND j.lookup_version < 6
              AND j.status IN ('Pending','Retry') AND j.next_attempt_utc IS NULL AND j.reason IS NOT 'Covered'
              AND NOT EXISTS (SELECT 1 FROM metadata_links l WHERE l.title_id = j.title_id)
              AND EXISTS (SELECT 1 FROM metadata_jobs p JOIN titles t ON t.id = p.title_id
                  WHERE p.title_id = j.title_id AND t.kind = 'Movie' AND t.year IS NOT NULL
                    AND p.provider IN ($pk, $ku) AND p.kind = 'Title' AND p.lookup_version < 6
                    AND p.reason = 'Ambiguous' AND (p.match_issue IS NULL OR p.match_issue = 'MultipleCandidates'));
            UPDATE metadata_jobs SET status = 'Pending', reason = NULL, match_issue = NULL, candidates = NULL,
                next_attempt_utc = 0, lookup_version = $version
            WHERE kind = 'Title' AND status = 'NoMatch' AND lookup_version < $version
              AND ((provider IN ($pk, $ku) AND lookup_version < 2)
                  OR (provider = $tmdb AND lookup_version < 5 AND reason = 'Ambiguous' AND match_issue = 'Confirmation'
                      AND EXISTS (SELECT 1 FROM titles t WHERE t.id = metadata_jobs.title_id
                          AND t.year IS NULL AND (t.kind = 'Movie' OR (t.kind = 'Series' AND metadata_jobs.lookup_version < 4))))
                  OR (lookup_version < 6 AND provider IN ($tmdb, $pk, $ku)
                      AND (match_issue = 'MultipleCandidates' OR (reason = 'Ambiguous' AND match_issue IS NULL))
                      AND EXISTS (SELECT 1 FROM titles t WHERE t.id = metadata_jobs.title_id
                          AND t.kind = 'Movie' AND t.year IS NOT NULL))
                  OR (provider = $tmdb AND lookup_version < 3 AND reason = 'Ambiguous' AND match_issue = 'IncompleteSearch'
                      AND EXISTS (SELECT 1 FROM titles t WHERE t.id = metadata_jobs.title_id
                          AND t.kind = 'Movie' AND t.year IS NULL)))
              AND NOT EXISTS (
                  SELECT 1 FROM metadata_links l WHERE l.title_id = metadata_jobs.title_id)
            """;
        command.Parameters.AddWithValue("$version", MovieLookup.LookupVersion);
        command.Parameters.AddWithValue("$pk", MovieLookup.PK);
        command.Parameters.AddWithValue("$ku", MovieLookup.KU);
        command.Parameters.AddWithValue("$tmdb", TmdbLookup.Source);
        command.ExecuteNonQuery();
        // В 5.6 для файлов с повторяющейся подписью остался стандартный
        // сезон без проверки групп. Дочитаем только группы, не сбрасывая
        // сам сезон, карточку и сроки повтора после сетевой ошибки.
        command.CommandText = """
            UPDATE metadata_jobs SET status = 'Pending', next_attempt_utc = 0, reason = NULL
            WHERE provider = $tmdb AND kind = 'Season' AND status = 'Ready'
              AND EXISTS (
                  SELECT 1 FROM metadata_seasons s JOIN metadata_series r USING (title_id, provider)
                  WHERE s.title_id = metadata_jobs.title_id AND s.provider = $tmdb
                    AND s.season = metadata_jobs.season
                    AND json_extract(s.snapshot, '$.IncompleteOrders') = 1
                    AND json_array_length(r.info, '$.Groups') BETWEEN 1 AND 4)
            """;
        command.ExecuteNonQuery();
        // Пересматриваем только графику карточек. Сохраняем сроки повтора
        // после ошибок и пригодные файлы до успешной замены.
        command.CommandText = """
            UPDATE artwork_jobs SET next_utc = 0
            WHERE season = -1 AND failures = 0 AND next_utc > 0 AND (
                (selection_version < $backdrop AND (EXISTS (
                    SELECT 1 FROM metadata_connections WHERE provider = $pk AND enabled)
                    OR title_id IN (SELECT title_id FROM artwork_files WHERE role = 'Backdrop' AND provider = $ku)))
                OR (selection_version < $artwork AND EXISTS (
                    SELECT 1 FROM metadata_connections WHERE provider = $tmdb AND enabled)
                    AND title_id IN (SELECT a.title_id FROM artwork_files a JOIN titles t ON t.id = a.title_id
                        WHERE t.kind = 'Series' AND a.season = -1 AND a.role = 'Poster'))
                OR title_id IN (
                    SELECT title_id FROM artwork_files WHERE role = 'Backdrop'
                      AND (width < $width OR height < $height OR file_key = $placeholder))
                OR title_id IN (
                    SELECT g.title_id FROM artwork_galleries g
                    WHERE g.provider = $tmdb AND g.season = -1 AND json_array_length(g.candidates) > 0
                      AND json_extract(g.candidates, '$[0].Primary') IS NULL));
            DELETE FROM artwork_files WHERE role = 'Backdrop'
              AND (width < $width OR height < $height OR file_key = $placeholder);
            """;
        command.Parameters.AddWithValue("$backdrop", MetadataStore.BackdropVersion);
        command.Parameters.AddWithValue("$artwork", MetadataStore.ArtworkVersion);
        command.Parameters.AddWithValue("$width", ArtworkCandidate.BackdropWidth);
        command.Parameters.AddWithValue("$height", ArtworkCandidate.BackdropHeight);
        command.Parameters.AddWithValue("$placeholder", ArtworkCache.KinopoiskBackdropPlaceholder);
        command.ExecuteNonQuery();
        MetadataStore.UpgradeEpisodeNames(command);
        transaction.Commit();
        Posters = new PosterCache(this.dataDirectory);
        Artwork = new ArtworkCache(this.dataDirectory);
        Posters.Prune(this);

        bool AddColumn(string table, string column, string type)
        {
            command.CommandText = $"SELECT 1 FROM pragma_table_info('{table}') WHERE name = '{column}'";
            if (command.ExecuteScalar() is not null)
                return false;
            command.CommandText = $"ALTER TABLE {table} ADD COLUMN {column} {type}";
            command.ExecuteNonQuery();
            return true;
        }
    }

    internal SqliteConnection Open()
    {
        var db = new SqliteConnection(connectionString);
        db.Open();
        return db;
    }

    public IReadOnlyList<MediaFolder> List()
    {
        using var db = Open();
        return ReadFolders(db);
    }

    internal int ScanIntervalHours
    {
        get
        {
            using var db = Open();
            using var command = db.CreateCommand();
            command.CommandText = "SELECT interval_hours FROM scan_settings WHERE id = 1";
            return Convert.ToInt32(command.ExecuteScalar());
        }
        set
        {
            using var db = Open();
            using var command = db.CreateCommand();
            command.CommandText = "UPDATE scan_settings SET interval_hours = $hours WHERE id = 1";
            command.Parameters.AddWithValue("$hours", value);
            command.ExecuteNonQuery();
        }
    }

    private static List<MediaFolder> ReadFolders(SqliteConnection db, SqliteTransaction? transaction = null)
    {
        using var command = db.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "SELECT id, path, enabled FROM media_folders ORDER BY id";
        using var rows = command.ExecuteReader();
        var result = new List<MediaFolder>();
        while (rows.Read())
            result.Add(new MediaFolder(rows.GetInt64(0), rows.GetString(1), rows.GetBoolean(2)));
        return result;
    }

    public string? Add(string? input) => Add(input, out _);

    internal string? Add(string? input, out long id)
    {
        id = 0;
        var path = MediaFolder.Normalize(input);
        if (path is null)
            return "Укажите полный путь к папке на локальном диске. Добавить диск целиком нельзя.";
        if (MediaFolder.Overlap(dataDirectory, path))
            return "Выберите папку, которая не пересекается с данными Cinplex.";
        if (!MediaFolder.CanUse(path))
            return "Папка недоступна. Проверьте путь и подключение диска. Ссылки и сетевые папки не поддерживаются.";

        using var db = Open();
        // SQLite NOCASE не учитывает регистр кириллицы. Сравниваем в одной транзакции с записью.
        using var transaction = db.BeginTransaction(deferred: false);
        foreach (var folder in ReadFolders(db, transaction))
        {
            if (folder.Path.Equals(path, StringComparison.OrdinalIgnoreCase))
                return "Эта папка уже есть в списке.";
            if (MediaFolder.Overlap(folder.Path, path))
                return $"Папки не должны быть вложены друг в друга. В списке уже есть «{folder.Path}».";
        }

        using var command = db.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = "INSERT INTO media_folders (path) VALUES ($path) RETURNING id";
        command.Parameters.AddWithValue("$path", path);
        id = (long)command.ExecuteScalar()!;
        transaction.Commit();
        return null;
    }

    public void SetEnabled(long id, bool enabled) => ChangeSource(id, enabled);

    public void Remove(long id) => ChangeSource(id, null);

    private void ChangeSource(long id, bool? enabled)
    {
        using var db = Open();
        using var transaction = db.BeginTransaction();
        var catalog = new CatalogWriter(transaction);
        catalog.IncludeSource(id);
        using var command = db.CreateCommand();
        command.Transaction = transaction;
        command.CommandText = enabled is null ? "DELETE FROM media_folders WHERE id = $id" :
            """
            UPDATE media_folders SET enabled = $enabled, analysis_generation = analysis_generation + 1
            WHERE id = $id AND enabled <> $enabled
            """;
        if (enabled is not null)
            command.Parameters.AddWithValue("$enabled", enabled);
        command.Parameters.AddWithValue("$id", id);
        var changed = command.ExecuteNonQuery() > 0;
        if (changed)
            catalog.Reconcile();
        transaction.Commit();
        if (changed && enabled != true)
            StopTransfers(id);
        NotifyCatalog();
    }
}
