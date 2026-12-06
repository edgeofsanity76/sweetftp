using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using SweetFtp.App.ViewModels;
using Windows.ApplicationModel.DataTransfer;
using Windows.Storage;
using Windows.System;
using Windows.UI.Core;

namespace SweetFtp.App.Views;

/// <summary>What was dropped on a pane.</summary>
public sealed record PaneDropEventArgs(
    FilePaneView? SourcePane,
    IReadOnlyList<FileEntry> Entries,
    IReadOnlyList<string> ExternalPaths,
    string TargetDirectory);

/// <summary>Keyboard / toolbar commands raised by a pane.</summary>
public enum PaneCommand
{
    Delete,
    Rename,
    NewFolder,
    Transfer,
    Properties,
    CopyPath,
}

/// <summary>A local or remote file list with navigation, sorting, filtering and drag &amp; drop.</summary>
public sealed partial class FilePaneView : UserControl
{
    // The current in-app drag (from one pane to another).
    private static FilePaneView? _dragSource;
    private static List<FileEntry> _dragItems = [];

    private FilePaneViewModel _viewModel = new LocalPaneViewModel();

    public FilePaneView()
    {
        InitializeComponent();
    }

    public FilePaneViewModel ViewModel
    {
        get => _viewModel;
        set
        {
            _viewModel = value;
            TitleIcon.Glyph = value.IsRemote ? "" : "";
            Bindings.Update();
        }
    }

    public IReadOnlyList<FileEntry> SelectedEntries => List.SelectedItems.OfType<FileEntry>().Where(e => !e.IsParent).ToList();

    /// <summary>Provides local files for drags out of the app (e.g. remote files downloaded to temp).</summary>
    public Func<IReadOnlyList<FileEntry>, Task<IReadOnlyList<string>>>? ProvideFilesForDragOut { get; set; }

    public event EventHandler<FileEntry>? ItemActivated;

    public event EventHandler<PaneDropEventArgs>? FilesDropped;

    public event EventHandler<PaneCommand>? CommandRequested;

    public MenuFlyout? ItemMenu
    {
        get => List.ContextFlyout as MenuFlyout;
        set => List.ContextFlyout = value;
    }

    public void ShowEmptyState(string? text)
    {
        EmptyState.Visibility = text is null ? Visibility.Collapsed : Visibility.Visible;
        EmptyText.Text = text ?? string.Empty;
    }

    public void FocusList() => List.Focus(FocusState.Programmatic);

    public void SelectAll() => List.SelectAll();

    // ------------------------------------------------------------------ navigation

    private async void Back_Click(object sender, RoutedEventArgs e) => await ViewModel.GoBackAsync();

    private async void Forward_Click(object sender, RoutedEventArgs e) => await ViewModel.GoForwardAsync();

    private async void Up_Click(object sender, RoutedEventArgs e) => await ViewModel.GoUpAsync();

    private async void Refresh_Click(object sender, RoutedEventArgs e) => await ViewModel.RefreshAsync();

    private void NewFolder_Click(object sender, RoutedEventArgs e) => CommandRequested?.Invoke(this, PaneCommand.NewFolder);

    private void SortName_Click(object sender, RoutedEventArgs e) => ViewModel.SortBy("Name");

    private void SortSize_Click(object sender, RoutedEventArgs e) => ViewModel.SortBy("Size");

    private void SortType_Click(object sender, RoutedEventArgs e) => ViewModel.SortBy("Type");

    private void SortModified_Click(object sender, RoutedEventArgs e) => ViewModel.SortBy("Modified");

    private void SortPermissions_Click(object sender, RoutedEventArgs e) => ViewModel.SortBy("Permissions");

