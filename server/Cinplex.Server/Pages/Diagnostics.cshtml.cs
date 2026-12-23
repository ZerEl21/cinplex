using System.Diagnostics;
using Cinplex.Server.Home;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Cinplex.Server.Pages;

public sealed class DiagnosticsModel : PageModel
{
    internal ReportBook Book => HttpContext.RequestServices.GetRequiredService<HomeNetwork>().Reports;
    internal string? Error { get; private set; }

    public IActionResult OnPost([FromForm] string action)
    {
        try
        {
            switch (action)
            {
                case "start":
                    Book.Local.Start();
                    break;
                case "stop":
                    Book.Local.Flush(true);
                    break;
                case "save":
                case "recent":
                    var name = Book.Archive.Save(Book.Machine, Book.Local.Snapshot(action == "save"));
                    return RedirectToPage(new { saved = name });
                case "discard":
                    Book.Local.Discard();
                    break;
                case "open":
                    Directory.CreateDirectory(Book.Archive.DirectoryPath);
                    Process.Start(new ProcessStartInfo(Book.Archive.DirectoryPath) { UseShellExecute = true });
                    break;
                default:
                    return BadRequest();
            }
            return RedirectToPage();
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or System.ComponentModel.Win32Exception)
        {
            Error = "Не удалось выполнить действие. Проверьте доступ к папке отчётов и свободное место.";
            return Page();
        }
    }
}
