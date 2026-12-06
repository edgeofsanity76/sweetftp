using System.Collections.ObjectModel;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using SweetFtp.App.Services;
using SweetFtp.Core.Models;
using SweetFtp.Core.Storage;
using Windows.Storage.Pickers;

namespace SweetFtp.App.Views;

/// <summary>
/// Edits a working copy of the saved sites. Changes are written to disk when the user clicks Save or Connect.
/// </summary>
public sealed partial class SiteManagerDialog : ContentDialog
{
    private static readonly RemoteProtocol[] ProtocolOrder = [RemoteProtocol.FtpsExplicit, RemoteProtocol.FtpsImplicit, RemoteProtocol.Sftp, RemoteProtocol.Ftp];
    private static readonly LogonType[] LogonOrder = [LogonType.Normal, LogonType.Anonymous, LogonType.AskForPassword, LogonType.KeyFile];

    private readonly List<SiteProfile> _working;
    private readonly HashSet<Guid> _deleted = [];
    private readonly ObservableCollection<SiteProfile> _visible = [];
    private readonly IntPtr _hwnd;
    private SiteProfile? _current;
    private bool _loading;

    public SiteManagerDialog(IntPtr hwnd, SiteProfile? newSite = null, Guid? select = null)
    {
        InitializeComponent();
        _hwnd = hwnd;
        _working = AppServices.Sites.Sites.Select(s => s.Clone()).ToList();
        if (newSite is not null)
        {
            _working.Add(newSite);
            select = newSite.Id;
        }

        SitesList.ItemsSource = _visible;
        RefreshList(select ?? _working.OrderByDescending(s => s.LastConnected).FirstOrDefault()?.Id);
    }

    /// <summary>Set when the dialog was closed with Connect.</summary>
    public SiteProfile? SiteToConnect { get; private set; }

    private void RefreshList(Guid? select)
    {
        var query = SearchBox.Text?.Trim() ?? string.Empty;
        _visible.Clear();
        foreach (var site in _working
                     .Where(s => query.Length == 0
                                 || s.Name.Contains(query, StringComparison.CurrentCultureIgnoreCase)
                                 || s.Host.Contains(query, StringComparison.CurrentCultureIgnoreCase)
                                 || (s.Folder?.Contains(query, StringComparison.CurrentCultureIgnoreCase) ?? false))
                     .OrderBy(s => s.Folder ?? string.Empty, StringComparer.CurrentCultureIgnoreCase)
                     .ThenBy(s => s.Name, StringComparer.CurrentCultureIgnoreCase))
        {
            _visible.Add(site);
        }

        var target = _visible.FirstOrDefault(s => s.Id == select) ?? _visible.FirstOrDefault();
        SitesList.SelectedItem = target;
        if (target is null)
        {
            LoadForm(null);
        }
    }

