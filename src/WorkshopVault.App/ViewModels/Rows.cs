using WorkshopVault.App.Services;
using WorkshopVault.Core;

namespace WorkshopVault.App.ViewModels;

public sealed class RevisionRow : ObservableObject
{
    private bool _isSelected;

    public RevisionRow(int index, WorkshopRevision revision)
    {
        Index = index;
        Revision = revision;
        Summary = BbCodeStripper.SummaryLine(revision.PlainNotes, 140);
        ManifestText = Format.Manifest(revision.ManifestId);
        DateText = Format.Date(revision.UpdatedAt);
    }

    public int Index { get; }
    public WorkshopRevision Revision { get; }
    public ulong ManifestId => Revision.ManifestId;
    public DateTimeOffset UpdatedAt => Revision.UpdatedAt;
    public bool IsCurrent => Revision.IsCurrent;
    public bool HasManifest => Revision.HasManifest;
    public string ManifestText { get; }
    public string DateText { get; }
    public string Summary { get; }
    public string PlainNotes => Revision.PlainNotes;
    public string TagText => IsCurrent ? "当前" : "";

    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }
}

public sealed class DiffRow(string kind, string relativePath)
{
    public string Kind { get; } = kind;
    public string KindBadge => Kind switch
    {
        "added" => "新增",
        "removed" => "删除",
        _ => "修改"
    };
    public string RelativePath { get; } = relativePath;
}

public sealed class CollectionItemRow : ObservableObject
{
    private bool _isSelected = true;

    public CollectionItemRow(int index, WorkshopItemDetails details)
    {
        Index = index;
        Details = details;
        SizeText = Format.Bytes(details.FileSize);
        ManifestText = Format.Manifest(details.HContentFile);
        UpdatedText = Format.DateOnly(details.TimeUpdated);
        VisibilityText = Format.Visibility(details.Visibility);
    }

    public int Index { get; }
    public WorkshopItemDetails Details { get; }
    public ulong ItemId => Details.PublishedFileId;
    public string Title => Details.Title;
    public uint AppId => Details.ConsumerAppId;
    public string SizeText { get; }
    public string ManifestText { get; }
    public string UpdatedText { get; }
    public string VisibilityText { get; }

    public bool IsSelected
    {
        get => _isSelected;
        set => SetProperty(ref _isSelected, value);
    }
}

public enum DownloadTaskState
{
    Queued,
    Running,
    Completed,
    Failed,
    Cancelled
}

public sealed class DownloadTaskRow : ObservableObject
{
    private DownloadTaskState _state = DownloadTaskState.Queued;
    private string _phase = "queued";
    private double _percent;
    private string _speedText = "—";
    private string _reusedText = "—";
    private string _sizeText = "—";
    private string _outputPath = "";
    private string? _errorMessage;

    public DownloadTaskRow(DownloadRequest request, string title, ulong displayManifestId)
    {
        Request = request;
        Title = string.IsNullOrWhiteSpace(title) ? request.PublishedFileId.ToString() : title;
        DisplayManifestId = displayManifestId;
        ManifestText = displayManifestId == 0 ? "最新" : Format.Manifest(displayManifestId);
        _outputPath = request.OutputDirectory;
    }

    public Guid TaskId { get; } = Guid.NewGuid();
    public DownloadRequest Request { get; }
    public ulong PublishedFileId => Request.PublishedFileId;
    public string Title { get; }
    public ulong DisplayManifestId { get; }
    public string ManifestText { get; }

    internal CancellationTokenSource? Cts { get; set; }

    public DownloadTaskState State
    {
        get => _state;
        set
        {
            if (!SetProperty(ref _state, value)) return;
            OnPropertyChanged(nameof(StateText));
            OnPropertyChanged(nameof(CanCancel));
            OnPropertyChanged(nameof(CanRetry));
            OnPropertyChanged(nameof(CanOpenFolder));
            OnPropertyChanged(nameof(IsDone));
        }
    }

    public string Phase
    {
        get => _phase;
        set
        {
            if (SetProperty(ref _phase, value))
                OnPropertyChanged(nameof(StateText));
        }
    }

    public string StateText => State switch
    {
        DownloadTaskState.Queued => "排队中",
        DownloadTaskState.Running => Format.PhaseLabel(Phase),
        DownloadTaskState.Completed => "已完成",
        DownloadTaskState.Failed => "失败",
        DownloadTaskState.Cancelled => "已取消",
        _ => State.ToString()
    };

    public double Percent
    {
        get => _percent;
        set => SetProperty(ref _percent, value);
    }

    public string SpeedText
    {
        get => _speedText;
        set => SetProperty(ref _speedText, value);
    }

    public string ReusedText
    {
        get => _reusedText;
        set => SetProperty(ref _reusedText, value);
    }

    public string SizeText
    {
        get => _sizeText;
        set => SetProperty(ref _sizeText, value);
    }

    public string OutputPath
    {
        get => _outputPath;
        set => SetProperty(ref _outputPath, value);
    }

    public string? ErrorMessage
    {
        get => _errorMessage;
        set => SetProperty(ref _errorMessage, value);
    }

    public bool CanCancel => State is DownloadTaskState.Queued or DownloadTaskState.Running;
    public bool CanRetry => State is DownloadTaskState.Failed or DownloadTaskState.Cancelled;
    public bool CanOpenFolder => !string.IsNullOrWhiteSpace(OutputPath);
    public bool IsDone => State is DownloadTaskState.Completed or DownloadTaskState.Failed or DownloadTaskState.Cancelled;

    public void ApplyProgress(DownloadProgress p)
    {
        Phase = p.Phase;
        Percent = Math.Round(Format.ProgressRatio(p) * 100, 1);
        if (p.TotalBytes > 0)
            SizeText = $"{Format.Bytes(p.BytesDownloaded + p.BytesReused)} / {Format.Bytes(p.TotalBytes)}";
        if (p.ElapsedMs > 0 && p.BytesDownloaded > 0)
            SpeedText = Format.Speed(p.BytesDownloaded, p.ElapsedMs);
        if (p.BytesReused > 0)
        {
            var pct = p.TotalBytes > 0 ? p.BytesReused * 100.0 / p.TotalBytes : 0;
            ReusedText = $"{Format.Bytes(p.BytesReused)} ({pct:0}%)";
        }
    }

    public void ApplyResult(DownloadResult r)
    {
        OutputPath = r.OutputPath;
        SizeText = Format.Bytes(r.TotalBytes);
        Percent = 100;
        SpeedText = r.ElapsedMs > 0 ? Format.Speed(r.DownloadedBytes, r.ElapsedMs) : "完成";
        ReusedText = r.ReusedBytes > 0
            ? $"{Format.Bytes(r.ReusedBytes)} ({(r.TotalBytes > 0 ? r.ReusedBytes * 100.0 / r.TotalBytes : 0):0}%)"
            : "0 B";
        ErrorMessage = null;
        Phase = "complete";
        State = DownloadTaskState.Completed;
    }

    public void ResetForRetry()
    {
        ErrorMessage = null;
        Percent = 0;
        SpeedText = "—";
        ReusedText = "—";
        Phase = "queued";
        State = DownloadTaskState.Queued;
    }
}
