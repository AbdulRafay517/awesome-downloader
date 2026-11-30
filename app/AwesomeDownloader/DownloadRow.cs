using System.ComponentModel;
using System.Globalization;
using AwesomeDownloader.Core;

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
    }

    private void Set(string name, string current, string next, Action<string> assign)
    {
        if (current == next) return;
        assign(next);
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
    }
}
