using System.Security.Cryptography;
using Cinplex.Server.Home;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;
using Microsoft.Data.Sqlite;

namespace Cinplex.Server.Pages;

internal sealed record PanelTvStatus(string Label, string Style, string Detail)
{
    internal static PanelTvStatus Read(HomeNetwork home)
    {
        if (home.Address == null)
            return home.Enabled
                ? new("ТВ недоступен", "missing", home.Status.Text)
                : new("Доступ с ТВ отключён", "off", home.Status.Text);
        if (home.Access.Current is { } invitation)
            return invitation.Code == null
                ? new("Ожидание ТВ", "waiting", "Выберите этот сервер на ТВ.")
                : new("Сверка кода", "waiting", "Сверьте четыре цифры на компьютере и ТВ.");
        return new("Доступ с ТВ включён", "ready", home.Status.Text);
    }
}

public sealed class DevicesModel : PageModel
{
    internal HomeNetwork Home => HttpContext.RequestServices.GetRequiredService<HomeNetwork>();
    internal string? Error { get; private set; }

    public async Task<IActionResult> OnPostAsync([FromForm] string action, [FromForm] string? address,
        [FromForm] Guid invitation, [FromForm] string? name, [FromForm] long device,
        [FromForm] Guid adapter, [FromForm] Guid profile)
    {
        try
        {
            switch (action)
            {
                case "firewall":
                case "private":
                    var status = Home.Status;
                    if (Home.RequestPermission == null ||
                        !(action == "firewall" && status.Action == TvAction.Firewall ||
                          action == "private" && status.Action == TvAction.Private && status.Network?.Id == profile))
                        return BadRequest();
                    Home.RequestPermission(status);
                    return RedirectToPage();
                case "enable":
                    if (await Home.StartAutomaticAsync())
                        return RedirectToPage();
                    break;
                case "choose":
                    var binding = Home.Choices.Select(c => c.Binding).FirstOrDefault(b =>
                        b.Host.ToString() == address && b.Adapter == adapter && b.Profile == profile);
                    if (binding == null)
                        return BadRequest();
                    if (await Home.StartAutomaticAsync(binding))
                        return RedirectToPage();
                    break;
                case "disable":
                    await Home.DisableAsync();
                    return RedirectToPage();
                case "invite":
                    if (Home.Access.Invite())
                        return RedirectToPage();
                    break;
                case "approve":
                    if (name != null && Home.Access.Decide(invitation, name))
                        return RedirectToPage();
                    break;
                case "cancel":
                    if (Home.Access.Decide(invitation, null))
                        return RedirectToPage();
                    break;
                case "revoke":
                    if (Home.Access.Revoke(device))
                    {
                        HttpContext.RequestServices.GetRequiredService<PlaybackGuard>().Forget(device);
                        return RedirectToPage();
                    }
                    break;
                default:
                    return BadRequest();
            }
            Error = "Запрос устарел или имя не заполнено. Проверьте состояние подключения.";
        }
        catch (Exception e) when (e is IOException or CryptographicException or SqliteException
            or System.Net.Sockets.SocketException)
        {
            Error = "Не удалось изменить доступ. Проверьте адрес, доступность порта и профиль Windows.";
        }
        return Page();
    }
}
