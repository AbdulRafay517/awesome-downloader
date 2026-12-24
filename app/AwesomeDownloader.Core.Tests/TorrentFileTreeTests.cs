using AwesomeDownloader.Core;

namespace AwesomeDownloader.Core.Tests;

public class TorrentFileTreeTests
{
    // extras\art\cover.jpg (10), extras\notes.txt (5), movie.mkv (100), extras/art/back.jpg (20)
    private static TorrentFileTree Sample() => TorrentFileTree.Build(Files((@"extras\art\cover.jpg", 10), (@"extras\notes.txt", 5), ("movie.mkv", 100), ("extras/art/back.jpg", 20)));

    private static List<TorrentFileInfo> Files(params (string Path, long Size)[] files) =>
        [.. files.Select((f, i) => new TorrentFileInfo(i, f.Path, f.Size, 0, "normal"))];

    private static TorrentFileTree At(TorrentFileTree node, params string[] path) => path.Aggregate(node, (n, name) => n.Children.Single(c => c.Name == name));

    [Fact]
    public void BuildsFoldersFromEitherSeparator()
    {
        var tree = Sample();
        Assert.Equal(["extras", "movie.mkv"], tree.Children.Select(c => c.Name));
        Assert.Equal(["art", "notes.txt"], At(tree, "extras").Children.Select(c => c.Name));
        Assert.Equal(["cover.jpg", "back.jpg"], At(tree, "extras", "art").Children.Select(c => c.Name));
        Assert.Empty(At(tree, "movie.mkv").Children);
        Assert.Equal((135, 35, 30, 100), (tree.Size, At(tree, "extras").Size, At(tree, "extras", "art").Size, At(tree, "movie.mkv").Size));
        Assert.Equal("100 B", At(tree, "movie.mkv").SizeLabel);
    }

    [Fact]
    public void EverythingIsCheckedAtFirst()
    {
        var tree = Sample();
        Assert.True(tree.IsChecked);
        Assert.True(At(tree, "extras", "art").IsChecked);
        Assert.True(At(tree, "extras", "art", "cover.jpg").IsChecked);
        Assert.Equal((4, 135L), (tree.SelectedCount, tree.SelectedSize));
        Assert.Equal(["normal", "normal", "normal", "normal"], tree.Priorities());
    }

    [Fact]
    public void UncheckingAFileLeavesItsFoldersMixed()
    {
        var tree = Sample();
        At(tree, "extras", "art", "cover.jpg").Toggle();
        Assert.False(At(tree, "extras", "art", "cover.jpg").IsChecked);
        Assert.Null(At(tree, "extras", "art").IsChecked);
        Assert.Null(At(tree, "extras").IsChecked);
        Assert.Null(tree.IsChecked);
        Assert.True(At(tree, "movie.mkv").IsChecked);
        Assert.Equal((3, 125L), (tree.SelectedCount, tree.SelectedSize));
        Assert.Equal(["skip", "normal", "normal", "normal"], tree.Priorities());

        At(tree, "extras", "art", "back.jpg").Toggle();
        Assert.False(At(tree, "extras", "art").IsChecked);
        Assert.Null(At(tree, "extras").IsChecked);
    }

    [Fact]
    public void AFolderChecksAndUnchecksEverythingInIt()
    {
        var tree = Sample();
        var extras = At(tree, "extras");
        extras.Toggle();
        Assert.False(extras.IsChecked);
        Assert.False(At(tree, "extras", "art", "back.jpg").IsChecked);
        Assert.Equal((1, 100L), (tree.SelectedCount, tree.SelectedSize));
        Assert.Equal(["skip", "skip", "normal", "skip"], tree.Priorities());

        At(tree, "extras", "notes.txt").Toggle();
        Assert.Null(extras.IsChecked);
        extras.Toggle(); // A mixed folder is checked, as in Windows.
        Assert.True(extras.IsChecked);
        Assert.True(tree.IsChecked);

        extras.Toggle();
        At(tree, "movie.mkv").Toggle();
        Assert.False(tree.IsChecked);
        Assert.Equal((0, 0L), (tree.SelectedCount, tree.SelectedSize));
    }

    [Fact]
    public void PrioritiesFollowTheFileIndex()
    {
        var files = Files(("a", 1), ("b", 1), ("c", 1));
        files.Reverse();
        var tree = TorrentFileTree.Build(files);
        At(tree, "a").Toggle();
        Assert.Equal(["skip", "normal", "normal"], tree.Priorities());
    }

    [Fact]
    public void AToggleTellsTheFilesAndFoldersItConcernsOnce()
    {
        var tree = Sample();
        List<string> told = [];
        foreach (var node in new[] { tree, At(tree, "extras"), At(tree, "extras", "art"), At(tree, "extras", "art", "cover.jpg"), At(tree, "extras", "art", "back.jpg"), At(tree, "extras", "notes.txt"), At(tree, "movie.mkv") })
            node.PropertyChanged += (_, e) => told.Add(node.Name + "." + e.PropertyName);
        At(tree, "extras", "art").Toggle();
        Assert.Equal([".IsChecked", "art.IsChecked", "back.jpg.IsChecked", "cover.jpg.IsChecked", "extras.IsChecked"], told.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void AnEmptyTorrentHasNothingSelected() => Assert.False(TorrentFileTree.Build([]).IsChecked);

    // A magnet link's file list comes from strangers.
    [Fact]
    public void ExtremelyDeepFoldersDoNotOverflowTheStack()
    {
        var tree = TorrentFileTree.Build(Files((string.Concat(Enumerable.Repeat(@"d\", 100_000)) + "f", 7)));
        tree.Toggle();
        Assert.False(tree.IsChecked);
        Assert.Equal((7, 0L), (tree.Size, tree.SelectedSize));
    }
}
