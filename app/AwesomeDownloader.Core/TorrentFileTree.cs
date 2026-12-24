using System.ComponentModel;

namespace AwesomeDownloader.Core;

// A file or folder of a torrent with its checkbox; the root stands for the whole torrent. Only files hold a choice, and
// every folder keeps a flat list of the files below it: nothing here recurses, because a hostile torrent can nest folders
// deeper than the stack.
public sealed class TorrentFileTree : INotifyPropertyChanged
{
    private readonly TorrentFileTree? _parent;
    private readonly int _index;
    private readonly List<TorrentFileTree> _children = [], _files = []; // A file is its own only entry in _files.
    private readonly Dictionary<string, TorrentFileTree> _folders = [];
    private bool _isWanted = true;

    private TorrentFileTree(string name, TorrentFileTree? parent, int index)
    {
        (Name, _parent, _index) = (name, parent, index);
        parent?._children.Add(this);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public string Name { get; }
    public long Size { get; private set; }
    public string SizeLabel => Format.Bytes(Size);
    public IReadOnlyList<TorrentFileTree> Children => _children;
    public int SelectedCount => _files.Count(f => f._isWanted);
    public long SelectedSize => _files.Where(f => f._isWanted).Sum(f => f.Size);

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
            var leaf = new TorrentFileTree(parts[^1], folder, file.Index);
            for (var node = leaf; node is not null; node = node._parent)
            {
                node._files.Add(leaf);
                node.Size += file.Size;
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
            file._isWanted = isWanted;
            for (var node = file; node is not null && changed.Add(node); node = node._parent) { }
        }
        foreach (var node in changed) node.PropertyChanged?.Invoke(node, new(nameof(IsChecked)));
    }

    // For torrentAdd: one per file, in the torrent's order.
    public string[] Priorities() => [.. _files.OrderBy(f => f._index).Select(f => f._isWanted ? "normal" : "skip")];
}