    private async void PathBox_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter)
        {
            e.Handled = true;
            await ViewModel.NavigateAsync(PathBox.Text.Trim());
            FocusList();
        }
        else if (e.Key == VirtualKey.Escape)
        {
            ViewModel.PathText = ViewModel.CurrentPath;
            FocusList();
        }
    }

    private void List_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (FindEntry(e.OriginalSource) is { } entry)
        {
            ItemActivated?.Invoke(this, entry);
        }
    }

    private async void List_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        var ctrl = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Control).HasFlag(CoreVirtualKeyStates.Down);
        var alt = InputKeyboardSource.GetKeyStateForCurrentThread(VirtualKey.Menu).HasFlag(CoreVirtualKeyStates.Down);
        switch (e.Key)
        {
            case VirtualKey.Enter when List.SelectedItems.Count == 1 && List.SelectedItem is FileEntry entry:
                e.Handled = true;
                ItemActivated?.Invoke(this, entry);
                break;
            case VirtualKey.Enter when List.SelectedItems.Count > 1:
            case VirtualKey.F6:
                e.Handled = true;
                CommandRequested?.Invoke(this, PaneCommand.Transfer);
                break;
            case VirtualKey.Back:
            case VirtualKey.Left when alt:
                e.Handled = true;
                if (alt)
                {
                    await ViewModel.GoBackAsync();
                }
                else
                {
                    await ViewModel.GoUpAsync();
                }

                break;
            case VirtualKey.Right when alt:
                e.Handled = true;
                await ViewModel.GoForwardAsync();
                break;
            case VirtualKey.Delete:
                e.Handled = true;
                CommandRequested?.Invoke(this, PaneCommand.Delete);
                break;
            case VirtualKey.F2:
                e.Handled = true;
                CommandRequested?.Invoke(this, PaneCommand.Rename);
                break;
            case VirtualKey.F5:
                e.Handled = true;
                await ViewModel.RefreshAsync();
                break;
            case VirtualKey.F7:
                e.Handled = true;
                CommandRequested?.Invoke(this, PaneCommand.NewFolder);
                break;
            case VirtualKey.L when ctrl:
                e.Handled = true;
                PathBox.Focus(FocusState.Keyboard);
                PathBox.SelectAll();
                break;
            case VirtualKey.F when ctrl:
                e.Handled = true;
                FilterBox.Focus(FocusState.Keyboard);
                break;
        }
    }

    private void List_RightTapped(object sender, RightTappedRoutedEventArgs e)
    {
        // Right-clicking an unselected item selects just that item (Explorer behaviour).
        if (FindEntry(e.OriginalSource) is { } entry && !List.SelectedItems.Contains(entry))
        {
            List.SelectedItems.Clear();
            List.SelectedItem = entry;
        }
    }

    // ------------------------------------------------------------------ drag & drop

    private void List_DragItemsStarting(object sender, DragItemsStartingEventArgs e)
    {
        var entries = e.Items.OfType<FileEntry>().Where(i => i.IsRealEntry).ToList();
        if (entries.Count == 0)
        {
            e.Cancel = true;
            return;
        }

        _dragSource = this;
        _dragItems = entries;
        e.Data.RequestedOperation = DataPackageOperation.Copy;
        e.Data.Properties.Title = entries.Count == 1 ? entries[0].Name : $"{entries.Count} items";
        e.Data.SetText(string.Join(Environment.NewLine, entries.Select(i => i.FullPath)));

        // Let the files be dropped on Explorer, the desktop or other apps.
        if (!ViewModel.IsRemote)
        {
            var paths = entries.Select(i => i.FullPath).ToList();
            e.Data.SetDataProvider(StandardDataFormats.StorageItems, request => ProvideStorageItems(request, () => Task.FromResult<IReadOnlyList<string>>(paths)));
        }
        else if (ProvideFilesForDragOut is { } provider && entries.All(i => i.Kind == EntryKind.File))
        {
            e.Data.SetDataProvider(StandardDataFormats.StorageItems, request => ProvideStorageItems(request, () => provider(entries)));
        }
    }

    private static async void ProvideStorageItems(DataProviderRequest request, Func<Task<IReadOnlyList<string>>> getPaths)
    {
        var deferral = request.GetDeferral();
        try
        {
            var items = new List<IStorageItem>();
            foreach (var path in await getPaths())
            {
                items.Add(Directory.Exists(path)
                    ? await StorageFolder.GetFolderFromPathAsync(path)
                    : await StorageFile.GetFileFromPathAsync(path));
            }

            request.SetData(items);
        }
        catch (Exception ex)
        {
            Services.CrashLog.Write(ex);
        }
        finally
        {
            deferral.Complete();
        }
    }

    private void List_DragItemsCompleted(ListViewBase sender, DragItemsCompletedEventArgs args)
    {
        _dragSource = null;
        _dragItems = [];
    }

    private void List_DragOver(object sender, DragEventArgs e)
    {
        var target = FindDropTarget(e.OriginalSource);
        var targetName = target?.IsParent == true ? "parent folder" : target?.Name ?? DisplayCurrentFolder();
        if (_dragSource is { } source)
        {
            if (source == this && target is null)
            {
                e.AcceptedOperation = DataPackageOperation.None;
                DropHighlight.Visibility = Visibility.Collapsed;
                return;
            }

            if (source == this && target is not null && _dragItems.Any(i => i.FullPath == target.FullPath))
            {
                e.AcceptedOperation = DataPackageOperation.None;
                return;
            }

            e.AcceptedOperation = source == this ? DataPackageOperation.Move : DataPackageOperation.Copy;
            e.DragUIOverride.Caption = source == this
                ? $"Move to {targetName}"
                : ViewModel.IsRemote ? $"Upload to {targetName}" : $"Download to {targetName}";
        }
        else if (e.DataView.Contains(StandardDataFormats.StorageItems))
        {
            e.AcceptedOperation = DataPackageOperation.Copy;
            e.DragUIOverride.Caption = ViewModel.IsRemote ? $"Upload to {targetName}" : $"Copy to {targetName}";
        }
        else
        {
            e.AcceptedOperation = DataPackageOperation.None;
            return;
        }

        e.DragUIOverride.IsCaptionVisible = true;
        e.DragUIOverride.IsGlyphVisible = true;
        DropHighlight.Visibility = target is null ? Visibility.Visible : Visibility.Collapsed;
    }

    private void List_DragLeave(object sender, DragEventArgs e) => DropHighlight.Visibility = Visibility.Collapsed;

    private async void List_Drop(object sender, DragEventArgs e)
    {
        DropHighlight.Visibility = Visibility.Collapsed;
        var target = FindDropTarget(e.OriginalSource);
        var targetDirectory = target?.FullPath ?? ViewModel.CurrentPath;

        if (_dragSource is { } source)
        {
            var items = _dragItems.ToList();
            FilesDropped?.Invoke(this, new PaneDropEventArgs(source, items, [], targetDirectory));
            return;
        }

        if (!e.DataView.Contains(StandardDataFormats.StorageItems))
        {
            return;
        }

        var deferral = e.GetDeferral();
        try
        {
            var items = await e.DataView.GetStorageItemsAsync();
            var paths = items.Select(i => i.Path).Where(p => !string.IsNullOrEmpty(p)).ToList();
            if (paths.Count > 0)
            {
                FilesDropped?.Invoke(this, new PaneDropEventArgs(null, [], paths, targetDirectory));
            }
        }
        finally
        {
            deferral.Complete();
        }
    }

    private string DisplayCurrentFolder() => string.IsNullOrEmpty(ViewModel.CurrentPath) ? "this folder" : ViewModel.CurrentPath;

    /// <summary>The folder row under the pointer (".." counts), or null for the empty area / a file row.</summary>
    private static FileEntry? FindDropTarget(object source) =>
        FindEntry(source) is { IsDirectory: true } entry ? entry : null;

    private static FileEntry? FindEntry(object source)
    {
        var current = source as DependencyObject;
        while (current is not null)
        {
            if (current is ListViewItem { Content: FileEntry fromItem })
            {
                return fromItem;
            }

            if (current is FrameworkElement { DataContext: FileEntry fromContext })
            {
                return fromContext;
            }

            if (current is ListView)
            {
                return null;
            }

            current = VisualTreeHelper.GetParent(current);
        }

        return null;
    }
}
