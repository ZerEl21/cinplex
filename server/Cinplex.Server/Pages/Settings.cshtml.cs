using Cinplex.Server.Library;
using Cinplex.Server.Metadata;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Cinplex.Server.Pages;

public sealed class SettingsModel : PageModel
{
    private MovieConnections Connections => HttpContext.RequestServices.GetRequiredService<MovieConnections>();
    internal Metadata.ConnectionInfo[] Services => [Connections.Primary.Info, Connections.Backup.Info];
    internal Metadata.ConnectionInfo Tmdb => Connections.Tmdb.Info;
    internal string? TmdbApiAddress => Connections.Tmdb.TmdbApiAddress;
    internal (string? Url, bool Saved) TmdbImagesAddress => Connections.Images.PanelAddress;
    internal bool UseTranslations => Connections.Translations.Enabled;
    internal string? ErrorFor { get; private set; }
    internal string? Error { get; private set; }
    internal ServerUpdates? Updates => HttpContext.RequestServices.GetService<ServerUpdates>();

    public IActionResult OnPostUpdateMode([FromForm] string mode)
    {
        if (Updates == null)
            return NotFound();
        if (!Enum.TryParse<UpdateMode>(mode, out var value) || !Enum.IsDefined(value) || mode != value.ToString())
            return BadRequest();
        if (!Updates.SetMode(value))
            return Redirect("/settings?updated=update-error#updates");
        return Redirect("/settings?updated=updates#updates");
    }

    public async Task<IActionResult> OnPostUpdateAsync([FromForm] string? version, CancellationToken token)
    {
        var updates = Updates;
        if (updates == null)
            return NotFound();
        var result = await updates.RequestAsync(version, token);
        if (result.Installing)
            Response.OnCompleted(updates.ExitAfterResponse);
        return new JsonResult(result);
    }

    internal static string Message(Problem problem) => problem switch
    {
        Problem.Key => "Проверьте API-ключ. Сервис не принял его.",
        Problem.Forbidden => "Сервис отказал в доступе. Проверьте подключение и статус аккаунта.",
        Problem.Unreadable => "Windows не удалось прочитать или сохранить ключ. Введите его заново.",
        Problem.Daily => "Исчерпан дневной лимит запросов.",
        Problem.Limit => "Лимит запросов исчерпан. Проверьте остаток в профиле сервиса.",
        Problem.Total => "Исчерпан общий лимит. Проверьте условия доступа в профиле сервиса.",
        Problem.Rate => "Сервис временно ограничил частоту запросов.",
        Problem.Offline => "Не удалось подключиться к сервису. Повторите попытку позже.",
        Problem.Timeout => "Сервис не ответил вовремя. Повторите проверку позже.",
        Problem.ServiceUnavailable => "На стороне сервиса произошла ошибка. Повторите проверку позже.",
        Problem.Cache => "Сервис запретил сохранение ответа. Пока доступны локальные сведения.",
        Problem.Changed => "Подключение изменилось. Повторите действие.",
        Problem.Address => "Проверьте полный HTTPS-адрес. Укажите корень без версии API, t/p, параметров и фрагмента.",
        Problem.Missing => "Проверьте маршрут и доступность контрольного файла.",
        _ => "Не удалось проверить ответ сервиса."
    };

    public async Task<IActionResult> OnPostAsync([FromForm] string provider, [FromForm] string action,
        [FromForm] string? key, CancellationToken token, [FromForm] string? address = null)
    {
        if (provider == TmdbImages.Source && action is "images" or "defaultImages")
        {
            var problem = await Connections.Images.CheckAsync(action == "defaultImages" ? TmdbRoutes.Images : address?.Trim(), token);
            ModelState.Clear();
            if (problem.HasValue)
            {
                ErrorFor = provider;
                Error = Message(problem.Value) + " Адрес изображений остался без изменений.";
                return Page();
            }
            return RedirectToPage(new { updated = provider });
        }
        if (provider == TranslationLookup.Source && action is "enable" or "disable")
        {
            Connections.Translations.SetEnabled(action == "enable");
            return RedirectToPage(new { updated = provider });
        }
        if (Connections.Find(provider) is not { } service)
            return BadRequest();

        if (action == "show")
        {
            if (service.ReadKeyForPanel() is not { } savedKey)
                return NotFound();
            return Content(savedKey, "text/plain; charset=utf-8");
        }

        var apiAddress = provider == TmdbLookup.Source && action is "saveApi" or "defaultApi";
        if (action is "check" or "save" || apiAddress)
        {
            // При первом подключении проверяем токен и маршрут вместе.
            // После сохранения каждая форма меняет только своё значение.
            var first = provider == TmdbLookup.Source && !service.Info.Saved;
            var needsKey = action == "save" || apiAddress && first;
            var inline = needsKey && Request.Headers.Accept == "application/json";
            var root = action switch
            {
                "defaultApi" => TmdbRoutes.Api,
                "saveApi" => address?.Trim() ?? service.TmdbApiAddress,
                "save" when first => address?.Trim(),
                _ => null
            };
            var problem = needsKey && string.IsNullOrWhiteSpace(key)
                ? Problem.Key : await service.CheckAsync(needsKey ? key?.Trim() : null, token, root);
            ModelState.Clear();
            if (problem.HasValue)
            {
                ErrorFor = apiAddress ? "tmdb-api" : provider;
                Error = Message(problem.Value);
                if (apiAddress && service.Info.Saved)
                    Error += " Адрес API остался без изменений.";
                else if (action == "save" && service.Info.Saved)
                    Error += " Прежний ключ сохранён.";
                if (inline)
                    return new JsonResult(new { error = Error });
                return Page();
            }
            if (inline)
                return new JsonResult(new { updated = apiAddress ? "tmdb-api" : provider });
        }
        else if (action is not ("disable" or "enable" or "remove") ||
            !service.Toggle(action == "enable", action == "remove"))
            return BadRequest();
        return RedirectToPage(new { updated = apiAddress ? "tmdb-api" : provider });
    }
}
