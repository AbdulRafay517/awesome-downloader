using System.ComponentModel;
using System.Globalization;
using AwesomeDownloader.Core;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;

namespace AwesomeDownloader;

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
        var label = status switch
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
        Set(nameof(Size), Size, Format.SizeLabel(d), v => Size = v);
        Set(nameof(Status), Status, label, v => Status = v);
        Set(nameof(StatusTip), StatusTip, string.IsNullOrEmpty(d.Error) ? label : d.Error, v => StatusTip = v);
        Set(nameof(TimeLeft), TimeLeft, downloading ? Format.TimeLeft(d) : "", v => TimeLeft = v);
        Set(nameof(Rate), Rate, downloading ? Format.Bytes(d.Speed ?? 0) + "/sec" : "", v => Rate = v);
        Set(nameof(LastTry), LastTry, d.CreatedAt?.ToLocalTime().ToString("g", CultureInfo.CurrentCulture) ?? "", v => LastTry = v);
        var extension = Format.ExtensionKey(d);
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
