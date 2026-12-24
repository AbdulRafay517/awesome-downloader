using System.ComponentModel;
using System.Globalization;

namespace AwesomeDownloader.Core;

// A file or folder of a torrent; the root stands for the whole torrent. The add window shows it with checkboxes, the details
// pane with priorities and progress. Only files hold a choice, and every folder keeps a flat list of the files below it:
// nothing here recurses, because a hostile torrent can nest folders deeper than the stack.
public sealed class TorrentFileTree : INotifyPropertyChanged
{
    private readonly TorrentFileTree? _parent;
    private readonly int _index;
    private readonly List<TorrentFileTree> _children = [], _files = []; // A file is its own only entry in _files.
    private readonly Dictionary<string, TorrentFileTree> _folders = [];
    private int _priority = 1; // As PriorityIndex.
    private long _downloaded;

    private TorrentFileTree(string name, TorrentFileTree? parent, int index)
    {
        (Name, _parent, _index) = (name, parent, index);
        parent?._children.Add(this);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    // On the root: PriorityIndex of a file below it was set to another value.
    public event Action? PriorityChosen;

    public string Name { get; }
    public long Size { get; private set; }
    public string SizeLabel => Format.Bytes(Size);
    public IReadOnlyList<TorrentFileTree> Children => _children;
    public int SelectedCount => _files.Count(f => f.IsWanted);
    public long SelectedSize => _files.Where(f => f.IsWanted).Sum(f => f.Size);
    public string SelectionLabel => $"Selected: {SelectedCount} of {_files.Count} {(_files.Count == 1 ? "file" : "files")}, {Format.Bytes(SelectedSize)} of {SizeLabel}";

    public bool IsFile => _index >= 0;
    public string ProgressLabel => (Size == 0 ? 100 : 100.0 * _downloaded / Size).ToString("0.0", CultureInfo.InvariantCulture) + "%";
    private bool IsWanted => _priority > 0;

    // For the drop-down: 0 is skip, 1 normal, 2 high; a folder has none.
    public int PriorityIndex
    {
        get => IsFile ? _priority : -1;
        set
        {
            // A drop-down also writes back what it was just given, and -1 while it shows nothing.
            if (!IsFile || value < 0 || value == _priority) return;
            _priority = value;
            PropertyChanged?.Invoke(this, new(nameof(PriorityIndex)));
            var root = this;
            while (root._parent is { } parent) root = parent;
            root.PriorityChosen?.Invoke();
        }
    }

    // Null for a folder with only some of its files checked.
    public bool? IsChecked => SelectedCount is var count && count == 0 ? false : count == _files.Count ? true : null;

    public static TorrentFileTree Build(IEnumerable<TorrentFileInfo> files)
    {
        var root = new TorrentFileTree("", null, -1);
        foreach (var file in files)
        {
            var parts = file.Path.Split('\\', '/');
            var folder = root;
            foreach (var part in parts[..^1])
            {
                if (!folder._folders.TryGetValue(part, out var next)) folder._folders[part] = next = new(part, folder, -1);
                folder = next;
            }
            var leaf = new TorrentFileTree(parts[^1], folder, file.Index) { _priority = IndexOf(file.Priority) };
            for (var node = leaf; node is not null; node = node._parent)
            {
                node._files.Add(leaf);
                node.Size += file.Size;
                node._downloaded += file.Downloaded;
            }
        }
        return root;
    }

    public void Toggle()
    {
        var isWanted = IsChecked != true;
        var changed = new HashSet<TorrentFileTree>();
        foreach (var file in _files)
        {
            file._priority = isWanted ? 1 : 0;
            for (var node = file; node is not null && changed.Add(node); node = node._parent) { }
        }
        foreach (var node in changed) node.PropertyChanged?.Invoke(node, new(nameof(IsChecked)));
    }

    // The same files with newer data. Without priorities when these may predate the user's last choice.
    public void Update(IEnumerable<TorrentFileInfo> files, bool withPriorities)
    {
        var byIndex = files.ToDictionary(f => f.Index);
        var progressed = new HashSet<TorrentFileTree>();
        foreach (var leaf in _files)
        {
            if (!byIndex.TryGetValue(leaf._index, out var file)) continue;
            var priority = IndexOf(file.Priority);
            if (withPriorities && priority != leaf._priority)
            {
                leaf._priority = priority;
                leaf.PropertyChanged?.Invoke(leaf, new(nameof(PriorityIndex)));
            }
            var gained = file.Downloaded - leaf._downloaded;
            if (gained == 0) continue;
            for (var node = leaf; node is not null; node = node._parent)
            {
                node._downloaded += gained;
                progressed.Add(node);
            }
        }
        foreach (var node in progressed) node.PropertyChanged?.Invoke(node, new(nameof(ProgressLabel)));
    }

    // For torrentAdd and the priorities action: one per file, in the torrent's order.
    public string[] Priorities() => [.. _files.OrderBy(f => f._index).Select(f => f._priority switch { 0 => "skip", 2 => "high", _ => "normal" })];

    private static int IndexOf(string priority) => priority switch { "skip" => 0, "high" => 2, _ => 1 };
}
