using System.ComponentModel;
using System.Globalization;
using AwesomeDownloader.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace AwesomeDownloader;

// The columns that differ in the torrent views. One object for the header and every row, so their widths always change together.
public sealed class TorrentColumns : INotifyPropertyChanged
{
    private bool _shown;

    public static TorrentColumns Shared { get; } = new();
    public event PropertyChangedEventHandler? PropertyChanged;

    // Last Try makes way for the torrent columns, so that they fit the default window.
    public double NameMin => _shown ? 80 : 120;
    public GridLength Up => new(_shown ? 70 : 0);
    public GridLength Swarm => new(_shown ? 75 : 0);
    public GridLength Ratio => new(_shown ? 45 : 0);
    public GridLength LastTry => new(_shown ? 0 : 115);
    // Cells of a zero-width column are collapsed too, so they cannot draw over the next one.
    public Visibility TorrentCells => _shown ? Visibility.Visible : Visibility.Collapsed;
    public Visibility LastTryCells => _shown ? Visibility.Collapsed : Visibility.Visible;

    public void Show(bool shown)
    {
        if (_shown == shown) return;
        _shown = shown;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(null)); // null: every property changed.
    }
}

public sealed class DownloadRow : INotifyPropertyChanged
{
    public DownloadRow(Download data)
    {
        Id = data.Id;
        Data = data;
        Update(data);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    public string Id { get; }
    public Download Data { get; private set; }
    public string FileName { get; private set; } = "";
    public string Size { get; private set; } = "";
    public string Status { get; private set; } = "";
    public string StatusTip { get; private set; } = "";
    public string TimeLeft { get; private set; } = "";
    public string Rate { get; private set; } = "";
    public string Up { get; private set; } = "";
    public string Swarm { get; private set; } = "";
    public string Ratio { get; private set; } = "";
    public string LastTry { get; private set; } = "";
    public ImageSource? Icon { get; private set; }
    public Visibility IconFallback => Icon is null ? Visibility.Visible : Visibility.Collapsed;
    private string? _extension;

    // Mirrors renderer rowFor(): only changed cells raise PropertyChanged.
    public void Update(Download d)
    {
        Data = d;
        var status = Format.StatusOf(d);
        var percent = Format.Percentage(d);
        var isTorrent = Format.IsTorrent(d);
        var label = isTorrent ? TorrentView.StatusLabel(d) : status switch
        {
            "completed" => "Complete",
            "downloading" => percent is { } p ? p.ToString("0.00", CultureInfo.InvariantCulture) + "%" : "Receiving data…",
            "connecting" => "Connecting…",
            "assembling" => "Finalizing…",
            "queued" => "Queued",
            "scheduled" => "Scheduled",
            "paused" => "Stopped",
            "cancelled" => "Cancelled",
            "failed" => "Error",
            _ => status,
        };
        var downloading = status == "downloading";
        Set(nameof(FileName), FileName, d.Filename ?? "Preparing file…", v => FileName = v);
        Set(nameof(Size), Size, isTorrent ? TorrentView.SizeLabel(d) : Format.SizeLabel(d), v => Size = v);
        Set(nameof(Status), Status, label, v => Status = v);
        Set(nameof(StatusTip), StatusTip, string.IsNullOrEmpty(d.Error) ? label : d.Error, v => StatusTip = v);
        Set(nameof(TimeLeft), TimeLeft, downloading ? Format.TimeLeft(d) : "", v => TimeLeft = v);
        Set(nameof(Rate), Rate, downloading ? Format.Bytes(d.Speed ?? 0) + "/sec" : "", v => Rate = v);
        Set(nameof(Up), Up, d.Torrent is { } t ? Format.Bytes(t.UpSpeed) + "/sec" : "", v => Up = v);
        Set(nameof(Swarm), Swarm, d.Torrent is { } s ? TorrentView.Swarm(s) : "", v => Swarm = v);
        Set(nameof(Ratio), Ratio, d.Torrent is { } r ? TorrentView.RatioLabel(r) : "", v => Ratio = v);
        Set(nameof(LastTry), LastTry, d.CreatedAt?.ToLocalTime().ToString("g", CultureInfo.CurrentCulture) ?? "", v => LastTry = v);
        var extension = isTorrent ? TorrentView.IconExtension(d) : Format.ExtensionKey(d);
        if (extension != _extension)
        {
            _extension = extension;
            _ = LoadIconAsync(extension);
        }
    }

    // Loads off the render path; IconService never throws, and a stale result (filename changed meanwhile) is dropped.
    private async Task LoadIconAsync(string extension)
    {
        var icon = extension.Length > 0 ? await IconService.ForExtensionAsync(extension) : null;
        if (extension != _extension || icon == Icon) return;
        Icon = icon;
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Icon)));
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(IconFallback)));
    }

    private void Set(string name, string current, string next, Action<string> assign)
    {
        if (current == next) return;
        assign(next);
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
