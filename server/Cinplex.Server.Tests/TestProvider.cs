using System.Collections.Concurrent;
using Cinplex.Server.Metadata;

namespace Cinplex.Server.Tests;

internal sealed class TestProvider(string name = "test") : IMetadataProvider
{
    internal static readonly MatchedTitle Match = new(new("imdb", "tt0001234"), "Проверено", "Original",
        2019, ETag: "synthetic");

    private long revision = 1;
    public string Name => name;
    public long? Revision
    {
        get
        {
            long value = Interlocked.Read(ref revision);
            return value == 0 ? null : value;
        }
        set => Interlocked.Exchange(ref revision, value ?? 0);
    }

    internal readonly ConcurrentQueue<(MetadataRequest Request, CancellationToken Token)> Calls = new();
    internal Func<MetadataRequest, CancellationToken, Task<MetadataResult>> Reply { get; set; }
        = (_, _) => Task.FromResult<MetadataResult>(Match);

    public Task<MetadataResult> FetchAsync(MetadataRequest request, CancellationToken token)
    {
        Calls.Enqueue((request, token));
        return Reply(request, token);
    }
}