    private void SitesList_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_loading)
        {
            return;
        }

        SaveForm();
        LoadForm(SitesList.SelectedItem as SiteProfile);
    }

    private void SitesList_DoubleTapped(object sender, DoubleTappedRoutedEventArgs e)
    {
        if (_current is not null && TryCommit())
        {
            SiteToConnect = _current;
            Hide();
        }
    }

    private void SearchBox_TextChanged(object sender, TextChangedEventArgs e)
    {
        SaveForm();
        RefreshList(_current?.Id);
    }

    private void LoadForm(SiteProfile? site)
    {
        _loading = true;
        _current = site;
        var hasSite = site is not null;
        foreach (var child in Editor.Children.OfType<Pivot>())
        {
            child.Visibility = hasSite ? Visibility.Visible : Visibility.Collapsed;
        }

        EmptyText.Visibility = hasSite ? Visibility.Collapsed : Visibility.Visible;
        IsPrimaryButtonEnabled = hasSite;
        if (site is null)
        {
            _loading = false;
            return;
        }

        NameBox.Text = site.Name;
        FolderBox.Text = site.Folder ?? string.Empty;
        ProtocolBox.SelectedIndex = Math.Max(0, Array.IndexOf(ProtocolOrder, site.Protocol));
        HostBox.Text = site.Host;
        PortBox.Value = site.Port > 0 ? site.Port : double.NaN;
        PortBox.PlaceholderText = SiteProfile.DefaultPort(site.Protocol).ToString(System.Globalization.CultureInfo.InvariantCulture);
        LogonBox.SelectedIndex = Math.Max(0, Array.IndexOf(LogonOrder, site.LogonType));
        UserBox.Text = site.Username;
        PasswordBox.Password = site.Password ?? string.Empty;
        KeyFileBox.Text = site.PrivateKeyPath ?? string.Empty;
        PassphraseBox.Password = site.PrivateKeyPassphrase ?? string.Empty;
        FavoriteSwitch.IsOn = site.IsFavorite;
        DataModeBox.SelectedIndex = site.DataConnectionMode == DataConnectionMode.Active ? 1 : 0;
        EncodingBox.Text = site.Encoding;
        RemoteDirBox.Text = site.InitialRemoteDirectory ?? string.Empty;
        LocalDirBox.Text = site.InitialLocalDirectory ?? string.Empty;
        TimeoutBox.Value = site.TimeoutSeconds;
        MaxConnBox.Value = site.MaxConnections;
        SyncBrowseBox.IsChecked = site.SynchronizedBrowsing;
        IgnoreCertBox.IsChecked = site.IgnoreCertificateErrors;
        NotesBox.Text = site.Notes ?? string.Empty;
        UpdateFieldStates();
        _loading = false;
    }

    private void SaveForm()
    {
        if (_current is not { } site || _loading)
        {
            return;
        }

        site.Name = string.IsNullOrWhiteSpace(NameBox.Text) ? HostBox.Text.Trim() : NameBox.Text.Trim();
        site.Folder = string.IsNullOrWhiteSpace(FolderBox.Text) ? null : FolderBox.Text.Trim().Trim('/');
        site.Protocol = ProtocolOrder[Math.Max(0, ProtocolBox.SelectedIndex)];
        site.Host = HostBox.Text.Trim();
        site.Port = double.IsNaN(PortBox.Value) ? 0 : (int)PortBox.Value;
        site.LogonType = LogonOrder[Math.Max(0, LogonBox.SelectedIndex)];
        site.Username = UserBox.Text.Trim();
        site.Password = string.IsNullOrEmpty(PasswordBox.Password) ? null : PasswordBox.Password;
        site.PrivateKeyPath = string.IsNullOrWhiteSpace(KeyFileBox.Text) ? null : KeyFileBox.Text.Trim();
        site.PrivateKeyPassphrase = string.IsNullOrEmpty(PassphraseBox.Password) ? null : PassphraseBox.Password;
        site.IsFavorite = FavoriteSwitch.IsOn;
        site.DataConnectionMode = DataModeBox.SelectedIndex == 1 ? DataConnectionMode.Active : DataConnectionMode.Passive;
        site.Encoding = string.IsNullOrWhiteSpace(EncodingBox.Text) ? "UTF-8" : EncodingBox.Text.Trim();
        site.InitialRemoteDirectory = string.IsNullOrWhiteSpace(RemoteDirBox.Text) ? null : RemoteDirBox.Text.Trim();
        site.InitialLocalDirectory = string.IsNullOrWhiteSpace(LocalDirBox.Text) ? null : LocalDirBox.Text.Trim();
        site.TimeoutSeconds = double.IsNaN(TimeoutBox.Value) ? 30 : (int)TimeoutBox.Value;
        site.MaxConnections = double.IsNaN(MaxConnBox.Value) ? 0 : (int)MaxConnBox.Value;
        site.SynchronizedBrowsing = SyncBrowseBox.IsChecked == true;
        site.IgnoreCertificateErrors = IgnoreCertBox.IsChecked == true;
        site.Notes = string.IsNullOrWhiteSpace(NotesBox.Text) ? null : NotesBox.Text;
    }

    private void UpdateFieldStates()
    {
        var protocol = ProtocolOrder[Math.Max(0, ProtocolBox.SelectedIndex)];
        var logon = LogonOrder[Math.Max(0, LogonBox.SelectedIndex)];
        UserBox.IsEnabled = logon != LogonType.Anonymous;
        PasswordBox.IsEnabled = logon is LogonType.Normal or LogonType.KeyFile;
        PasswordBox.Header = logon == LogonType.KeyFile ? "Password (optional fallback)" : "Password";
        KeyPanel.Visibility = protocol == RemoteProtocol.Sftp ? Visibility.Visible : Visibility.Collapsed;
        DataModeBox.IsEnabled = protocol != RemoteProtocol.Sftp;
        IgnoreCertBox.IsEnabled = protocol is RemoteProtocol.FtpsExplicit or RemoteProtocol.FtpsImplicit;
        PortBox.PlaceholderText = SiteProfile.DefaultPort(protocol).ToString(System.Globalization.CultureInfo.InvariantCulture);
    }

    private void ProtocolBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_loading)
        {
            UpdateFieldStates();
        }
    }

    private void LogonBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_loading)
        {
            UpdateFieldStates();
        }
    }

    private void FolderBox_TextChanged(AutoSuggestBox sender, AutoSuggestBoxTextChangedEventArgs args)
    {
        if (args.Reason == AutoSuggestionBoxTextChangeReason.UserInput)
        {
            sender.ItemsSource = _working.Select(s => s.Folder).Where(f => !string.IsNullOrEmpty(f) && f!.Contains(sender.Text, StringComparison.CurrentCultureIgnoreCase))
                .Distinct().ToList();
        }
    }

    private void New_Click(object sender, RoutedEventArgs e)
    {
        SaveForm();
        var site = new SiteProfile { Name = "New site", IsFavorite = true };
        _working.Add(site);
        SearchBox.Text = string.Empty;
        RefreshList(site.Id);
        NameBox.Focus(FocusState.Programmatic);
        NameBox.SelectAll();
    }

    private void Duplicate_Click(object sender, RoutedEventArgs e)
    {
        if (_current is null)
        {
            return;
        }

        SaveForm();
        var copy = _current.Clone();
        copy.Id = Guid.NewGuid();
        copy.Name += " (copy)";
        copy.LastConnected = null;
        _working.Add(copy);
        RefreshList(copy.Id);
    }

    private void Delete_Click(object sender, RoutedEventArgs e)
    {
        if (_current is null)
        {
            return;
        }

        _deleted.Add(_current.Id);
        _working.Remove(_current);
        _current = null;
        RefreshList(null);
    }

    private void Import_Click(object sender, RoutedEventArgs e)
    {
        ImportFrom(FileZillaImporter.DefaultSiteManagerPath, askIfMissing: true);
    }

    private async void ImportFrom(string path, bool askIfMissing)
    {
        try
        {
            if (!File.Exists(path) && askIfMissing)
            {
                var picker = new FileOpenPicker();
                picker.FileTypeFilter.Add(".xml");
                WinRT.Interop.InitializeWithWindow.Initialize(picker, _hwnd);
                var file = await picker.PickSingleFileAsync();
                if (file is null)
                {
                    return;
                }

                path = file.Path;
            }

            SaveForm();
            var imported = FileZillaImporter.ImportFile(path);
            _working.AddRange(imported);
            RefreshList(imported.FirstOrDefault()?.Id);
            ShowMessage($"Imported {imported.Count} site(s). Click Save to keep them.", InfoBarSeverity.Success);
        }
        catch (Exception ex)
        {
            ShowMessage("Import failed: " + ex.Message, InfoBarSeverity.Error);
        }
    }

    private async void BrowseKey_Click(object sender, RoutedEventArgs e)
    {
        var picker = new FileOpenPicker();
        picker.FileTypeFilter.Add("*");
        WinRT.Interop.InitializeWithWindow.Initialize(picker, _hwnd);
        var file = await picker.PickSingleFileAsync();
        if (file is not null)
        {
            KeyFileBox.Text = file.Path;
        }
    }

    private async void BrowseLocal_Click(object sender, RoutedEventArgs e)
    {
        var picker = new FolderPicker();
        picker.FileTypeFilter.Add("*");
        WinRT.Interop.InitializeWithWindow.Initialize(picker, _hwnd);
        var folder = await picker.PickSingleFolderAsync();
        if (folder is not null)
        {
            LocalDirBox.Text = folder.Path;
        }
    }

    private async void OnSaveClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        args.Cancel = true; // keep the dialog open
        if (TryCommit())
        {
            var deferral = args.GetDeferral();
            await PersistAsync();
            deferral.Complete();
            ShowMessage("Sites saved.", InfoBarSeverity.Success);
        }
    }

    private async void OnConnectClick(ContentDialog sender, ContentDialogButtonClickEventArgs args)
    {
        if (_current is null || !TryCommit())
        {
            args.Cancel = true;
            return;
        }

        var deferral = args.GetDeferral();
        await PersistAsync();
        SiteToConnect = _current;
        deferral.Complete();
    }

    private bool TryCommit()
    {
        SaveForm();
        var invalid = _working.FirstOrDefault(s => string.IsNullOrWhiteSpace(s.Host));
        if (invalid is not null)
        {
            SitesList.SelectedItem = invalid;
            ShowMessage($"\"{invalid.Name}\" needs a host name.", InfoBarSeverity.Warning);
            return false;
        }

        if (_current is { LogonType: LogonType.KeyFile, PrivateKeyPath: null or "" })
        {
            ShowMessage("Choose a private key file, or change the logon type.", InfoBarSeverity.Warning);
            return false;
        }

        return true;
    }

    private async Task PersistAsync()
    {
        foreach (var id in _deleted)
        {
            AppServices.Sites.Remove(id);
        }

        foreach (var site in _working)
        {
            AppServices.Sites.AddOrUpdate(site.Clone());
        }

        _deleted.Clear();
        try
        {
            await AppServices.Sites.SaveAsync();
        }
        catch (Exception ex)
        {
            ShowMessage("Could not save sites: " + ex.Message, InfoBarSeverity.Error);
        }
    }

    private void ShowMessage(string message, InfoBarSeverity severity)
    {
        ValidationBar.Message = message;
        ValidationBar.Severity = severity;
        ValidationBar.IsOpen = true;
    }
}
