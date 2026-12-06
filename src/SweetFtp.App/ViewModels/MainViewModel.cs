using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using Microsoft.UI.Dispatching;
using Microsoft.UI.Xaml.Controls;
using SweetFtp.App.Services;
using SweetFtp.Core.Models;
using SweetFtp.Core.Remote;
using SweetFtp.Core.Storage;
using SweetFtp.Core.Transfers;
using SweetFtp.Core.Utilities;
using Windows.ApplicationModel.DataTransfer;

namespace SweetFtp.App.ViewModels;

public sealed partial class MainViewModel : ObservableObject, IAsyncDisposable
{
    private const int MaxLogEntries = 5000;

    private static readonly (string Label, RemoteProtocol Protocol)[] QuickProtocols =
    [
        ("FTP over TLS (explicit)", RemoteProtocol.FtpsExplicit),
        ("FTP over TLS (implicit)", RemoteProtocol.FtpsImplicit),
        ("SFTP (SSH)", RemoteProtocol.Sftp),
        ("FTP (insecure)", RemoteProtocol.Ftp),
    ];

    private readonly DispatcherQueue _dispatcher;
    private readonly DialogService _dialogs;
    private readonly DispatcherQueueTimer _statsTimer;
    private readonly DispatcherQueueTimer _keepAliveTimer;
    private readonly DispatcherQueueTimer _localRefreshTimer;
    private readonly DispatcherQueueTimer _remoteRefreshTimer;
    private bool _syncingBrowse;

    public MainViewModel(DispatcherQueue dispatcher, DialogService dialogs)
    {
        _dispatcher = dispatcher;
        _dialogs = dialogs;

        Local = new LocalPaneViewModel { ShowHidden = Settings.ShowHiddenFiles };
        Remote = new RemotePaneViewModel { ShowHidden = Settings.ShowHiddenFiles };

        Queue = new TransferQueue(AppServices.ClientFactory, Settings.ToTransferOptions(), SynchronizationContext.Current);
        Queue.ConflictResolver = conflict => _dispatcher.EnqueueAsync(() => _dialogs.ShowConflictAsync(conflict));
        Queue.Log += (_, e) => AddLog(e);
        Queue.JobFinished += OnJobFinished;
        Queue.QueueCompleted += OnQueueCompleted;
        Transfers = new TransfersViewModel(Queue);

        Remote.Log += (_, e) => AddLog(e);
        Local.Navigated += OnLocalNavigated;
        Remote.Navigated += OnRemoteNavigated;
        Local.EntriesChanged += (_, _) => UpdateComparison();
        Remote.EntriesChanged += (_, _) => UpdateComparison();

        AppServices.RemoteEdits.FileChanged += OnRemoteEditChanged;
        AppServices.SetHostPrompt(PromptHostKey);
        AppServices.Sites.Changed += (_, _) => _dispatcher.TryEnqueue(ReloadFavorites);
        ReloadFavorites();

        foreach (var entry in Settings.QuickConnectHistory)
        {
            QuickConnectHistory.Add(entry);
        }

        _statsTimer = CreateTimer(TimeSpan.FromMilliseconds(500), repeating: true, () => Transfers.RefreshTotals());
        _statsTimer.Start();
        _keepAliveTimer = CreateTimer(TimeSpan.FromSeconds(Math.Max(10, Settings.KeepAliveSeconds)), repeating: true, () => _ = Remote.KeepAliveAsync());
        _localRefreshTimer = CreateTimer(TimeSpan.FromMilliseconds(600), repeating: false, () => _ = Local.RefreshAsync());
        _remoteRefreshTimer = CreateTimer(TimeSpan.FromMilliseconds(600), repeating: false, () =>
        {
            if (Remote.IsConnected)
            {
                _ = Remote.RefreshAsync();
            }
        });
    }

    public static AppSettings Settings => AppServices.Settings;

    public static IReadOnlyList<string> QuickProtocolNames { get; } = QuickProtocols.Select(p => p.Label).ToList();

    public LocalPaneViewModel Local { get; }

    public RemotePaneViewModel Remote { get; }

    public TransferQueue Queue { get; }

    public TransfersViewModel Transfers { get; }

    public ObservableCollection<LogEntry> Log { get; } = [];

    public ObservableCollection<SiteProfile> FavoriteSites { get; } = [];

    public ObservableCollection<string> QuickConnectHistory { get; } = [];

    [ObservableProperty]
    public partial bool IsConnected { get; set; }

    [ObservableProperty]
    public partial bool IsConnecting { get; set; }

    [ObservableProperty]
    public partial string ConnectionStatus { get; set; } = "Not connected";

    [ObservableProperty]
    public partial string WindowTitle { get; set; } = "SweetFTP";

