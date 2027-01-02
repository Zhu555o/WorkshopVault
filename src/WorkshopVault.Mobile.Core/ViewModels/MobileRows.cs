using WorkshopVault.App.Services;
using WorkshopVault.Core;

namespace WorkshopVault.Mobile.Core.ViewModels;

public sealed class MobileRevisionRow : MobileObservable
{
    private bool _isSelected;

    public MobileRevisionRow(int index, WorkshopRevision revision)
    {
        Index = index;
        Revision = revision ?? throw new ArgumentNullException(nameof(revision));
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

public sealed class MobileDiffFileRow(string kind, string relativePath)
{
    public string Kind { get; } = kind;
    public string KindBadge => Kind switch
    {
        "added" => "新增",
        "removed" => "删除",
        _ => "修改"
    };
    public string RelativePath { get; } = relativePath;

    public static MobileDiffFileRow Parse(string raw)
    {
        if (string.IsNullOrEmpty(raw))
            return new MobileDiffFileRow("modified", "");
        if (raw.Length >= 2 && raw[1] == ' ')
        {
            var kind = raw[0] switch
            {
                '+' => "added",
                '-' => "removed",
                '~' => "modified",
                _ => null
            };
            if (kind != null)
                return new MobileDiffFileRow(kind, raw[2..]);
        }
        return new MobileDiffFileRow("modified", raw);
    }
}

public sealed class MobileCollectionItemRow : MobileObservable
{
    private bool _isSelected = true;

    public MobileCollectionItemRow(int index, WorkshopItemDetails details)
    {
        Index = index;
        Details = details ?? throw new ArgumentNullException(nameof(details));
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

public enum MobileDownloadStatus
{
    Queued,
    Running,
    Completed,
    Failed,
    Cancelled
}

public sealed class MobileDownloadTaskRow : MobileObservable
{
    private MobileDownloadStatus _status = MobileDownloadStatus.Queued;
    private string _phase = "queued";
    private double _progressPercent;
    private string _speedText = "—";
    private string _reusedText = "—";
    private string _sizeText = "—";
    private string _outputDirectory;
    private string? _errorText;
    private string? _exportStatusText;
    private bool _isExporting;

    public MobileDownloadTaskRow(DownloadRequest request, string title, ulong displayManifestId)
    {
        Request = request ?? throw new ArgumentNullException(nameof(request));
        Title = string.IsNullOrWhiteSpace(title) ? request.PublishedFileId.ToString() : title;
        DisplayManifestId = displayManifestId;
        ManifestText = displayManifestId == 0 ? "最新" : Format.Manifest(displayManifestId);
        _outputDirectory = request.OutputDirectory;
    }

    public Guid TaskId { get; } = Guid.NewGuid();
    public DownloadRequest Request { get; }
    public ulong PublishedFileId => Request.PublishedFileId;
    public string Title { get; }
    public ulong DisplayManifestId { get; }
    public string ManifestText { get; }

    internal CancellationTokenSource? Cts { get; set; }

    public MobileDownloadStatus Status
    {
        get => _status;
        set
        {
            if (!SetProperty(ref _status, value))
                return;
            OnPropertyChanged(nameof(StatusText));
            OnPropertyChanged(nameof(IsCompleted));
            OnPropertyChanged(nameof(CanCancel));
            OnPropertyChanged(nameof(CanRetry));
            OnPropertyChanged(nameof(CanExport));
            OnPropertyChanged(nameof(IsDone));
        }
    }

    public string Phase
    {
        get => _phase;
        set
        {
            if (SetProperty(ref _phase, value))
                OnPropertyChanged(nameof(StatusText));
        }
    }

    public string StatusText => Status switch
    {
        MobileDownloadStatus.Queued => "排队中",
        MobileDownloadStatus.Running => Format.PhaseLabel(Phase),
        MobileDownloadStatus.Completed => "已完成",
        MobileDownloadStatus.Failed => "失败",
        MobileDownloadStatus.Cancelled => "已取消",
        _ => Status.ToString()
    };

    public double ProgressPercent
    {
        get => _progressPercent;
        set
        {
            if (SetProperty(ref _progressPercent, value))
                OnPropertyChanged(nameof(ProgressFraction));
        }
    }

    public double ProgressFraction => Math.Clamp(ProgressPercent / 100.0, 0.0, 1.0);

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

    public string OutputDirectory
    {
        get => _outputDirectory;
        set
        {
            if (SetProperty(ref _outputDirectory, value))
                OnPropertyChanged(nameof(CanExport));
        }
    }

    public string? ErrorText
    {
        get => _errorText;
        set
        {
            if (SetProperty(ref _errorText, value))
                OnPropertyChanged(nameof(HasError));
        }
    }

    public bool HasError => !string.IsNullOrWhiteSpace(ErrorText);

    public string? ExportStatusText
    {
        get => _exportStatusText;
        set
        {
            if (SetProperty(ref _exportStatusText, value))
                OnPropertyChanged(nameof(HasExportStatus));
        }
    }

    public bool HasExportStatus => !string.IsNullOrWhiteSpace(ExportStatusText);

    public bool IsExporting
    {
        get => _isExporting;
        set
        {
            if (SetProperty(ref _isExporting, value))
                OnPropertyChanged(nameof(CanExport));
        }
    }

    public bool IsCompleted => Status == MobileDownloadStatus.Completed;
    public bool CanCancel => Status is MobileDownloadStatus.Queued or MobileDownloadStatus.Running;
    public bool CanRetry => Status is MobileDownloadStatus.Failed or MobileDownloadStatus.Cancelled;
    public bool CanExport => IsCompleted && !IsExporting && !string.IsNullOrWhiteSpace(OutputDirectory);
    public bool IsDone => Status is MobileDownloadStatus.Completed or MobileDownloadStatus.Failed or MobileDownloadStatus.Cancelled;

    public void ApplyProgress(DownloadProgress p)
    {
        Phase = p.Phase;
        ProgressPercent = Math.Round(Format.ProgressRatio(p) * 100, 1);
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
        OutputDirectory = r.OutputPath;
        SizeText = Format.Bytes(r.TotalBytes);
        ProgressPercent = 100;
        SpeedText = r.ElapsedMs > 0 ? Format.Speed(r.DownloadedBytes, r.ElapsedMs) : "完成";
        ReusedText = r.ReusedBytes > 0
            ? $"{Format.Bytes(r.ReusedBytes)} ({(r.TotalBytes > 0 ? r.ReusedBytes * 100.0 / r.TotalBytes : 0):0}%)"
            : "0 B";
        ErrorText = null;
        Phase = "complete";
        Status = MobileDownloadStatus.Completed;
    }

    public void ResetForRetry()
    {
        ErrorText = null;
        ExportStatusText = null;
        ProgressPercent = 0;
        SpeedText = "—";
        ReusedText = "—";
        Phase = "queued";
        Status = MobileDownloadStatus.Queued;
    }
}
