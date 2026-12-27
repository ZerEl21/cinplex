using System.Globalization;
using Cinplex.Server.BluRay;
using Cinplex.Server.Library;
using Cinplex.Server.Probe;
using Microsoft.AspNetCore.Mvc;

namespace Cinplex.Server.Pages;

public sealed class VideosModel(ScanQueue scans, LibraryStore library) : LibraryPage
{
    public IReadOnlyList<LibrarySource> Sources { get; private set; } = [];
    public LibrarySource? Current { get; private set; }
    public DirectoryView? Tree { get; private set; }
    public long Revision { get; private set; }
    internal Playlist? Preview { get; private set; }
    internal long? SelectedVideo { get; private set; }
    internal long? Episode { get; private set; }
    internal override string? ResultAnchor => SelectedVideo is long video ? $"file-{video}" :
        Tree?.Trail[^1].Kind == EntryKind.BluRay ? $"file-{Tree.Trail[^1].Id}" : null;
    internal bool SelectionChanged { get; private set; }

    public IActionResult OnGet(long? source, long? directory, string? playlist = null, long? video = null, long? episode = null)
    {
        Revision = scans.Revision;
        Sources = scans.Sources().Where(item => item.Folder.Enabled).ToList();
        if (!ModelState.IsValid || (source is null && (directory is not null || video is not null)))
            return NotFound();
        if (source is null)
            return Page();

        Current = Sources.SingleOrDefault(item => item.Folder.Id == source);
        if (Current is null)
            return NotFound();

        Tree = library.Browse(source.Value, directory, video, episode);
        SelectedVideo = Tree?.Children.FirstOrDefault(e => !e.IsDirectory && e.Id == video)?.Id;
        Episode = episode;
        if (playlist is not null)
            Preview = Tree?.Disc?.Analysis.Playlists.FirstOrDefault(p => p.Number == playlist);
        return Tree is null && directory is not null ? NotFound() : Page();
    }

    public IActionResult OnPostChoose(long source, long directory, string number, string key) =>
        SaveChoice(source, directory, number, key);

    public IActionResult OnPostAutomatic(long source, long directory) =>
        SaveChoice(source, directory, null, null);

    private IActionResult SaveChoice(long source, long directory, string? number, string? key)
    {
        if (!ModelState.IsValid)
            return BadRequest();
        if (library.SetPlaylist(source, directory, number, key, path => scans.Schedule(source, path)))
        {
            return RedirectToPage("/Videos", null, new { source, directory }, "disc");
        }

        SelectionChanged = true;
        Response.StatusCode = StatusCodes.Status409Conflict;
        return OnGet(source, directory);
    }

    private static readonly CultureInfo Russian = CultureInfo.GetCultureInfo("ru-RU");

    internal static string Rate(long? bits) => bits switch
    {
        null => "—",
        >= 1_000_000 => (bits.Value / 1_000_000d).ToString("0.##", Russian) + " Мбит/с",
        >= 1000 => (bits.Value / 1000d).ToString("0.#", Russian) + " кбит/с",
        _ => $"{bits} бит/с"
    };

    internal static string FrameRate(double? fps) => fps?.ToString("0.###", Russian) ?? "—";

    internal static string Language(string? code) => code?.ToLowerInvariant() switch
    {
        null or "und" => "—",
        "ru" or "rus" => "Русский",
        "en" or "eng" => "Английский",
        "fr" or "fre" or "fra" => "Французский",
        "de" or "ger" or "deu" => "Немецкий",
        "it" or "ita" => "Итальянский",
        "es" or "spa" => "Испанский",
        "ja" or "jpn" => "Японский",
        "ko" or "kor" => "Корейский",
        "zh" or "chi" or "zho" => "Китайский",
        "uk" or "ukr" => "Украинский",
        "pt" or "por" => "Португальский",
        "cs" or "ces" or "cze" => "Чешский",
        "hu" or "hun" => "Венгерский",
        "pl" or "pol" => "Польский",
        "th" or "tha" => "Тайский",
        "tr" or "tur" => "Турецкий",
        "ar" or "ara" => "Арабский",
        "hr" or "hrv" => "Хорватский",
        "da" or "dan" => "Датский",
        "fi" or "fin" => "Финский",
        "el" or "ell" or "gre" => "Греческий",
        "no" or "nor" => "Норвежский",
        "ro" or "ron" or "rum" => "Румынский",
        "sv" or "swe" => "Шведский",
        _ => code
    };

    internal static string AnalysisMessage(ProbeIssue? issue, ScanStatus? status) => issue switch
    {
        ProbeIssue.Invalid => "Не удалось прочитать характеристики файла",
        ProbeIssue.Timeout => "Превышено время анализа",
        ProbeIssue.Unavailable => "Файл недоступен",
        ProbeIssue.Changed or ProbeIssue.Waiting => "Ожидаем данные файла для анализа",
        _ when status?.Analysis?.MissingTool == true => "Нет характеристик. Не удалось запустить ffprobe",
        _ => status?.Busy == true ? "Ожидает анализа" : "Нет характеристик"
    };

    public static string FileSize(long bytes)
    {
        string[] units = ["Б", "КиБ", "МиБ", "ГиБ", "ТиБ"];
        var size = (double)bytes;
        var unit = 0;
        while (size >= 1024 && unit < units.Length - 1)
        {
            size /= 1024;
            unit++;
        }
        return $"{size.ToString("0.#", Russian)} {units[unit]}";
    }

    internal static string Timestamp(long ticks) => Duration((ticks + 22) / 45);

    internal static string Duration(long ms)
    {
        var time = $"{ms / 3_600_000:00}:{ms / 60_000 % 60:00}:{ms / 1000 % 60:00}";
        return ms % 1000 == 0 ? time : $"{time}.{ms % 1000:000}";
    }

    internal static string? IssueText(PlaylistIssue? issue) => issue switch
    {
        PlaylistIssue.Invalid => "Повреждённый или неизвестный формат MPLS",
        PlaylistIssue.Unreadable => "Не удалось прочитать MPLS",
        PlaylistIssue.Unsupported => "Не поддерживается порядок воспроизведения или стоп-кадр",
        PlaylistIssue.NoVideo => "Нет основной видеодорожки",
        PlaylistIssue.MissingClip => "Отсутствует или пуст файл M2TS",
        PlaylistIssue.OutsideClip => "Границы не совпадают с данными CLPI",
        _ => null
    };
}
