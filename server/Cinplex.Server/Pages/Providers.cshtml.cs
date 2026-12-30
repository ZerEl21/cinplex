using Cinplex.Server.Metadata;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Cinplex.Server.Pages;

public sealed class ProvidersModel : PageModel
{
    private MovieConnections Connections => HttpContext.RequestServices.GetRequiredService<MovieConnections>();
    internal Metadata.ConnectionInfo[] Services => Connections.Providers.Select(p => p.Info).ToArray();
    internal LlmInfo Llm => Connections.Llm.Info;
    internal bool UseTranslations => Connections.Translations.Enabled;
    internal string? ErrorFor { get; private set; }
    internal string? Error { get; private set; }
    internal Dictionary<string, Problem?> Checks { get; } = [];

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
        [FromForm] string? key, [FromForm] string? address, [FromForm] string? images,
        [FromForm] string? protocol, [FromForm] string? model, [FromForm] int limit, [FromForm] bool web,
        [FromForm] string? effort, CancellationToken token)
    {
        ModelState.Clear();
        if (provider == LlmConnection.Source)
        {
            var llm = Connections.Llm;
            if (action == "show")
                return llm.ReadKeyForPanel() is { } saved ? Content(saved, "text/plain; charset=utf-8") : NotFound();
            if (action == "check")
            {
                if (!llm.Info.Saved)
                    return BadRequest();
                Checks[provider] = await llm.CheckAsync(token);
                return Page();
            }
            if (action == "save")
            {
                Error = llm.SaveSettings(key?.Trim(), address?.Trim(), model?.Trim(), protocol, limit, web, effort ?? "xhigh");
                if (Error != null)
                {
                    ErrorFor = provider;
                    return Page();
                }
            }
            else if (action == "remove")
                llm.Remove();
            else if (action is not ("recognition-on" or "recognition-off" or "artwork-on" or "artwork-off") ||
                !llm.SetTask(action.Split('-')[0], action.EndsWith("-on", StringComparison.Ordinal)))
                return BadRequest();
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

        if (action == "check")
        {
            if (service.Info.Saved)
                Checks[provider] = await service.CheckAsync(null, token);
            if (provider == TmdbLookup.Source)
                Checks[TmdbImages.Source] = await Connections.Images.CheckAsync(null, token);
            return Checks.Count == 0 ? BadRequest() : Page();
        }

        if (action == "save")
        {
            if (service.SaveSettings(key?.Trim(), address?.Trim(), images?.Trim()) is { } problem)
            {
                ErrorFor = provider;
                Error = problem == Problem.Key ? "Введите ключ или токен без пробелов." : Message(problem);
                return Page();
            }
        }
        else if (action is not ("disable" or "enable" or "remove") ||
            !service.Toggle(action == "enable", action == "remove"))
            return BadRequest();
        return RedirectToPage(new { updated = provider });
    }
}
