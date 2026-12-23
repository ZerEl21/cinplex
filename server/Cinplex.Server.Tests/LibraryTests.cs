using Cinplex.Server.Library;
using Cinplex.Server.Sources;
using Microsoft.Data.Sqlite;

namespace Cinplex.Server.Tests;

[TestClass]
public sealed class LibraryTests
{
    [TestMethod]
    public void UpgradeKeepsExistingPathsIdsAndDisabledSources()
    {
        using var folders = new TestFolders();
        var path = folders.Create("Старое видео");
        Directory.CreateDirectory(folders.Data);
        using (var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(folders.Data, "cinplex.db"),
            Pooling = false
        }.ToString()))
        {
            db.Open();
            using var seed = db.CreateCommand();
            seed.CommandText = """
                CREATE TABLE media_folders (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    path TEXT NOT NULL UNIQUE,
                    enabled INTEGER NOT NULL DEFAULT 1 CHECK (enabled IN (0, 1))
                );
                INSERT INTO media_folders(id, path, enabled) VALUES(7, $path, 1), (12, $other, 0)
                """;
            seed.Parameters.AddWithValue("$path", path);
            seed.Parameters.AddWithValue("$other", folders.Create("Отключено"));
            seed.ExecuteNonQuery();
        }

        var store = new FolderStore(folders.Data);
        Assert.AreEqual(new MediaFolder(7, path, true), store.List()[0]);
        Assert.AreEqual(new MediaFolder(12, folders.Create("Отключено"), false), store.List()[1]);
        var library = new LibraryStore(store);
        new MediaScanner(library).Scan(store.List()[0], _ => { }, CancellationToken.None);
        var reopened = new FolderStore(folders.Data);
        CollectionAssert.AreEqual(store.List().ToArray(), reopened.List().ToArray());
        Assert.AreEqual(ScanState.Ready, new LibraryStore(reopened).Results()[7].State);
        Assert.IsNull(store.Add(folders.Create("Новая")));
        Assert.AreEqual(13L, reopened.List()[2].Id);
    }

    [TestMethod]
    public void MixedFolderHasOneDiscAndBrowsableClipsWithoutCountingThemAsFilms()
    {
        using var folders = new TestFolders();
        var root = folders.Create("Видео");
        var movie = Path.Combine(root, "Маяк (2019).MKV");
        File.WriteAllText(movie, "synthetic");
        var modified = File.GetLastWriteTimeUtc(movie);
        File.WriteAllText(Path.Combine(root, "Орбита.S01E01.mkv"), "1");
        File.WriteAllText(Path.Combine(folders.Create(@"Видео\Орбита\Сезон 1"), "Орбита.S01E02.mkv"), "2");
        File.WriteAllText(Path.Combine(folders.Create(@"Видео\Архив"), "00017.mp4"), "3");
        File.WriteAllText(Path.Combine(root, "субтитры.srt"), "skip");
        File.WriteAllText(Path.Combine(root, "фото.jpg"), "skip");
        File.WriteAllText(Path.Combine(root, "диск.iso"), "skip");
        folders.Create(@"Видео\Путешествие\CERTIFICATE");
        var disc = folders.Create(@"Видео\Путешествие\bdmv");
        File.WriteAllText(Path.Combine(disc, "INDEX.bdmv"), "index");
        File.WriteAllText(Path.Combine(folders.Create(@"Видео\Путешествие\bdmv\PLAYLIST"), "00001.mpls"), "playlist");
        var stream = folders.Create(@"Видео\Путешествие\bdmv\STREAM");
        File.WriteAllText(Path.Combine(stream, "00001.M2TS"), "a");
        File.WriteAllText(Path.Combine(stream, "00002.m2ts"), "b");

        var (store, library, source) = Setup(folders, root);
        var scanner = new MediaScanner(library);
        scanner.Scan(source, _ => { }, CancellationToken.None);
        var tree = library.Browse(source.Id)!;
        Assert.AreEqual(5, tree.Children.Count);
        Assert.IsTrue(tree.Children.Take(3).All(entry => entry.IsDirectory));
        var file = tree.Children.Single(entry => entry.Name == "Маяк (2019).MKV");
        Assert.AreEqual(9L, file.Size);
        Assert.AreEqual(modified.Ticks, file.ModifiedUtc);
        Assert.AreEqual("synthetic", File.ReadAllText(movie));
        Assert.AreEqual(modified, File.GetLastWriteTimeUtc(movie));
        var film = tree.Children.Single(entry => entry.Kind == EntryKind.BluRay);
        Assert.AreEqual("Путешествие", film.Name);
        var structure = library.Browse(source.Id, film.Id)!.Children.Single(entry => entry.Name == "bdmv");
        var streams = library.Browse(source.Id, structure.Id)!.Children.Single(entry => entry.Name == "STREAM");
        var clips = library.Browse(source.Id, streams.Id)!;
        Assert.AreEqual(4, clips.Trail.Count);
        Assert.AreEqual(2, clips.Children.Count);
        Assert.IsTrue(clips.Children.All(entry => entry.Kind == EntryKind.Clip));
        Assert.AreEqual(4, library.Results()[source.Id].Videos);
        Assert.AreEqual(1, library.Results()[source.Id].Discs);
        Assert.IsNull(library.Browse(source.Id, file.Id));
        scanner.Scan(source, _ => { }, CancellationToken.None);
        CollectionAssert.AreEqual(tree.Children.ToArray(), library.Browse(source.Id)!.Children.ToArray());
        CollectionAssert.AreEqual(clips.Children.ToArray(), library.Browse(source.Id, streams.Id)!.Children.ToArray());
        store.Remove(source.Id);
        Assert.IsEmpty(library.Results());
        using var db = store.Open();
        using var command = db.CreateCommand();
        command.CommandText = "SELECT COUNT(*) FROM media_entries";
        Assert.AreEqual(0L, command.ExecuteScalar());
        Assert.IsTrue(File.Exists(movie));
    }

    [TestMethod]
    public void UpdatesKeepIdsWhileMissingItemsDisappearAndCanReturn()
    {
        using var folders = new TestFolders();
        var root = folders.Create("Видео");
        var movie = Path.Combine(root, "ПРОБА.mkv");
        File.WriteAllText(movie, "old");
        var child = folders.Create(@"Видео\Раздел");
        var (_, library, source) = Setup(folders, root);
        var scanner = new MediaScanner(library);
        scanner.Scan(source, _ => { }, CancellationToken.None);
        var initial = library.Browse(source.Id)!.Children;
        var variant = Path.Combine(root, "проба.MKV");
        File.Move(movie, variant);
        File.WriteAllText(variant, "updated");
        Directory.Delete(child);
        File.WriteAllText(Path.Combine(root, "другое.m2ts"), "a");
        scanner.Scan(source, _ => { }, CancellationToken.None);
        var changed = library.Browse(source.Id)!.Children;
        Assert.AreEqual(2, changed.Count);
        Assert.IsTrue(changed.All(item => item.Kind == EntryKind.Video));
        var updated = changed.Single(item => item.Name == "проба.MKV");
        Assert.AreEqual(initial[1].Id, updated.Id);
        Assert.AreEqual(7L, updated.Size);
        Assert.IsNull(library.Browse(source.Id, initial[0].Id));
        File.Delete(variant);
        scanner.Scan(source, _ => { }, CancellationToken.None);
        Assert.AreEqual(1, library.Browse(source.Id)!.Children.Count);
        Directory.CreateDirectory(child);
        File.WriteAllText(variant, "updated");
        scanner.Scan(source, _ => { }, CancellationToken.None);
        var returned = library.Browse(source.Id)!.Children;
        Assert.AreEqual(initial[0].Id, returned[0].Id);
        Assert.IsTrue(returned.Any(item => item.Id == updated.Id));
    }

    [TestMethod]
    public void OfflineRetainsTreeAndDisabledSourceCannotBeBrowsedOrUpdated()
    {
        using var folders = new TestFolders();
        var root = folders.Create("Видео");
        File.WriteAllText(Path.Combine(root, "Видео.mp4"), "x");
        var (store, library, source) = Setup(folders, root);
        var scanner = new MediaScanner(library);
        scanner.Scan(source, _ => { }, CancellationToken.None);
        var original = library.Browse(source.Id)!.Children.Single();
        var offline = root + "-offline";
        Directory.Move(root, offline);
        scanner.Scan(source, _ => { }, CancellationToken.None);
        Assert.AreEqual(ScanState.Unavailable, library.Results()[source.Id].State);
        Assert.AreEqual(original, library.Browse(source.Id)!.Children.Single());
        store.SetEnabled(source.Id, false);
        Assert.IsNull(library.Browse(source.Id));
        Directory.Move(offline, root);
        Assert.ThrowsExactly<OperationCanceledException>(() => scanner.Scan(source, _ => { }, CancellationToken.None));
        store.SetEnabled(source.Id, true);
        scanner.Scan(source, _ => { }, CancellationToken.None);
        Assert.AreEqual(ScanState.Ready, library.Results()[source.Id].State);
        Assert.AreEqual(original, library.Browse(source.Id)!.Children.Single());
    }

    [TestMethod]
    public void IncompleteBranchAndInterruptedScanDoNotClearPreviousResults()
    {
        using var folders = new TestFolders();
        var root = folders.Create("Видео");
        var child = folders.Create(@"Видео\Кино_100%");
        var other = folders.Create(@"Видео\Кино_100%2");
        File.WriteAllText(Path.Combine(child, "good.mkv"), "1");
        var gone = Path.Combine(other, "gone.mkv");
        File.WriteAllText(gone, "2");
        var (_, library, source) = Setup(folders, root);
        var scanner = new MediaScanner(library);
        scanner.Scan(source, _ => { }, CancellationToken.None);
        var tree = library.Browse(source.Id)!;
        var childId = tree.Children.Single(entry => entry.Name == "Кино_100%").Id;
        var otherId = tree.Children.Single(entry => entry.Name == "Кино_100%2").Id;
        File.Delete(gone);
        using var cancellation = new CancellationTokenSource();
        Assert.ThrowsExactly<OperationCanceledException>(() =>
            scanner.Scan(source, _ => cancellation.Cancel(), cancellation.Token));
        Assert.AreEqual(1, library.Browse(source.Id, otherId)!.Children.Count);
        scanner.Scan(source, status =>
        {
            if (status.Folders == 1 && Directory.Exists(child))
                Directory.Move(child, root + "-offline");
        }, CancellationToken.None);
        Assert.AreEqual(ScanState.Partial, library.Results()[source.Id].State);
        Assert.IsTrue(library.Browse(source.Id, childId)!.Trail[^1].Unreadable);
        Assert.AreEqual("good.mkv", library.Browse(source.Id, childId)!.Children.Single().Name);
        Assert.IsEmpty(library.Browse(source.Id, otherId)!.Children);
        scanner.Scan(source, _ => { }, CancellationToken.None);
        Assert.IsNull(library.Browse(source.Id, childId));
    }

    [TestMethod]
    public void DiscAtSourceRootAndOrdinaryBdmvDirectoryAreDistinct()
    {
        using var folders = new TestFolders();
        var root = folders.Create("Диск");
        var bdmv = folders.Create(@"Диск\BDMV");
        File.WriteAllText(Path.Combine(bdmv, "видео.m2ts"), "video");
        var (store, library, source) = Setup(folders, root);
        var scanner = new MediaScanner(library);
        scanner.Scan(source, _ => { }, CancellationToken.None);
        var ordinary = library.Browse(source.Id)!;
        Assert.AreEqual(EntryKind.Folder, ordinary.Trail.Single().Kind);
        Assert.AreEqual(1, library.Results()[source.Id].Videos);
        File.WriteAllText(Path.Combine(bdmv, "index.bdmv"), "index");
        scanner.Scan(source, _ => { }, CancellationToken.None);
        var disc = library.Browse(source.Id)!;
        Assert.AreEqual(ordinary.Trail.Single().Id, disc.Trail.Single().Id);
        Assert.AreEqual(EntryKind.BluRay, disc.Trail.Single().Kind);
        Assert.AreEqual(0, library.Results()[source.Id].Videos);
        Assert.AreEqual(1, library.Results()[source.Id].Discs);
        store.Remove(source.Id);
        Assert.IsNull(store.Add(bdmv));
        var direct = store.List().Single();
        scanner.Scan(direct, _ => { }, CancellationToken.None);
        var tree = library.Browse(direct.Id)!;
        Assert.AreEqual(EntryKind.BluRay, tree.Trail.Single().Kind);
        Assert.AreEqual(EntryKind.Clip, tree.Children.Single().Kind);
    }

    [TestMethod]
    public void BatchesCanBeReadDuringScanAndRemovingSourceStopsPublication()
    {
        using var folders = new TestFolders();
        var root = folders.Create("Видео");
        for (var i = 0; i < 300; i++)
            File.WriteAllText(Path.Combine(root, $"{i}.mkv"), "test");
        var (store, library, source) = Setup(folders, root);
        var scanner = new MediaScanner(library);
        var observed = false;
        scanner.Scan(source, status =>
        {
            if (status.Videos is > 0 and < 300)
            {
                Assert.AreEqual(status.Videos, library.Browse(source.Id)!.Children.Count);
                observed = true;
            }
        }, CancellationToken.None);
        Assert.IsTrue(observed);
        Assert.AreEqual(300, library.Browse(source.Id)!.Children.Count);
        Assert.ThrowsExactly<OperationCanceledException>(() => scanner.Scan(source,
            _ => store.Remove(source.Id), CancellationToken.None));
        Assert.IsNull(library.Browse(source.Id));
        Assert.IsEmpty(library.Results());
    }

    private static (FolderStore, LibraryStore, MediaFolder) Setup(TestFolders folders, string root)
    {
        var store = new FolderStore(folders.Data);
        Assert.IsNull(store.Add(root));
        return (store, new LibraryStore(store), store.List().Single());
    }
}
