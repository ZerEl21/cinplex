using Cinplex.Server.Sources;

namespace Cinplex.Server.Tests;

[TestClass]
public sealed class FolderStoreTests
{
    [TestMethod]
    public void ChangesSurviveRestartAndLeaveFilesUntouched()
    {
        using var folders = new TestFolders();
        var source = folders.Create("Мои фильмы");
        var original = Path.Combine(source, "Проба.mkv");
        File.WriteAllText(original, "synthetic");
        var store = new FolderStore(folders.Data);
        Assert.IsNull(store.Add($"\"{source}\\\""));
        var item = store.List().Single();
        Assert.AreEqual(source, item.Path);
        Assert.IsTrue(item.Available);
        store.SetEnabled(item.Id, false);

        var restarted = new FolderStore(folders.Data);
        var disabled = restarted.List().Single();
        Assert.IsFalse(disabled.Enabled);
        Assert.AreEqual(item.Id, disabled.Id);
        restarted.SetEnabled(item.Id, true);
        Assert.IsTrue(restarted.List().Single().Available);
        restarted.Remove(item.Id);
        Assert.IsEmpty(store.List());
        Assert.AreEqual("synthetic", File.ReadAllText(original));
    }

    [TestMethod]
    public void DuplicatesAndOverlapsAreRejectedButSimilarNamesAreIndependent()
    {
        using var folders = new TestFolders();
        var parent = folders.Create("Видео");
        var child = folders.Create(@"Видео\Фильмы");
        var similar = folders.Create("Видео 2");
        var store = new FolderStore(folders.Data);
        Assert.IsNull(store.Add(parent));
        Assert.IsNotNull(store.Add(parent.ToUpperInvariant()));
        Assert.IsNotNull(store.Add(child + @"\.."));
        Assert.IsNotNull(store.Add(child));
        Assert.IsNull(store.Add(similar));
        Assert.AreEqual(2, store.List().Count);
        store.Remove(store.List()[0].Id);
        Assert.IsNull(store.Add(child));
        Assert.IsNotNull(store.Add(parent));
    }

    [TestMethod]
    public void MissingFolderKeepsIdentityUntilItReturns()
    {
        using var folders = new TestFolders();
        var path = folders.Create("Видео");
        var store = new FolderStore(folders.Data);
        Assert.IsNull(store.Add(path));
        var initial = store.List().Single();
        Directory.Delete(path);
        var missing = store.List().Single();
        Assert.IsTrue(missing.Enabled);
        Assert.IsFalse(missing.Available);
        folders.Create("Видео");
        var restored = store.List().Single();
        Assert.AreEqual(initial.Id, restored.Id);
        Assert.IsTrue(restored.Available);
    }

    [TestMethod]
    public void InvalidUnavailableAndInternalPathsAreRejected()
    {
        using var folders = new TestFolders();
        var store = new FolderStore(folders.Data);
        var file = Path.Combine(folders.Create("Тест"), "video.mkv");
        File.WriteAllText(file, "synthetic");
        string?[] paths = [null, "", @"..\folder", @"C:folder", @"C:\", @"\\host\share", @"\\?\C:\",
            file, folders.Data, Directory.GetParent(folders.Data)!.FullName, Path.Combine(file, "missing")];
        foreach (var path in paths)
            Assert.IsNotNull(store.Add(path), path);
        Assert.IsEmpty(store.List());
    }

    [TestMethod]
    public void DriveAndDirectoryBoundariesAreDistinct()
    {
        Assert.IsFalse(MediaFolder.Overlap(@"D:\Видео", @"E:\Видео"));
        Assert.IsFalse(MediaFolder.Overlap(@"D:\Видео", @"D:\Видео2"));
        Assert.IsTrue(MediaFolder.Overlap(@"D:\Видео", @"d:\видео\Фильм"));
    }
}
