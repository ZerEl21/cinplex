using Cinplex.Server.Library;
using Cinplex.Server.Metadata;
using Cinplex.Server.Sources;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Cinplex.Server.Pages;

public sealed class IndexModel(FolderStore store, ScanQueue scans, PickFolder pickFolder) : PageModel
{
    [BindProperty]
    public string? FolderPath { get; set; }
    public string? Error { get; private set; }
    public int IntervalHours => scans.IntervalHours;
    public string? IntervalError { get; private set; }
    public long Revision { get; private set; }
    public IReadOnlyList<LibrarySource> Sources { get; private set; } = [];
    internal RefreshProgress Refresh { get; private set; } = null!;
    internal bool NothingToRefresh { get; private set; }

    public void OnGet()
    {
        Revision = scans.Revision;
        Sources = scans.Sources();
        Refresh = new MetadataStore(store, "").Progress();
    }

    public IActionResult OnPostRefreshMetadata()
    {
        if (new MetadataStore(store, "").RequestRefresh())
        {
            scans.Changed();
            return RedirectToPage();
        }
        OnGet();
        NothingToRefresh = Refresh.Connected && !Refresh.Busy;
        return Page();
    }

    public IActionResult OnPostInterval(int hours)
    {
        if (!ModelState.IsValid || hours is < 1 or > 168)
        {
            IntervalError = "Укажите целое число часов от 1 до 168.";
            OnGet();
            return Page();
        }
        scans.IntervalHours = hours;
        return RedirectToPage();
    }

    public IActionResult OnPostScan()
    {
        scans.Schedule();
        return RedirectToPage();
    }

    public async Task<IActionResult> OnPostBrowseAsync(CancellationToken token)
    {
        FolderPath = await pickFolder(token) ?? FolderPath;
        ModelState.Clear();
        OnGet();
        return Page();
    }

    public IActionResult OnPostAdd()
    {
        Error = store.Add(FolderPath, out var id);
        if (Error is null)
        {
            scans.Schedule(id);
            return RedirectToPage();
        }

        OnGet();
        return Page();
    }

    public IActionResult OnPostSetEnabled(long id, bool enabled)
    {
        store.SetEnabled(id, enabled);
        if (enabled)
            scans.Schedule(id);
        else
            scans.Cancel(id);
        return RedirectToPage();
    }

    public IActionResult OnPostRemove(long id)
    {
        store.Remove(id);
        scans.Cancel(id);
        return RedirectToPage();
    }
}
