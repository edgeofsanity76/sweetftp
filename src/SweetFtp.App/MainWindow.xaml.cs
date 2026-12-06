using System.ComponentModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Microsoft.UI.Xaml.Media;
using SweetFtp.App.Services;
using SweetFtp.App.ViewModels;
using SweetFtp.App.Views;
using SweetFtp.Core.Models;
using SweetFtp.Core.Storage;
using SweetFtp.Core.Transfers;
using Windows.System;

namespace SweetFtp.App;

public sealed partial class MainWindow : Window
{
    private readonly DialogService _dialogs;
    private bool _closing;
    private bool _closeConfirmed;

    public MainWindow()
    {
        InitializeComponent();

        ExtendsContentIntoTitleBar = true;
        SetTitleBar(AppTitleBar);
        try
        {
            SystemBackdrop = new MicaBackdrop();
        }
        catch (Exception)
        {
            // Mica is not available on all systems (e.g. Windows 10 / remote desktop).
        }

        AppWindow.SetIcon(Path.Combine(AppContext.BaseDirectory, "Assets", "SweetFTP.ico"));
        AppWindow.Resize(new Windows.Graphics.SizeInt32(1400, 900));

        _dialogs = new DialogService(() => Content?.XamlRoot);
        ViewModel = new MainViewModel(DispatcherQueue, _dialogs);
        ViewModel.PropertyChanged += OnViewModelPropertyChanged;
        ViewModel.ThemeChanged += (_, _) => ApplyTheme();
        ViewModel.FavoriteSites.CollectionChanged += (_, _) => BuildSitesMenu();

        LocalPane.ViewModel = ViewModel.Local;
        RemotePane.ViewModel = ViewModel.Remote;
        RemotePane.ShowEmptyState("Not connected\nUse Quick Connect or open the Site Manager (Ctrl+S)");
        RemotePane.ProvideFilesForDragOut = ViewModel.DownloadForDragAsync;

        foreach (var pane in new[] { LocalPane, RemotePane })
        {
            pane.ItemActivated += OnItemActivated;
            pane.FilesDropped += OnFilesDropped;
            pane.CommandRequested += OnPaneCommand;
        }

        LocalPane.ItemMenu = BuildLocalMenu();
        RemotePane.ItemMenu = BuildRemoteMenu();
        foreach (var list in new[] { QueuedList, FailedList, CompletedList })
        {
            list.ContextFlyout = BuildQueueMenu(list);
        }

        PaneSplitter.DragDelta += OnPaneSplitterDrag;
        QueueSplitter.DragDelta += OnQueueSplitterDrag;
        ConcurrencyBox.Value = AppServices.Settings.MaxConcurrentTransfers;

        BuildSitesMenu();
        ApplyTheme();
        AppWindow.Closing += OnClosing;
    }

    public MainViewModel ViewModel { get; }

    public IntPtr Hwnd => WinRT.Interop.WindowNative.GetWindowHandle(this);

