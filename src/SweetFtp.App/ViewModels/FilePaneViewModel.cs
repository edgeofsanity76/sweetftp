using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using SweetFtp.Core.Utilities;

namespace SweetFtp.App.ViewModels;

public sealed record NavigatedEventArgs(string OldPath, string NewPath);

/// <summary>Shared logic for the local and remote file panes: navigation history, filtering and sorting.</summary>
public abstract partial class FilePaneViewModel : ObservableObject
{
    private readonly Stack<string> _back = new();
    private readonly Stack<string> _forward = new();
    private List<FileEntry> _all = [];
    private int _loadVersion;

    public ObservableCollection<FileEntry> Items { get; } = [];

    public IReadOnlyList<FileEntry> AllEntries => _all;

    public abstract string Title { get; }

    public abstract bool IsRemote { get; }

    [ObservableProperty]
    public partial string CurrentPath { get; set; } = string.Empty;

    /// <summary>Text in the editable path box.</summary>
    [ObservableProperty]
    public partial string PathText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string Filter { get; set; } = string.Empty;

    [ObservableProperty]
    public partial bool ShowHidden { get; set; }

    [ObservableProperty]
    public partial bool IsBusy { get; set; }

    [ObservableProperty]
    public partial string StatusText { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string? Error { get; set; }

    [ObservableProperty]
    public partial string SortColumn { get; set; } = "Name";

    [ObservableProperty]
    public partial bool SortDescending { get; set; }

    public bool CanGoBack => _back.Count > 0;

    public bool CanGoForward => _forward.Count > 0;

    public event EventHandler<NavigatedEventArgs>? Navigated;

    /// <summary>Raised after the entries were (re)loaded, e.g. to recompute directory comparison.</summary>
    public event EventHandler? EntriesChanged;

    protected abstract Task<List<FileEntry>> LoadEntriesAsync(string path);

    /// <summary>Parent of <paramref name="path"/>, or null at the top.</summary>
    public abstract string? GetParentPath(string path);

    public abstract string Combine(string directory, string name);

    public async Task<bool> NavigateAsync(string path, bool addToHistory = true)
    {
        var version = Interlocked.Increment(ref _loadVersion);
        IsBusy = true;
        Error = null;
        try
        {
            var entries = await LoadEntriesAsync(path);
            if (version != _loadVersion)
            {
                return false; // a newer navigation superseded this one
            }

            var old = CurrentPath;
            if (addToHistory && !string.Equals(old, path, StringComparison.Ordinal))
            {
                _back.Push(old);
                _forward.Clear();
            }

            _all = entries;
            CurrentPath = path;
            PathText = path;
            ApplyView();
            UpdateStatus();
            OnPropertyChanged(nameof(CanGoBack));
            OnPropertyChanged(nameof(CanGoForward));
            if (!string.Equals(old, path, StringComparison.Ordinal))
            {
                Navigated?.Invoke(this, new NavigatedEventArgs(old, path));
            }

            EntriesChanged?.Invoke(this, EventArgs.Empty);
            return true;
        }
        catch (Exception ex)
        {
            if (version == _loadVersion)
            {
                Error = ex.Message;
                PathText = CurrentPath;
            }

            return false;
        }
        finally
        {
            if (version == _loadVersion)
            {
                IsBusy = false;
            }
        }
    }

    public Task<bool> RefreshAsync() => NavigateAsync(CurrentPath, addToHistory: false);

    public Task<bool> GoUpAsync()
    {
        var parent = GetParentPath(CurrentPath);
        return parent is null ? Task.FromResult(false) : NavigateAsync(parent);
    }

    public async Task GoBackAsync()
    {
        if (_back.Count == 0)
        {
            return;
        }

        var target = _back.Pop();
        _forward.Push(CurrentPath);
        if (!await NavigateAsync(target, addToHistory: false))
        {
            _forward.Pop();
        }

        OnPropertyChanged(nameof(CanGoBack));
        OnPropertyChanged(nameof(CanGoForward));
    }

    public async Task GoForwardAsync()
    {
        if (_forward.Count == 0)
        {
            return;
        }

        var target = _forward.Pop();
        _back.Push(CurrentPath);
        if (!await NavigateAsync(target, addToHistory: false))
        {
            _back.Pop();
        }

        OnPropertyChanged(nameof(CanGoBack));
        OnPropertyChanged(nameof(CanGoForward));
    }

    public void SortBy(string column)
    {
        if (SortColumn == column)
        {
            SortDescending = !SortDescending;
        }
        else
        {
            SortColumn = column;
            SortDescending = false;
        }

        ApplyView();
    }

    public FileEntry? FindEntry(string name) => _all.FirstOrDefault(e => string.Equals(e.Name, name, IsRemote ? StringComparison.Ordinal : StringComparison.OrdinalIgnoreCase));

    partial void OnFilterChanged(string value) => ApplyView();

    partial void OnShowHiddenChanged(bool value) => ApplyView();

    protected void Clear()
    {
        _all = [];
        _back.Clear();
        _forward.Clear();
        Items.Clear();
        CurrentPath = string.Empty;
        PathText = string.Empty;
        StatusText = string.Empty;
        OnPropertyChanged(nameof(CanGoBack));
        OnPropertyChanged(nameof(CanGoForward));
    }

    private void ApplyView()
    {
        IEnumerable<FileEntry> query = _all.Where(e => (ShowHidden || !e.IsHidden) && FileFilter.QuickMatch(e.Name, Filter));
        Func<FileEntry, object?> key = SortColumn switch
        {
            "Size" => e => e.Size,
            "Type" => e => e.TypeText,
            "Modified" => e => e.Modified ?? DateTime.MinValue,
            "Permissions" => e => e.Permissions ?? string.Empty,
            _ => e => e.Name,
        };

        var comparer = Comparer<object?>.Create((a, b) => a is string sa && b is string sb
            ? string.Compare(sa, sb, StringComparison.CurrentCultureIgnoreCase)
            : Comparer<object?>.Default.Compare(a, b));

        // Folders always first.
        var ordered = query.OrderByDescending(e => e.IsDirectory);
        ordered = SortDescending ? ordered.ThenByDescending(key, comparer) : ordered.ThenBy(key, comparer);

        Items.Clear();
        var parent = GetParentPath(CurrentPath);
        if (parent is not null && string.IsNullOrEmpty(Filter))
        {
            Items.Add(new FileEntry { Name = "..", FullPath = parent, Kind = EntryKind.Parent });
        }

        foreach (var entry in ordered)
        {
            Items.Add(entry);
        }
    }

    private void UpdateStatus()
    {
        var files = _all.Count(e => !e.IsDirectory);
        var dirs = _all.Count(e => e.Kind == EntryKind.Directory);
        var bytes = _all.Where(e => !e.IsDirectory).Sum(e => e.Size);
        StatusText = _all.Any(e => e.Kind == EntryKind.Drive)
            ? $"{_all.Count} drives"
            : $"{files} files, {dirs} folders · {SizeFormatter.Format(bytes)}";
    }
}
