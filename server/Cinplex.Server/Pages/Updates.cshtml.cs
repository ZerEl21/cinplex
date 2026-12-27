using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Cinplex.Server.Pages;

public sealed class UpdatesModel : PageModel
{
    internal ServerUpdates? Updates => HttpContext.RequestServices.GetService<ServerUpdates>();

    public IActionResult OnPostUpdateMode([FromForm] string mode)
    {
        if (Updates == null)
            return NotFound();
        if (!Enum.TryParse<UpdateMode>(mode, out var value) || !Enum.IsDefined(value) || mode != value.ToString())
            return BadRequest();
        if (!Updates.SetMode(value))
            return Redirect("/settings/updates?updated=update-error");
        return Redirect("/settings/updates?updated=updates");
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
}