    private async void Root_Loaded(object sender, RoutedEventArgs e)
    {
        await ViewModel.InitializeAsync();
        LocalPane.FocusList();
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(MainViewModel.WindowTitle):
                Title = ViewModel.WindowTitle;
                AppTitleText.Text = ViewModel.WindowTitle;
                break;
            case nameof(MainViewModel.IsConnected):
                RemotePane.ShowEmptyState(ViewModel.IsConnected ? null : "Not connected\nUse Quick Connect or open the Site Manager (Ctrl+S)");
                break;
        }
    }

    private void ApplyTheme()
    {
        Root.RequestedTheme = AppServices.Settings.Theme switch
        {
            AppTheme.Light => ElementTheme.Light,
            AppTheme.Dark => ElementTheme.Dark,
            _ => ElementTheme.Default,
        };
    }

    // ------------------------------------------------------------------ toolbar

    private async void SiteManager_Click(SplitButton sender, SplitButtonClickEventArgs args) => await OpenSiteManagerAsync();

    private async Task OpenSiteManagerAsync(SiteProfile? newSite = null)
    {
        var dialog = new SiteManagerDialog(Hwnd, newSite);
        await _dialogs.ShowAsync(dialog);
        if (dialog.SiteToConnect is { } site)
        {
            await ViewModel.ConnectAsync(site);
        }
    }

    private void BuildSitesMenu()
    {
        SitesMenu.Items.Clear();
        foreach (var site in ViewModel.FavoriteSites)
        {
            var item = new MenuFlyoutItem
            {
                Text = string.IsNullOrEmpty(site.Folder) ? site.Name : $"{site.Folder} / {site.Name}",
                Icon = new FontIcon { Glyph = site.IsSecure ? "" : "" },
            };
            ToolTipService.SetToolTip(item, site.DisplayUrl);
            var captured = site;
            item.Click += async (_, _) => await ViewModel.ConnectAsync(captured);
            SitesMenu.Items.Add(item);
        }

        if (SitesMenu.Items.Count > 0)
        {
            SitesMenu.Items.Add(new MenuFlyoutSeparator());
        }

        var manager = new MenuFlyoutItem { Text = "Site Manager...", Icon = new FontIcon { Glyph = "" } };
        manager.Click += async (_, _) => await OpenSiteManagerAsync();
        SitesMenu.Items.Add(manager);

        var save = new MenuFlyoutItem { Text = "Save current connection as site...", Icon = new FontIcon { Glyph = "" } };
        save.Click += (_, _) => SaveAsSite_Click(this, new RoutedEventArgs());
        SitesMenu.Items.Add(save);
    }

    private async void HostBox_QuerySubmitted(AutoSuggestBox sender, AutoSuggestBoxQuerySubmittedEventArgs args)
    {
        if (args.ChosenSuggestion is string chosen)
        {
            ViewModel.QuickHost = chosen;
        }

        await ViewModel.QuickConnectAsync();
    }

    private async void QuickField_KeyDown(object sender, KeyRoutedEventArgs e)
    {
        if (e.Key == VirtualKey.Enter)
        {
            e.Handled = true;

            // Make sure TwoWay bindings have pushed the latest text before connecting.
            if (sender is PasswordBox password)
            {
                ViewModel.QuickPassword = password.Password;
            }
            else if (sender is TextBox text)
            {
                ViewModel.QuickUser = text.Text;
            }

            await ViewModel.QuickConnectAsync();
        }
    }

    private async void QuickConnect_Click(object sender, RoutedEventArgs e) => await ViewModel.QuickConnectAsync();

    private async void Disconnect_Click(object sender, RoutedEventArgs e) => await ViewModel.DisconnectAsync();

    private async void Synchronize_Click(object sender, RoutedEventArgs e) => await ViewModel.SynchronizeAsync();

    private async void Settings_Click(object sender, RoutedEventArgs e)
    {
        await ViewModel.OpenSettingsAsync();
        ConcurrencyBox.Value = AppServices.Settings.MaxConcurrentTransfers;
    }

    private async void Command_Click(object sender, RoutedEventArgs e) => await ViewModel.ExecuteCommandAsync();

    private async void About_Click(object sender, RoutedEventArgs e) => await _dialogs.ShowAboutAsync();

    private void OpenSettingsFolder_Click(object sender, RoutedEventArgs e) => ShellOperations.RevealInExplorer(JsonFile.AppDataDirectory);

    private async void SaveAsSite_Click(object sender, RoutedEventArgs e)
    {
        var site = ViewModel.CreateSiteFromCurrentConnection();
        if (site is null)
        {
            ViewModel.Notify("Not connected", "Connect to a server first, then save it as a site.", InfoBarSeverity.Informational);
            return;
        }

        await OpenSiteManagerAsync(site);
    }

    // ------------------------------------------------------------------ panes

    private FilePaneViewModel PaneModel(object sender) => ReferenceEquals(sender, RemotePane) ? ViewModel.Remote : ViewModel.Local;

    private FilePaneView PaneView(FilePaneViewModel model) => model == ViewModel.Remote ? RemotePane : LocalPane;

    private async void OnItemActivated(object? sender, FileEntry entry) => await ViewModel.ActivateAsync(PaneModel(sender!), entry);

    private async void OnFilesDropped(object? sender, PaneDropEventArgs e)
    {
        var target = ReferenceEquals(sender, RemotePane) ? ViewModel.Remote : (FilePaneViewModel)ViewModel.Local;
        var source = e.SourcePane is null ? null : PaneModel(e.SourcePane);
        if (string.IsNullOrEmpty(e.TargetDirectory))
        {
            return;
        }

        if (target == ViewModel.Remote)
        {
            if (source == ViewModel.Local)
            {
                await ViewModel.UploadAsync(e.Entries.Select(x => x.FullPath), e.TargetDirectory);
            }
            else if (source == ViewModel.Remote)
            {
                await ViewModel.MoveAsync(ViewModel.Remote, e.Entries, e.TargetDirectory);
            }
            else
            {
                await ViewModel.UploadAsync(e.ExternalPaths, e.TargetDirectory);
            }
        }
        else
        {
            if (source == ViewModel.Remote)
            {
                await ViewModel.DownloadAsync(e.Entries, e.TargetDirectory);
            }
            else if (source == ViewModel.Local)
            {
                await ViewModel.MoveAsync(ViewModel.Local, e.Entries, e.TargetDirectory);
            }
            else
            {
                await ViewModel.CopyIntoLocalAsync(e.ExternalPaths, e.TargetDirectory);
            }
        }
    }

    private async void OnPaneCommand(object? sender, PaneCommand command)
    {
        var model = PaneModel(sender!);
        var view = PaneView(model);
        var selection = view.SelectedEntries;
        switch (command)
        {
            case PaneCommand.Delete:
                await ViewModel.DeleteAsync(model, selection);
                break;
            case PaneCommand.Rename when selection.Count == 1:
                await ViewModel.RenameAsync(model, selection[0]);
                break;
            case PaneCommand.NewFolder:
                await ViewModel.CreateFolderAsync(model);
                break;
            case PaneCommand.Transfer:
                await TransferSelectionAsync(model, selection);
                break;
            case PaneCommand.Properties when model == ViewModel.Remote:
                await ViewModel.ChangePermissionsAsync(selection);
                break;
            case PaneCommand.CopyPath:
                MainViewModel.CopyText(string.Join(Environment.NewLine, selection.Select(s => s.FullPath)));
                break;
        }
    }

    private Task TransferSelectionAsync(FilePaneViewModel model, IReadOnlyList<FileEntry> selection) =>
        model == ViewModel.Local
            ? ViewModel.UploadAsync(selection.Where(s => s.IsRealEntry).Select(s => s.FullPath))
            : ViewModel.DownloadAsync(selection);

    private MenuFlyout BuildLocalMenu()
    {
        var menu = new MenuFlyout();
        var upload = Item("Upload", "", async () => await TransferSelectionAsync(ViewModel.Local, LocalPane.SelectedEntries), "F6");
        var open = Item("Open", "", () => ForEachSelected(LocalPane, ViewModel.OpenLocal));
        var openWith = Item("Open with...", "", () => FirstSelected(LocalPane, e => ShellOperations.OpenWith(e.FullPath)));
        var reveal = Item("Show in Explorer", "", () => FirstSelected(LocalPane, e => ShellOperations.RevealInExplorer(e.FullPath)));
        var newFolder = Item("New folder", "", () => OnPaneCommand(LocalPane, PaneCommand.NewFolder), "F7");
        var rename = Item("Rename", "", () => OnPaneCommand(LocalPane, PaneCommand.Rename), "F2");
        var delete = Item("Delete", "", () => OnPaneCommand(LocalPane, PaneCommand.Delete), "Del");
        var copyPath = Item("Copy path", "", () => OnPaneCommand(LocalPane, PaneCommand.CopyPath));
        var refresh = Item("Refresh", "", async () => await ViewModel.Local.RefreshAsync(), "F5");
        var selectAll = Item("Select all", "", LocalPane.SelectAll, "Ctrl+A");

        foreach (var item in new MenuFlyoutItemBase[] { upload, new MenuFlyoutSeparator(), open, openWith, reveal, new MenuFlyoutSeparator(), newFolder, rename, delete, new MenuFlyoutSeparator(), copyPath, refresh, selectAll })
        {
            menu.Items.Add(item);
        }

        menu.Opening += (_, _) =>
        {
            var selection = LocalPane.SelectedEntries;
            var any = selection.Any(s => s.IsRealEntry);
            upload.IsEnabled = any && ViewModel.IsConnected;
            open.IsEnabled = any;
            openWith.IsEnabled = selection.Count == 1 && selection[0].Kind == EntryKind.File;
            reveal.IsEnabled = selection.Count == 1;
            rename.IsEnabled = selection.Count == 1 && selection[0].IsRealEntry;
            delete.IsEnabled = any;
            copyPath.IsEnabled = selection.Count > 0;
            newFolder.IsEnabled = !string.IsNullOrEmpty(ViewModel.Local.CurrentPath);
        };
        return menu;
    }

    private MenuFlyout BuildRemoteMenu()
    {
        var menu = new MenuFlyout();
        var download = Item("Download", "", async () => await TransferSelectionAsync(ViewModel.Remote, RemotePane.SelectedEntries), "F6");
        var edit = Item("View / Edit", "", async () =>
        {
            if (RemotePane.SelectedEntries.FirstOrDefault(e => e.Kind == EntryKind.File) is { } entry)
            {
                await ViewModel.EditRemoteAsync(entry);
            }
        });
        var newFolder = Item("New folder", "", () => OnPaneCommand(RemotePane, PaneCommand.NewFolder), "F7");
        var rename = Item("Rename", "", () => OnPaneCommand(RemotePane, PaneCommand.Rename), "F2");
        var delete = Item("Delete", "", () => OnPaneCommand(RemotePane, PaneCommand.Delete), "Del");
        var permissions = Item("File permissions...", "", () => OnPaneCommand(RemotePane, PaneCommand.Properties));
        var copyUrl = Item("Copy URL", "", () => ViewModel.CopyUrls(RemotePane.SelectedEntries));
        var copyPath = Item("Copy path", "", () => OnPaneCommand(RemotePane, PaneCommand.CopyPath));
        var refresh = Item("Refresh", "", async () => await ViewModel.Remote.RefreshAsync(), "F5");
        var selectAll = Item("Select all", "", RemotePane.SelectAll, "Ctrl+A");

        foreach (var item in new MenuFlyoutItemBase[] { download, edit, new MenuFlyoutSeparator(), newFolder, rename, delete, permissions, new MenuFlyoutSeparator(), copyUrl, copyPath, refresh, selectAll })
        {
            menu.Items.Add(item);
        }

        menu.Opening += (_, _) =>
        {
            var selection = RemotePane.SelectedEntries;
            var connected = ViewModel.IsConnected;
            var any = connected && selection.Any(s => s.IsRealEntry);
            download.IsEnabled = any;
            edit.IsEnabled = connected && selection.Count == 1 && selection[0].Kind == EntryKind.File;
            newFolder.IsEnabled = connected;
            rename.IsEnabled = connected && selection.Count == 1 && selection[0].IsRealEntry;
            delete.IsEnabled = any;
            permissions.IsEnabled = any && ViewModel.Remote.SupportsPermissions;
            copyUrl.IsEnabled = any;
            copyPath.IsEnabled = any;
            refresh.IsEnabled = connected;
            selectAll.IsEnabled = connected;
        };
        return menu;
    }

    private MenuFlyout BuildQueueMenu(ListView list)
    {
        IReadOnlyList<TransferJob> Selected() => list.SelectedItems.OfType<TransferJob>().ToList();

        var menu = new MenuFlyout();
        var cancel = Item("Cancel", "", () =>
        {
            foreach (var job in Selected())
            {
                ViewModel.Queue.Cancel(job);
            }
        });
        var retry = Item("Retry", "", () => ViewModel.Queue.RetryRange(Selected()));
        var top = Item("Move to top", "", () =>
        {
            foreach (var job in Selected().Reverse())
            {
                ViewModel.Queue.Prioritize(job);
            }
        });
        var remove = Item("Remove from list", "", () =>
        {
            foreach (var job in Selected())
            {
                ViewModel.Queue.Remove(job);
            }
        });
        var open = Item("Show local file", "", () =>
        {
            if (Selected().FirstOrDefault() is { } job)
            {
                ShellOperations.RevealInExplorer(job.LocalPath);
            }
        });

        foreach (var item in new MenuFlyoutItemBase[] { cancel, retry, top, new MenuFlyoutSeparator(), remove, open })
        {
            menu.Items.Add(item);
        }

        list.RightTapped += (_, e) =>
        {
            if ((e.OriginalSource as FrameworkElement)?.DataContext is TransferJob job && !list.SelectedItems.Contains(job))
            {
                list.SelectedItems.Clear();
                list.SelectedItem = job;
            }
        };

        menu.Opening += (_, _) =>
        {
            var selection = Selected();
            cancel.IsEnabled = selection.Any(j => !j.IsFinished);
            retry.IsEnabled = selection.Any(j => j.Status is TransferStatus.Failed or TransferStatus.Cancelled or TransferStatus.Skipped);
            top.IsEnabled = selection.Any(j => j.Status == TransferStatus.Queued);
            remove.IsEnabled = selection.Count > 0;
            open.IsEnabled = selection.Count == 1;
        };
        return menu;
    }

    private static MenuFlyoutItem Item(string text, string glyph, Action action, string? shortcut = null)
    {
        var item = new MenuFlyoutItem { Text = text, Icon = new FontIcon { Glyph = glyph } };
        if (shortcut is not null)
        {
            item.KeyboardAcceleratorTextOverride = shortcut;
        }

        item.Click += (_, _) => action();
        return item;
    }

    private static void ForEachSelected(FilePaneView pane, Action<FileEntry> action)
    {
        foreach (var entry in pane.SelectedEntries.Where(e => e.IsRealEntry))
        {
            action(entry);
        }
    }

    private static void FirstSelected(FilePaneView pane, Action<FileEntry> action)
    {
        if (pane.SelectedEntries.FirstOrDefault() is { } entry)
        {
            action(entry);
        }
    }

    // ------------------------------------------------------------------ queue

    private void PauseResume_Click(object sender, RoutedEventArgs e) => ViewModel.TogglePause();

    private void RetryFailed_Click(object sender, RoutedEventArgs e) => ViewModel.Queue.RetryFailed();

    private void ClearFinished_Click(object sender, RoutedEventArgs e) => ViewModel.Queue.ClearFinished();

    private async void CancelAll_Click(object sender, RoutedEventArgs e)
    {
        if (ViewModel.Transfers.Queued.Count == 0 || await _dialogs.ConfirmAsync("Cancel all", "Cancel all queued and running transfers?", "Cancel transfers", destructive: true))
        {
            ViewModel.Queue.CancelAll();
        }
    }

    private void ConcurrencyBox_ValueChanged(NumberBox sender, NumberBoxValueChangedEventArgs args)
    {
        if (!double.IsNaN(args.NewValue) && (int)args.NewValue != AppServices.Settings.MaxConcurrentTransfers)
        {
            ViewModel.SetConcurrency((int)args.NewValue);
        }
    }

    private void CopyLog_Click(object sender, RoutedEventArgs e)
    {
        var lines = LogList.SelectedItems.OfType<LogEntry>().Select(l => l.ToString());
        MainViewModel.CopyText(string.Join(Environment.NewLine, lines));
    }

    private void ClearLog_Click(object sender, RoutedEventArgs e) => ViewModel.ClearLog();

    // ------------------------------------------------------------------ layout

    private void OnPaneSplitterDrag(object? sender, double delta)
    {
        var total = LeftColumn.ActualWidth + RightColumn.ActualWidth;
        if (total <= 0)
        {
            return;
        }

        var left = Math.Clamp(LeftColumn.ActualWidth + delta, 260, total - 260);
        LeftColumn.Width = new GridLength(left, GridUnitType.Star);
        RightColumn.Width = new GridLength(total - left, GridUnitType.Star);
    }

    private void OnQueueSplitterDrag(object? sender, double delta)
    {
        var height = Math.Clamp(QueueRow.ActualHeight - delta, 120, Math.Max(140, Root.ActualHeight - 360));
        QueueRow.Height = new GridLength(height);
    }

    // ------------------------------------------------------------------ shutdown

    private async void OnClosing(Microsoft.UI.Windowing.AppWindow sender, Microsoft.UI.Windowing.AppWindowClosingEventArgs args)
    {
        if (_closeConfirmed)
        {
            return;
        }

        args.Cancel = true;
        if (_closing)
        {
            return;
        }

        _closing = true;
        try
        {
            if (ViewModel.Queue.IsBusy &&
                !await _dialogs.ConfirmAsync("Transfers in progress", "Transfers are still running. Quit anyway? Unfinished files can be resumed next time by transferring them again.", "Quit", destructive: true))
            {
                return;
            }

            await ViewModel.DisposeAsync();
            _closeConfirmed = true;
            Close();
        }
        finally
        {
            _closing = false;
        }
    }
}
