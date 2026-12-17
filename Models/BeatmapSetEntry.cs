using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace OsuBeatmapUpdater.Models;

public enum EntryStatus
{
    Pending,
    UpToDate,
    Outdated,
    Incomplete,
    NotFoundOnline
}

public sealed class BeatmapSetEntry : INotifyPropertyChanged
{
    public required int OnlineId { get; init; }
    public required string Artist { get; init; }
    public required string Title { get; init; }

    /// <summary>Local difficulties: online beatmap ID to the MD5 checksums of all local copies.</summary>
    public required IReadOnlyDictionary<int, IReadOnlySet<string>> LocalBeatmaps { get; init; }

    /// <summary>When the set last changed online, if known. Used to tell whether an existing download is stale.</summary>
    public DateTimeOffset? OnlineLastUpdated { get; set; }

    public string DisplayName => $"{Artist} - {Title}";

    private bool _isSelected;
    public bool IsSelected
    {
        get => _isSelected;
        set => Set(ref _isSelected, value);
    }

    private EntryStatus _status = EntryStatus.Pending;
    public EntryStatus Status
    {
        get => _status;
        set
        {
            if (Set(ref _status, value))
                OnPropertyChanged(nameof(StatusText));
        }
    }

    public string StatusText => Status switch
    {
        EntryStatus.Pending => "Pending",
        EntryStatus.UpToDate => "Up to date",
        EntryStatus.Outdated => "Outdated",
        EntryStatus.Incomplete => "Incomplete",
        EntryStatus.NotFoundOnline => "Not online",
        _ => ""
    };

    private string _details = "";
    public string Details
    {
        get => _details;
        set => Set(ref _details, value);
    }

    private string _downloadState = "";
    public string DownloadState
    {
        get => _downloadState;
        set => Set(ref _downloadState, value);
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    private bool Set<T>(ref T field, T value, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(field, value))
            return false;
        field = value;
        OnPropertyChanged(name);
        return true;
    }
}
