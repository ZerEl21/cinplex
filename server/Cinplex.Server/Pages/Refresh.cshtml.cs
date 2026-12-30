using Cinplex.Server.Library;
using Cinplex.Server.Metadata;
using Cinplex.Server.Sources;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Cinplex.Server.Pages;

public sealed class RefreshModel(FolderStore folders, ScanQueue scans) : PageModel
{
    internal RefreshProgress Progress { get; private set; } = null!;
    internal LibrarySource[] Sources { get; private set; } = [];
    internal bool NothingToRefresh { get; private set; }
    internal bool UsesLlm => HttpContext.RequestServices.GetRequiredService<MovieConnections>().Llm.Revision.HasValue;
    internal bool ImprovesArtwork => HttpContext.RequestServices.GetRequiredService<MovieConnections>().Llm.ArtworkRevision.HasValue;

    public void OnGet()
    {
        Sources = scans.Sources().Where(s => s.Folder.Enabled).ToArray();
        Progress = new MetadataStore(folders, "").Progress();
    }

    public IActionResult OnPostScan()
    {
        scans.Schedule(refreshUnmatched: true);
        return RedirectToPage();
    }

    public IActionResult OnPostRefreshMetadata()
    {
        if (new MetadataStore(folders, "").RequestRefresh())
        {
            scans.Changed();
            return RedirectToPage();
        }
        OnGet();
        NothingToRefresh = Progress.Connected && !Progress.Busy;
        return Page();
    }
}