    [ObservableProperty]
    public partial string QuickHost { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string QuickUser { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string QuickPassword { get; set; } = string.Empty;

    [ObservableProperty]
    public partial double QuickPort { get; set; } = double.NaN;

    [ObservableProperty]
    public partial int QuickProtocolIndex { get; set; }

    [ObservableProperty]
    public partial bool CompareEnabled { get; set; }

    [ObservableProperty]
    public partial bool SyncBrowsing { get; set; }

    [ObservableProperty]
    public partial bool IsNotificationOpen { get; set; }

    [ObservableProperty]
    public partial string NotificationTitle { get; set; } = string.Empty;

    [ObservableProperty]
    public partial string NotificationMessage { get; set; } = string.Empty;

    [ObservableProperty]
    public partial InfoBarSeverity NotificationSeverity { get; set; }

    public async Task InitializeAsync()
    {
        var start = Settings.LastLocalDirectory;
        if (string.IsNullOrEmpty(start) || !Directory.Exists(start))
        {
            start = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        }

        await Local.NavigateAsync(start, addToHistory: false);
        AddLog(LogEntry.Create(LogLevel.Info, "Welcome to SweetFTP. Open the Site Manager or use Quick Connect to get started."));
    }

    // ------------------------------------------------------------------ connection

    public async Task QuickConnectAsync()
    {
        if (string.IsNullOrWhiteSpace(QuickHost))
        {
            Notify("Quick Connect", "Enter a host name or address.", InfoBarSeverity.Warning);
            return;
        }

        SiteProfile site;
        try
        {
            var protocol = QuickProtocols[Math.Clamp(QuickProtocolIndex, 0, QuickProtocols.Length - 1)].Protocol;
            site = SiteProfile.FromAddress(QuickHost, protocol);
        }
        catch (FormatException ex)
        {
            Notify("Quick Connect", ex.Message, InfoBarSeverity.Error);
            return;
        }

        if (!QuickHost.Contains("://", StringComparison.Ordinal))
        {
            site.Protocol = QuickProtocols[Math.Clamp(QuickProtocolIndex, 0, QuickProtocols.Length - 1)].Protocol;
        }

        if (!string.IsNullOrWhiteSpace(QuickUser))
        {
            site.Username = QuickUser.Trim();
        }

        if (!string.IsNullOrEmpty(QuickPassword))
        {
            site.Password = QuickPassword;
        }

        if (!double.IsNaN(QuickPort) && QuickPort > 0)
        {
            site.Port = (int)QuickPort;
        }

        if (string.IsNullOrEmpty(site.Username) && site.Protocol != RemoteProtocol.Sftp)
        {
            site.LogonType = LogonType.Anonymous;
        }

        site.Name = site.Host;

        // History never stores passwords.
        var historyEntry = site.DisplayUrl;
        Settings.AddQuickConnect(historyEntry);
        QuickConnectHistory.Remove(historyEntry);
        QuickConnectHistory.Insert(0, historyEntry);
        _ = AppServices.SaveSettingsAsync();

        await ConnectAsync(site);
    }

    /// <summary>Saves the current quick-connect details as a new favourite site.</summary>
    public SiteProfile? CreateSiteFromCurrentConnection() => Remote.Site?.Clone() is { } clone ? WithNewId(clone) : null;

    private static SiteProfile WithNewId(SiteProfile site)
    {
        site.Id = Guid.NewGuid();
        site.IsFavorite = true;
        return site;
    }

    public async Task ConnectAsync(SiteProfile stored)
    {
        if (IsConnecting)
        {
            return;
        }

        var site = stored.Clone();
        if (site.LogonType == LogonType.AskForPassword && string.IsNullOrEmpty(site.Password))
        {
            var password = await _dialogs.PromptPasswordAsync(site);
            if (password is null)
            {
                return;
            }

            site.Password = password;
        }

        if (Remote.IsConnected)
        {
            await DisconnectAsync();
        }

        IsConnecting = true;
        ConnectionStatus = $"Connecting to {site.Host}...";
        AddLog(LogEntry.Create(LogLevel.Info, $"Connecting to {site.DisplayUrl}...", site.Host));
        var client = AppServices.ClientFactory.Create(site);
        try
        {
            client.Log += OnConnectLog;
            await Task.Run(() => client.ConnectAsync());
            client.Log -= OnConnectLog;
        }
        catch (Exception ex)
        {
            client.Log -= OnConnectLog;
            await client.DisposeAsync();
            IsConnecting = false;
            ConnectionStatus = "Not connected";
            AddLog(LogEntry.Create(LogLevel.Error, ex.Message, site.Host));
            Notify("Connection failed", ex.Message, InfoBarSeverity.Error);
            return;
        }

        Remote.Attach(client);
        IsConnected = true;
        IsConnecting = false;
        ConnectionStatus = $"Connected to {site.DisplayUrl}{(site.IsSecure ? " 🔒" : " (unencrypted)")}";
        WindowTitle = $"{site.Name} — SweetFTP";
        SyncBrowsing = site.SynchronizedBrowsing;
        if (Settings.KeepAliveSeconds > 0)
        {
            _keepAliveTimer.Interval = TimeSpan.FromSeconds(Math.Max(10, Settings.KeepAliveSeconds));
            _keepAliveTimer.Start();
        }

        string start;
        try
        {
            start = !string.IsNullOrWhiteSpace(site.InitialRemoteDirectory) ? site.InitialRemoteDirectory! : await Remote.RunAsync(c => c.GetWorkingDirectoryAsync());
        }
        catch (Exception)
        {
            start = "/";
        }

        if (!await Remote.NavigateAsync(start, addToHistory: false) && start != "/")
        {
            await Remote.NavigateAsync("/", addToHistory: false);
        }

        if (!string.IsNullOrWhiteSpace(site.InitialLocalDirectory) && Directory.Exists(site.InitialLocalDirectory))
        {
            _syncingBrowse = true;
            await Local.NavigateAsync(site.InitialLocalDirectory);
            _syncingBrowse = false;
        }

        if (AppServices.Sites.Find(stored.Id) is { } saved)
        {
            saved.LastConnected = DateTimeOffset.Now;
            _ = AppServices.Sites.SaveAsync();
        }
    }

    public async Task DisconnectAsync()
    {
        _keepAliveTimer.Stop();
        var host = Remote.Site?.Host;
        await Remote.DetachAsync();
        IsConnected = false;
        ConnectionStatus = "Not connected";
        WindowTitle = "SweetFTP";
        UpdateComparison();
        if (host is not null)
        {
            AddLog(LogEntry.Create(LogLevel.Info, "Disconnected.", host));
        }
    }

    // ------------------------------------------------------------------ transfers

    public async Task UploadAsync(IEnumerable<string> localPaths, string? remoteDirectory = null)
    {
        var site = Remote.Site;
        if (site is null)
        {
            Notify("Not connected", "Connect to a server before uploading.", InfoBarSeverity.Warning);
            return;
        }

        var paths = localPaths.ToList();
        var target = remoteDirectory ?? Remote.CurrentPath;
        var exclude = new FileFilter(Settings.ExcludePatterns);
        var jobs = await Task.Run(() => TransferPlanner.PlanUpload(site, paths, target, exclude));
        if (jobs.Count == 0)
        {
            return;
        }

        Queue.EnqueueRange(jobs);
        AddLog(LogEntry.Create(LogLevel.Info, $"Queued {jobs.Count} upload(s) to {target}", site.Host));
    }

    public async Task DownloadAsync(IEnumerable<FileEntry> entries, string? localDirectory = null)
    {
        if (!Remote.IsConnected)
        {
            return;
        }

        var target = localDirectory ?? Local.CurrentPath;
        if (string.IsNullOrEmpty(target))
        {
            Notify("Choose a folder", "Open a local folder (not \"This PC\") to download into.", InfoBarSeverity.Warning);
            return;
        }

        var items = entries.Where(e => e.IsRealEntry && e.Remote is not null).Select(e => e.Remote!).ToList();
        if (items.Count == 0)
        {
            return;
        }

        try
        {
            Remote.IsBusy = true;
            var exclude = new FileFilter(Settings.ExcludePatterns);
            var jobs = await Remote.RunAsync(c => TransferPlanner.PlanDownloadAsync(c, items, target, exclude));
            Queue.EnqueueRange(jobs);
            AddLog(LogEntry.Create(LogLevel.Info, $"Queued {jobs.Count} download(s) to {target}", Remote.Site?.Host));
        }
        catch (Exception ex)
        {
            Notify("Download failed", ex.Message, InfoBarSeverity.Error);
        }
        finally
        {
            Remote.IsBusy = false;
        }
    }

    /// <summary>Double-click / Enter on a file: transfer it to the other side or open it.</summary>
    public async Task ActivateAsync(FilePaneViewModel pane, FileEntry entry)
    {
        if (entry.IsDirectory)
        {
            await pane.NavigateAsync(entry.FullPath);
            return;
        }

        if (pane == Local)
        {
            if (Settings.DoubleClickTransfers && Remote.IsConnected)
            {
                await UploadAsync([entry.FullPath]);
            }
            else
            {
                OpenLocal(entry);
            }
        }
        else if (Settings.DoubleClickTransfers)
        {
            await DownloadAsync([entry]);
        }
        else
        {
            await EditRemoteAsync(entry);
        }
    }

    public void OpenLocal(FileEntry entry)
    {
        try
        {
            ShellOperations.Open(entry.FullPath);
        }
        catch (Exception ex)
        {
            Notify("Could not open file", ex.Message, InfoBarSeverity.Error);
        }
    }

    /// <summary>Downloads a remote file to a temp folder, opens it, and offers to upload it when saved.</summary>
    public async Task EditRemoteAsync(FileEntry entry)
    {
        if (entry.IsDirectory || Remote.Site is not { } site)
        {
            return;
        }

        var localPath = AppServices.RemoteEdits.CreateLocalPath(site, entry.FullPath);
        try
        {
            Remote.IsBusy = true;
            await Remote.RunAsync(async client =>
            {
                await using var source = await client.OpenReadAsync(entry.FullPath);
                await using var target = File.Create(localPath);
                await source.CopyToAsync(target);
            });
            AppServices.RemoteEdits.Watch(site, entry.FullPath, localPath);
            AddLog(LogEntry.Create(LogLevel.Info, $"Opened {entry.FullPath} for editing ({localPath})", site.Host));
            ShellOperations.Open(localPath);
        }
        catch (Exception ex)
        {
            Notify("Could not open remote file", ex.Message, InfoBarSeverity.Error);
        }
        finally
        {
            Remote.IsBusy = false;
        }
    }

    /// <summary>Used when dragging remote files out to Explorer: downloads them to a temp folder.</summary>
    public async Task<IReadOnlyList<string>> DownloadForDragAsync(IReadOnlyList<FileEntry> entries)
    {
        var folder = Path.Combine(Path.GetTempPath(), "SweetFTP", "drag", Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(folder);
        var paths = new List<string>();
        foreach (var entry in entries.Where(e => !e.IsDirectory && e.Remote is not null))
        {
            var local = Path.Combine(folder, LocalPathHelper.SanitizeFileName(entry.Name));
            await Remote.RunAsync(async client =>
            {
                await using var source = await client.OpenReadAsync(entry.FullPath);
                await using var target = File.Create(local);
                await source.CopyToAsync(target);
            });
            if (entry.Modified is { } modified)
            {
                File.SetLastWriteTime(local, modified);
            }

            paths.Add(local);
        }

        return paths;
    }

    // ------------------------------------------------------------------ file operations

    /// <summary>Moves entries into another folder on the same side (drag within a pane).</summary>
    public async Task MoveAsync(FilePaneViewModel pane, IReadOnlyList<FileEntry> entries, string targetDirectory)
    {
        var targets = entries.Where(e => e.IsRealEntry && e.FullPath != targetDirectory).ToList();
        if (targets.Count == 0)
        {
            return;
        }

        try
        {
            if (pane == Local)
            {
                await Task.Run(() =>
                {
                    foreach (var entry in targets)
                    {
                        var destination = Path.Combine(targetDirectory, entry.Name);
                        if (entry.Kind == EntryKind.Directory)
                        {
                            if (LocalPathHelper.IsSubPathOf(targetDirectory, entry.FullPath))
                            {
                                throw new IOException($"Cannot move \"{entry.Name}\" into itself.");
                            }

                            Directory.Move(entry.FullPath, destination);
                        }
                        else
                        {
                            File.Move(entry.FullPath, destination);
                        }
                    }
                });
            }
            else
            {
                await Remote.RunAsync(async c =>
                {
                    foreach (var entry in targets)
                    {
                        await c.RenameAsync(entry.FullPath, RemotePath.Combine(targetDirectory, entry.Name));
                    }
                });
            }
        }
        catch (Exception ex)
        {
            Notify("Move failed", ex.Message, InfoBarSeverity.Error);
        }

        await pane.RefreshAsync();
    }

    /// <summary>Copies files dropped from Explorer into a local folder.</summary>
    public async Task CopyIntoLocalAsync(IReadOnlyList<string> paths, string targetDirectory)
    {
        try
        {
            await Task.Run(() =>
            {
                foreach (var path in paths)
                {
                    CopyRecursive(path, Path.Combine(targetDirectory, Path.GetFileName(path.TrimEnd(Path.DirectorySeparatorChar))));
                }
            });
        }
        catch (Exception ex)
        {
            Notify("Copy failed", ex.Message, InfoBarSeverity.Error);
        }

        await Local.RefreshAsync();
    }

    private static void CopyRecursive(string source, string destination)
    {
        if (string.Equals(Path.GetFullPath(source), Path.GetFullPath(destination), StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        if (File.Exists(source))
        {
            var dir = Path.GetDirectoryName(destination)!;
            var unique = LocalPathHelper.GetUniqueName(Path.GetFileName(destination), n => File.Exists(Path.Combine(dir, n)));
            File.Copy(source, Path.Combine(dir, unique));
            return;
        }

        if (LocalPathHelper.IsSubPathOf(destination, source))
        {
            throw new IOException("Cannot copy a folder into itself.");
        }

        Directory.CreateDirectory(destination);
        foreach (var entry in Directory.EnumerateFileSystemEntries(source))
        {
            CopyRecursive(entry, Path.Combine(destination, Path.GetFileName(entry)));
        }
    }

    public async Task CreateFolderAsync(FilePaneViewModel pane)
    {
        if (pane == Local && string.IsNullOrEmpty(Local.CurrentPath))
        {
            return;
        }

        var name = await _dialogs.PromptTextAsync("New folder", "Folder name", "New folder", primaryText: "Create");
        if (name is null)
        {
            return;
        }

        try
        {
            if (pane == Local)
            {
                Local.CreateFolder(name);
            }
            else
            {
                await Remote.RunAsync(c => c.CreateDirectoryAsync(Remote.Combine(Remote.CurrentPath, name)));
            }

            await pane.RefreshAsync();
        }
        catch (Exception ex)
        {
            Notify("Could not create folder", ex.Message, InfoBarSeverity.Error);
        }
    }

    public async Task RenameAsync(FilePaneViewModel pane, FileEntry entry)
    {
        if (!entry.IsRealEntry)
        {
            return;
        }

        var name = await _dialogs.PromptTextAsync("Rename", "New name", entry.Name, selectStem: !entry.IsDirectory, primaryText: "Rename");
        if (name is null || name == entry.Name)
        {
            return;
        }

        try
        {
            if (pane == Local)
            {
                Local.Rename(entry, name);
            }
            else
            {
                await Remote.RunAsync(c => c.RenameAsync(entry.FullPath, RemotePath.Combine(RemotePath.GetParent(entry.FullPath), name)));
            }

            await pane.RefreshAsync();
        }
        catch (Exception ex)
        {
            Notify("Rename failed", ex.Message, InfoBarSeverity.Error);
        }
    }

    public async Task DeleteAsync(FilePaneViewModel pane, IReadOnlyList<FileEntry> entries)
    {
        var targets = entries.Where(e => e.IsRealEntry).ToList();
        if (targets.Count == 0)
        {
            return;
        }

        if (Settings.ConfirmDelete)
        {
            var what = targets.Count == 1 ? $"\"{targets[0].Name}\"" : $"these {targets.Count} items";
            var message = pane == Local
                ? $"Move {what} to the Recycle Bin?"
                : $"Permanently delete {what} from the server? Folders are deleted with everything inside. This cannot be undone.";
            if (!await _dialogs.ConfirmAsync("Delete", message, "Delete", destructive: pane != Local))
            {
                return;
            }
        }

        try
        {
            if (pane == Local)
            {
                await Task.Run(() => ShellOperations.MoveToRecycleBin(targets.Select(t => t.FullPath)));
            }
            else
            {
                Remote.IsBusy = true;
                await Remote.RunAsync(async c =>
                {
                    foreach (var entry in targets)
                    {
                        if (entry.Kind == EntryKind.Directory)
                        {
                            await c.DeleteDirectoryAsync(entry.FullPath);
                        }
                        else
                        {
                            await c.DeleteFileAsync(entry.FullPath);
                        }
                    }
                });
            }
        }
        catch (Exception ex)
        {
            Notify("Delete failed", ex.Message, InfoBarSeverity.Error);
        }
        finally
        {
            Remote.IsBusy = false;
            await pane.RefreshAsync();
        }
    }

    public async Task ChangePermissionsAsync(IReadOnlyList<FileEntry> entries)
    {
        var targets = entries.Where(e => e.IsRealEntry).ToList();
        if (targets.Count == 0 || !Remote.SupportsPermissions)
        {
            return;
        }

        var current = Permissions.ParseSymbolic(targets[0].Permissions);
        var title = targets.Count == 1 ? $"Permissions of {targets[0].Name}" : $"Permissions of {targets.Count} items";
        var result = await _dialogs.ShowPermissionsAsync(title, current, targets.Any(t => t.IsDirectory));
        if (result is not { } choice)
        {
            return;
        }

        try
        {
            Remote.IsBusy = true;
            await Remote.RunAsync(async c =>
            {
                foreach (var entry in targets)
                {
                    await ApplyPermissionsAsync(c, entry.FullPath, entry.IsDirectory, choice.Octal, choice.Recursive);
                }
            });
        }
        catch (Exception ex)
        {
            Notify("Could not change permissions", ex.Message, InfoBarSeverity.Error);
        }
        finally
        {
            Remote.IsBusy = false;
            await Remote.RefreshAsync();
        }
    }

    private static async Task ApplyPermissionsAsync(IRemoteClient client, string path, bool isDirectory, int octal, bool recursive)
    {
        await client.SetPermissionsAsync(path, octal);
        if (recursive && isDirectory)
        {
            foreach (var child in await client.ListAsync(path))
            {
                await ApplyPermissionsAsync(client, child.FullPath, child.IsDirectory, octal, recursive: true);
            }
        }
    }

    public void CopyUrls(IReadOnlyList<FileEntry> entries)
    {
        if (Remote.Site is not { } site)
        {
            return;
        }

        var baseUrl = site.DisplayUrl;
        var text = string.Join(Environment.NewLine, entries.Where(e => e.IsRealEntry).Select(e => baseUrl + string.Join('/', e.FullPath.Split('/').Select(Uri.EscapeDataString))));
        CopyText(text);
    }

    public static void CopyText(string text)
    {
        var package = new DataPackage();
        package.SetText(text);
        Clipboard.SetContent(package);
    }

    public async Task ExecuteCommandAsync()
    {
        if (!Remote.SupportsCommands)
        {
            Notify("Not supported", "Raw commands are only available for FTP/FTPS connections.", InfoBarSeverity.Informational);
            return;
        }

        var command = await _dialogs.PromptTextAsync("Enter custom command", "Command (e.g. SITE CHMOD 755 file.txt)", primaryText: "Send");
        if (command is null)
        {
            return;
        }

        try
        {
            AddLog(LogEntry.Create(LogLevel.Command, command, Remote.Site?.Host));
            var reply = await Remote.RunAsync(c => c.ExecuteCommandAsync(command));
            AddLog(LogEntry.Create(LogLevel.Response, reply, Remote.Site?.Host));
            await Remote.RefreshAsync();
        }
        catch (Exception ex)
        {
            Notify("Command failed", ex.Message, InfoBarSeverity.Error);
        }
    }

    public async Task SynchronizeAsync()
    {
        if (!Remote.IsConnected || string.IsNullOrEmpty(Local.CurrentPath))
        {
            Notify("Synchronize", "Connect to a server and open a local folder first.", InfoBarSeverity.Warning);
            return;
        }

        var request = await _dialogs.ShowSynchronizeAsync(Local.CurrentPath, Remote.CurrentPath);
        if (request is null)
        {
            return;
        }

        SyncPlan plan;
        try
        {
            Remote.IsBusy = true;
            var options = new SyncOptions
            {
                DeleteExtraneous = request.DeleteExtraneous,
                CompareTimestamps = request.CompareTimestamps,
                Exclude = new FileFilter(Settings.ExcludePatterns),
            };
            var local = Local.CurrentPath;
            var remote = Remote.CurrentPath;
            plan = await Remote.RunAsync(c => SynchronizationPlanner.PlanAsync(c, local, remote, request.Direction, options));
        }
        catch (Exception ex)
        {
            Notify("Synchronize failed", ex.Message, InfoBarSeverity.Error);
            return;
        }
        finally
        {
            Remote.IsBusy = false;
        }

        if (plan.IsEmpty)
        {
            Notify("Synchronize", "Everything is already up to date.", InfoBarSeverity.Success);
            return;
        }

        var bytes = plan.Transfers.Sum(t => t.TotalBytes);
        var deletions = plan.RemoteDeletions.Count + plan.LocalDeletions.Count;
        var summary = $"{plan.Transfers.Count} file(s) to {(request.Direction == SyncDirection.LocalToRemote ? "upload" : "download")} ({SizeFormatter.Format(bytes)})"
                      + (deletions > 0 ? $"\n{deletions} item(s) to delete" : string.Empty);
        if (!await _dialogs.ConfirmAsync("Synchronize", summary, "Start", destructive: deletions > 0))
        {
            return;
        }

        Queue.EnqueueRange(plan.Transfers);
        try
        {
            if (plan.RemoteDeletions.Count > 0)
            {
                await Remote.RunAsync(async c =>
                {
                    foreach (var item in plan.RemoteDeletions)
                    {
                        if (item.IsDirectory)
                        {
                            await c.DeleteDirectoryAsync(item.FullPath);
                        }
                        else
                        {
                            await c.DeleteFileAsync(item.FullPath);
                        }
                    }
                });
            }

            if (plan.LocalDeletions.Count > 0)
            {
                await Task.Run(() => ShellOperations.MoveToRecycleBin(plan.LocalDeletions));
            }
        }
        catch (Exception ex)
        {
            Notify("Some deletions failed", ex.Message, InfoBarSeverity.Warning);
        }

        _localRefreshTimer.Start();
        _remoteRefreshTimer.Start();
    }

    public async Task OpenSettingsAsync()
    {
        if (!await _dialogs.ShowSettingsAsync(Settings))
        {
            return;
        }

        Queue.Options = Settings.ToTransferOptions();
        Local.ShowHidden = Settings.ShowHiddenFiles;
        Remote.ShowHidden = Settings.ShowHiddenFiles;
        if (Settings.KeepAliveSeconds > 0 && Remote.IsConnected)
        {
            _keepAliveTimer.Interval = TimeSpan.FromSeconds(Math.Max(10, Settings.KeepAliveSeconds));
            _keepAliveTimer.Start();
        }
        else
        {
            _keepAliveTimer.Stop();
        }

        await AppServices.SaveSettingsAsync();
        ThemeChanged?.Invoke(this, EventArgs.Empty);
    }

    public event EventHandler? ThemeChanged;

    public void SetConcurrency(int value)
    {
        Settings.MaxConcurrentTransfers = Math.Clamp(value, 1, 32);
        Queue.Options = Settings.ToTransferOptions();
        _ = AppServices.SaveSettingsAsync();
    }

    public void TogglePause()
    {
        if (Queue.IsPaused)
        {
            Queue.Resume();
        }
        else
        {
            Queue.Pause();
        }

        Transfers.RefreshTotals();
    }

    // ------------------------------------------------------------------ notifications & log

    public void Notify(string title, string message, InfoBarSeverity severity)
    {
        NotificationTitle = title;
        NotificationMessage = message;
        NotificationSeverity = severity;
        IsNotificationOpen = true;
        if (severity == InfoBarSeverity.Error)
        {
            AddLog(LogEntry.Create(LogLevel.Error, $"{title}: {message}"));
        }
    }

    public void ReportError(string message) => _dispatcher.TryEnqueue(() => Notify("Unexpected error", message, InfoBarSeverity.Error));

    public void AddLog(LogEntry entry)
    {
        if (!_dispatcher.HasThreadAccess)
        {
            _dispatcher.TryEnqueue(() => AddLog(entry));
            return;
        }

        Log.Add(entry);
        while (Log.Count > MaxLogEntries)
        {
            Log.RemoveAt(0);
        }
    }

    public void ClearLog() => Log.Clear();

    public async ValueTask DisposeAsync()
    {
        _statsTimer.Stop();
        _keepAliveTimer.Stop();
        Settings.LastLocalDirectory = Local.CurrentPath;
        try
        {
            await AppServices.SaveSettingsAsync();
        }
        catch (IOException)
        {
        }

        await Remote.DetachAsync();
        await Queue.DisposeAsync();
        AppServices.RemoteEdits.Dispose();
    }

    // ------------------------------------------------------------------ event handlers

    private void ReloadFavorites()
    {
        FavoriteSites.Clear();
        foreach (var site in AppServices.Sites.Sites.OrderByDescending(s => s.IsFavorite).ThenByDescending(s => s.LastConnected).Take(15))
        {
            FavoriteSites.Add(site);
        }
    }

    private void OnConnectLog(object? sender, LogEntry e) => AddLog(e);

    private HostPromptResult PromptHostKey(ServerIdentity identity, HostTrustStatus status)
    {
        if (_dispatcher.HasThreadAccess)
        {
            // Cannot block the UI thread waiting for a dialog; connections always run in the background.
            return HostPromptResult.Reject;
        }

        return _dispatcher.EnqueueAsync(() => _dialogs.ShowHostKeyAsync(identity, status)).GetAwaiter().GetResult();
    }

    private void OnJobFinished(object? sender, TransferJob job)
    {
        if (job.Status != TransferStatus.Completed)
        {
            return;
        }

        if (job.Direction == TransferDirection.Download)
        {
            if (!string.IsNullOrEmpty(Local.CurrentPath) && LocalPathHelper.IsSubPathOf(job.LocalPath, Local.CurrentPath))
            {
                _localRefreshTimer.Stop();
                _localRefreshTimer.Start();
            }
        }
        else if (Remote.IsConnected && job.Site.Id == Remote.Site?.Id)
        {
            var current = RemotePath.Normalize(Remote.CurrentPath);
            var prefix = current == "/" ? "/" : current + "/";
            if (RemotePath.Normalize(job.RemotePath).StartsWith(prefix, StringComparison.Ordinal))
            {
                _remoteRefreshTimer.Stop();
                _remoteRefreshTimer.Start();
            }
        }
    }

    private void OnQueueCompleted(object? sender, EventArgs e)
    {
        Transfers.RefreshTotals();
        var failed = Transfers.Failed.Count(j => j.Status == TransferStatus.Failed);
        if (failed > 0)
        {
            Notify("Transfers finished", $"{failed} transfer(s) failed. See the Failed tab.", InfoBarSeverity.Warning);
        }
        else if (Transfers.Completed.Count > 0)
        {
            Notify("Transfers finished", "All transfers completed successfully.", InfoBarSeverity.Success);
        }
    }

    private void OnRemoteEditChanged(object? sender, RemoteEditEntry entry)
    {
        _dispatcher.TryEnqueue(async () =>
        {
            var name = Path.GetFileName(entry.LocalPath);
            if (!await _dialogs.ConfirmAsync("File changed", $"\"{name}\" was modified. Upload it back to {entry.Site.Host}:{entry.RemotePath}?", "Upload"))
            {
                return;
            }

            var info = new FileInfo(entry.LocalPath);
            Queue.Enqueue(new TransferJob(entry.Site, TransferDirection.Upload, entry.LocalPath, entry.RemotePath, info.Exists ? info.Length : 0)
            {
                ConflictActionOverride = ConflictAction.Overwrite,
            });
        });
    }

    private async void OnLocalNavigated(object? sender, NavigatedEventArgs e)
    {
        if (!SyncBrowsing || _syncingBrowse || !Remote.IsConnected || string.IsNullOrEmpty(e.OldPath) || string.IsNullOrEmpty(e.NewPath))
        {
            return;
        }

        string? target = null;
        if (string.Equals(Local.GetParentPath(e.NewPath), e.OldPath, StringComparison.OrdinalIgnoreCase))
        {
            target = Remote.Combine(Remote.CurrentPath, Path.GetFileName(e.NewPath.TrimEnd('\\')));
        }
        else if (string.Equals(Local.GetParentPath(e.OldPath), e.NewPath, StringComparison.OrdinalIgnoreCase))
        {
            target = Remote.GetParentPath(Remote.CurrentPath);
        }

        if (target is null)
        {
            return;
        }

        _syncingBrowse = true;
        try
        {
            if (!await Remote.NavigateAsync(target))
            {
                Notify("Synchronized browsing", $"The server folder {target} does not exist.", InfoBarSeverity.Warning);
            }
        }
        finally
        {
            _syncingBrowse = false;
        }
    }

    private async void OnRemoteNavigated(object? sender, NavigatedEventArgs e)
    {
        if (!SyncBrowsing || _syncingBrowse || string.IsNullOrEmpty(e.OldPath) || string.IsNullOrEmpty(Local.CurrentPath))
        {
            return;
        }

        string? target = null;
        if (Remote.GetParentPath(e.NewPath) == e.OldPath)
        {
            target = Path.Combine(Local.CurrentPath, LocalPathHelper.SanitizeFileName(RemotePath.GetFileName(e.NewPath)));
        }
        else if (Remote.GetParentPath(e.OldPath) == e.NewPath)
        {
            target = Local.GetParentPath(Local.CurrentPath);
        }

        if (target is null)
        {
            return;
        }

        _syncingBrowse = true;
        try
        {
            if (!await Local.NavigateAsync(target))
            {
                Notify("Synchronized browsing", $"The local folder {target} does not exist.", InfoBarSeverity.Warning);
            }
        }
        finally
        {
            _syncingBrowse = false;
        }
    }

    partial void OnCompareEnabledChanged(bool value) => UpdateComparison();

    private void UpdateComparison()
    {
        var active = CompareEnabled && Remote.IsConnected && !string.IsNullOrEmpty(Local.CurrentPath);
        if (!active)
        {
            foreach (var entry in Local.AllEntries.Concat(Remote.AllEntries))
            {
                entry.CompareStatus = CompareStatus.None;
            }

            return;
        }

        var result = DirectoryComparer.Compare(
            Local.AllEntries.Where(e => e.IsRealEntry).Select(e => e.ToLocalItem()),
            Remote.AllEntries.Where(e => e.Remote is not null).Select(e => e.Remote!));
        foreach (var entry in Local.AllEntries)
        {
            entry.CompareStatus = result.Local.GetValueOrDefault(entry.Name);
        }

        foreach (var entry in Remote.AllEntries)
        {
            entry.CompareStatus = result.Remote.GetValueOrDefault(entry.Name);
        }
    }

    private DispatcherQueueTimer CreateTimer(TimeSpan interval, bool repeating, Action tick)
    {
        var timer = _dispatcher.CreateTimer();
        timer.Interval = interval;
        timer.IsRepeating = repeating;
        timer.Tick += (_, _) => tick();
        return timer;
    }
}
