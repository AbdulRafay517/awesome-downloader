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
        Assert.Equal("Selected: 3 of 4 files, 125 B of 135 B", tree.SelectionLabel);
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

    [Fact]
    public void ChoosingAPriorityGivesTheFullListAndIsToldOnce()
    {
        var tree = TorrentFileTree.Build([new(0, @"d\a", 10, 0, "skip"), new(1, @"d\b", 10, 0, "normal"), new(2, "c", 10, 0, "high")]);
        Assert.Equal((0, 1, 2), (At(tree, "d", "a").PriorityIndex, At(tree, "d", "b").PriorityIndex, At(tree, "c").PriorityIndex));
        var chosen = 0;
        tree.PriorityChosen += () => chosen++;
        At(tree, "d", "b").PriorityIndex = 2;
        Assert.Equal(["skip", "high", "high"], tree.Priorities());
        At(tree, "c").PriorityIndex = 0;
        Assert.Equal(["skip", "high", "skip"], tree.Priorities());
        Assert.Equal(2, chosen);

        // What a drop-down writes back without a choice of the user.
        At(tree, "c").PriorityIndex = 0;
        At(tree, "c").PriorityIndex = -1;
        At(tree, "d").PriorityIndex = 1;
        Assert.Equal(["skip", "high", "skip"], tree.Priorities());
        Assert.Equal((2, -1, false, true), (chosen, At(tree, "d").PriorityIndex, At(tree, "d").IsFile, At(tree, "c").IsFile));
    }

    [Fact]
    public void AnUpdateChangesProgressAndPrioritiesInPlace()
    {
        List<TorrentFileInfo> files = [new(0, @"d\a", 100, 25, "normal"), new(1, @"d\b", 100, 0, "normal"), new(2, "empty", 0, 0, "normal")];
        var tree = TorrentFileTree.Build(files);
        var (d, a, b) = (At(tree, "d"), At(tree, "d", "a"), At(tree, "d", "b"));
        Assert.Equal(("12.5%", "25.0%", "0.0%", "100.0%"), (d.ProgressLabel, a.ProgressLabel, b.ProgressLabel, At(tree, "empty").ProgressLabel));
        var chosen = 0;
        tree.PriorityChosen += () => chosen++;
        List<string> told = [];
        foreach (var node in new[] { d, a, b }) node.PropertyChanged += (_, e) => told.Add(node.Name + "." + e.PropertyName);

        tree.Update([files[0] with { Downloaded = 50 }, files[1] with { Priority = "high" }, files[2]], withPriorities: true);
        Assert.Equal(("25.0%", "50.0%", 2), (d.ProgressLabel, a.ProgressLabel, b.PriorityIndex));
        Assert.Equal(["a.ProgressLabel", "b.PriorityIndex", "d.ProgressLabel"], told.Order(StringComparer.Ordinal));
        Assert.Equal(0, chosen);
    }

    [Fact]
    public void AnUpdateFromBeforeAChoiceLeavesTheChoiceAlone()
    {
        List<TorrentFileInfo> files = [new(0, "a", 100, 0, "normal"), new(1, "b", 100, 0, "normal")];
        var tree = TorrentFileTree.Build(files);
        At(tree, "a").PriorityIndex = 0;
        tree.Update([files[0] with { Downloaded = 10 }, files[1]], withPriorities: false);
        Assert.Equal(["skip", "normal"], tree.Priorities());
        Assert.Equal("10.0%", At(tree, "a").ProgressLabel);
    }
}
