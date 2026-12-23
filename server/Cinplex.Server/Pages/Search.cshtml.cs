using Cinplex.Server.Library;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.RazorPages;

namespace Cinplex.Server.Pages;

public abstract class LibraryPage : PageModel
{
    [BindProperty(Name = "q", SupportsGet = true)]
    public string? SearchTerm { get; set; }
    internal virtual string? ResultAnchor => null;
}

public sealed class SearchModel(ScanQueue scans, LibraryStore library) : LibraryPage
{
    internal long Revision { get; private set; }
    internal LibraryMatches Results { get; private set; } = new([], [], []);

    public void OnGet()
    {
        Revision = scans.Revision;
        if (SearchTerm != null)
            Results = library.Search(SearchTerm);
    }
}
