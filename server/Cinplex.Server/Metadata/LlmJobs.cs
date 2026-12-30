using Cinplex.Server.Library;
using Cinplex.Server.Recognition;
using Microsoft.Data.Sqlite;

namespace Cinplex.Server.Metadata;

internal sealed record LlmAttempt(string Run, long Generation, long TmdbRevision, long Revision,
    string? Issue, LlmEvidence[] Evidence);
internal sealed record LlmEvidence(string Source, string? Name, string? Edition, string? Abbreviation,
    string? SourceText, long? Minutes);
internal sealed record LlmSkipped(string Reason) : MetadataResult;

internal sealed partial class MetadataStore
{
    // После полного обновления даём прежнему отказу ещё одну попытку.
    // Общая граница времени для всех корней не даёт повторить один сериал дважды.
    internal void RetryUnmatched(long source, DateTime started)
    {
        using var db = folders.Open();
        using var command = db.CreateCommand();
        Prepare(command, """
            UPDATE metadata_jobs SET llm_outcome = NULL
            WHERE provider = 'tmdb' AND kind = 'Title' AND status = 'NoMatch' AND last_attempt_utc < $started
              AND llm_outcome IN ('Sent','Error','Other','Unknown','Rejected')
              AND EXISTS (SELECT 1 FROM metadata_connections WHERE provider = 'llm' AND enabled AND llm_recognition)
              AND NOT EXISTS (SELECT 1 FROM metadata_links l WHERE l.title_id = metadata_jobs.title_id)
              AND title_id IN (SELECT t.id

            """ + LibraryStore.ActiveLinks + """
                WHERE e.source_id = $source AND c.role <> 'Extra' AND c.ordinal = 0 AND r.present)
            """, ("$source", source), ("$started", started.Ticks));
        if (command.ExecuteNonQuery() != 0)
            folders.NotifyCatalog();
    }

    // У отказов без срока повтора тоже есть шанс после первого включения.
    // При неоднозначности TMDB обычная очередь сама блокирует запасные API.
    // В остальных случаях ждём их ответов и применимого поиска перевода.
    private const string AssistanceDue = ActiveTitle + """
          AND j.status = 'NoMatch' AND NOT j.manual AND j.llm_outcome IS NULL
          AND ((j.reason = 'NoMatch' AND j.match_issue IN ('EmptySearch','Name'))
            OR (j.reason IN ('Ambiguous','Incomplete') AND j.match_issue IN ('MultipleCandidates','Confirmation','IncompleteSearch'))
            OR (j.reason IN ('Conflict','Incomplete') AND j.match_issue = 'Duration'))
          AND NOT EXISTS (SELECT 1 FROM metadata_links l WHERE l.title_id = j.title_id)
          AND NOT EXISTS (
              SELECT 1 FROM metadata_jobs p JOIN metadata_connections c ON c.provider = p.provider AND c.enabled
              WHERE p.title_id = j.title_id AND p.kind = 'Title' AND p.provider IN ('poiskkino','unofficial')
                AND (p.status IN ('Ready','Retry','Running') OR (p.reason = 'Conflict' AND p.match_issue IS NOT 'Duration')
                    OR (j.reason NOT IN ('Ambiguous','Conflict') AND p.status = 'Pending')))
          AND NOT EXISTS (
              SELECT 1 FROM metadata_jobs w WHERE w.title_id = j.title_id AND w.provider = 'wikidata'
                AND w.kind = 'Title' AND (w.status = 'Ready' OR (j.reason = 'NoMatch'
                    AND w.status IN ('Pending','Running','Retry') AND NOT EXISTS (
                        SELECT 1 FROM metadata_connections WHERE provider = 'wikidata' AND NOT enabled))))
          AND NOT EXISTS (
              SELECT 1 FROM metadata_jobs p WHERE p.title_id = j.title_id AND p.kind = 'Title' AND p.manual)

        """;

    private bool AssistanceCurrent(SqliteCommand command, long title, LlmAttempt attempt)
    {
        if (movies?.Llm.Revision != attempt.Revision)
            return false;
        Prepare(command, """
            SELECT 1 FROM metadata_connections WHERE provider = 'llm' AND enabled AND llm_recognition AND revision = $revision
              AND NOT EXISTS (SELECT 1 FROM metadata_links WHERE title_id = $id)
            """, ("$revision", attempt.Revision), ("$id", title));
        return command.ExecuteScalar() != null;
    }

    private static LlmEvidence[] LocalEvidence(SqliteCommand command, long title)
    {
        // Не сериализуем журнал. Берём только относящиеся к произведению признаки.
        Prepare(command, """
            SELECT r.decision, r.evidence, r.relative_path, json_extract(a.video, '$.DurationMs')

            """ + LibraryStore.ActiveLinks + """
            LEFT JOIN video_analysis a ON a.entry_id = e.id AND a.data_revision = e.data_revision
                AND a.size = e.size AND a.modified_utc = e.modified_utc
            WHERE t.id = $id AND c.ordinal = 0 AND c.role <> 'Extra' AND r.present AND r.asset_id = l.asset_id
            ORDER BY e.id LIMIT 24
            """, ("$id", title));
        var evidence = new HashSet<LlmEvidence>();
        using var rows = command.ExecuteReader();
        while (rows.Read())
        {
            var name = CatalogWriter.ReadName(rows.GetString(0), rows.GetString(1));
            var leaf = Path.GetFileName(rows.GetString(2));
            long? minutes = rows.IsDBNull(3) ? null : (rows.GetInt64(3) + 30_000) / 60_000;
            foreach (var part in name.Used)
            {
                var text = part.Source switch
                {
                    NameSource.File or NameSource.Disc => LlmLookup.Clean(leaf),
                    NameSource.Container => LlmLookup.Clean(part.ContainerTitle),
                    _ => null
                };
                var names = part.Titles.Select(t => t.Text).Where(LlmLookup.Safe).DefaultIfEmpty();
                foreach (var item in names)
                    if (item != null || text != null)
                        evidence.Add(new(part.Source.ToString(), item, LlmLookup.Clean(part.Edition),
                            LlmLookup.Clean(part.AbbreviatedTitle), text, part.Source == NameSource.File ? minutes : null));
            }
        }
        return evidence.Take(12).ToArray();
    }
}
