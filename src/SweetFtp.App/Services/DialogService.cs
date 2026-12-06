using System.Globalization;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Media;
using SweetFtp.Core.Models;
using SweetFtp.Core.Storage;
using SweetFtp.Core.Transfers;
using SweetFtp.Core.Utilities;

namespace SweetFtp.App.Services;

public sealed record SyncRequest(SyncDirection Direction, bool DeleteExtraneous, bool CompareTimestamps);

/// <summary>Shows ContentDialogs. Only one dialog can be open at a time, so calls are queued.</summary>
public sealed class DialogService(Func<XamlRoot?> xamlRoot)
{
    private readonly SemaphoreSlim _gate = new(1, 1);

    public async Task<ContentDialogResult> ShowAsync(ContentDialog dialog)
    {
        await _gate.WaitAsync();
        try
        {
            dialog.XamlRoot = xamlRoot();
            if (dialog.XamlRoot?.Content is FrameworkElement root)
            {
                dialog.RequestedTheme = root.ActualTheme;
            }

            dialog.Style ??= Application.Current.Resources["DefaultContentDialogStyle"] as Style;
            return await dialog.ShowAsync();
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task ShowMessageAsync(string title, string message)
    {
        await ShowAsync(new ContentDialog
        {
            Title = title,
            Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true },
            CloseButtonText = "OK",
        });
    }

    public async Task<bool> ConfirmAsync(string title, string message, string primaryText = "OK", bool destructive = false)
    {
        var dialog = new ContentDialog
        {
            Title = title,
            Content = new TextBlock { Text = message, TextWrapping = TextWrapping.Wrap },
            PrimaryButtonText = primaryText,
            CloseButtonText = "Cancel",
            DefaultButton = destructive ? ContentDialogButton.Close : ContentDialogButton.Primary,
        };
        return await ShowAsync(dialog) == ContentDialogResult.Primary;
    }

    public async Task<string?> PromptTextAsync(string title, string label, string initial = "", bool selectStem = false, string primaryText = "OK")
    {
        var box = new TextBox { Header = label, Text = initial, MinWidth = 380 };
        box.Loaded += (_, _) =>
        {
            box.Focus(FocusState.Programmatic);
            var dot = initial.LastIndexOf('.');
            if (selectStem && dot > 0)
            {
                box.Select(0, dot);
            }
            else
            {
                box.SelectAll();
            }
        };

        var dialog = new ContentDialog
        {
            Title = title,
            Content = box,
            PrimaryButtonText = primaryText,
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
        };
        box.KeyDown += (_, e) =>
        {
            if (e.Key == Windows.System.VirtualKey.Enter)
            {
                dialog.Hide();
                box.Tag = "enter";
            }
        };

        var result = await ShowAsync(dialog);
        var accepted = result == ContentDialogResult.Primary || Equals(box.Tag, "enter");
        return accepted && !string.IsNullOrWhiteSpace(box.Text) ? box.Text.Trim() : null;
    }

    public async Task<string?> PromptPasswordAsync(SiteProfile site)
    {
        var box = new PasswordBox { Header = $"Password for {site.EffectiveUsername}@{site.Host}", MinWidth = 380 };
        box.Loaded += (_, _) => box.Focus(FocusState.Programmatic);
        var dialog = new ContentDialog
        {
            Title = "Enter password",
            Content = box,
            PrimaryButtonText = "Connect",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
        };
        return await ShowAsync(dialog) == ContentDialogResult.Primary ? box.Password : null;
    }

    public async Task<ConflictResolution> ShowConflictAsync(TransferConflict conflict)
    {
        var job = conflict.Job;
        var isUpload = job.Direction == TransferDirection.Upload;
        string Describe(long size, DateTime? utc) => $"{SizeFormatter.Format(size)}{(utc is { } d ? " · modified " + d.ToLocalTime().ToString("g", CultureInfo.CurrentCulture) : string.Empty)}";

        var panel = new StackPanel { Spacing = 10, MinWidth = 460 };
        panel.Children.Add(new TextBlock
        {
            Text = $"The {(isUpload ? "server" : "local")} file already exists:",
            TextWrapping = TextWrapping.Wrap,
        });
        panel.Children.Add(new TextBlock { Text = job.Destination, FontWeight = FontWeights.SemiBold, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true });
        panel.Children.Add(Labeled("Source", Describe(conflict.SourceSize, conflict.SourceModifiedUtc)));
        panel.Children.Add(Labeled("Existing", Describe(conflict.DestinationSize, conflict.DestinationModifiedUtc)));

        var options = new RadioButtons { Header = "Action" };
        var actions = new (string Label, ConflictAction Action)[]
        {
            ("Overwrite", ConflictAction.Overwrite),
            ("Overwrite if source is newer", ConflictAction.OverwriteIfNewer),
            ("Overwrite if size or date differs", ConflictAction.OverwriteIfDifferent),
            ("Resume (continue partial file)", ConflictAction.Resume),
            ("Keep both (rename new file)", ConflictAction.Rename),
            ("Skip", ConflictAction.Skip),
        };
        foreach (var (label, _) in actions)
        {
            options.Items.Add(label);
        }

        options.SelectedIndex = conflict.DestinationSize < conflict.SourceSize && conflict.DestinationSize > 0 ? 3 : 0;
        panel.Children.Add(options);

        var applyAll = new CheckBox { Content = "Apply to all remaining conflicts" };
        panel.Children.Add(applyAll);

        var dialog = new ContentDialog
        {
            Title = "File exists",
            Content = panel,
            PrimaryButtonText = "OK",
            CloseButtonText = "Skip",
            DefaultButton = ContentDialogButton.Primary,
        };

        var result = await ShowAsync(dialog);
        if (result != ContentDialogResult.Primary || options.SelectedIndex < 0)
        {
            return new ConflictResolution(ConflictAction.Skip, applyAll.IsChecked == true);
        }

        return new ConflictResolution(actions[options.SelectedIndex].Action, applyAll.IsChecked == true);
    }

    public async Task<HostPromptResult> ShowHostKeyAsync(ServerIdentity identity, HostTrustStatus status)
    {
        var changed = status == HostTrustStatus.Changed;
        var kind = identity.Kind == ServerIdentityKind.SshHostKey ? "host key" : "certificate";
        var panel = new StackPanel { Spacing = 10, MaxWidth = 560 };
        if (changed)
        {
            panel.Children.Add(new InfoBar
            {
                IsOpen = true,
                IsClosable = false,
                Severity = InfoBarSeverity.Error,
                Title = "WARNING: the server's " + kind + " has changed!",
                Message = "This can mean someone is intercepting your connection (man-in-the-middle attack), or the server was reinstalled. Only continue if you are sure.",
            });
        }
        else
        {
            panel.Children.Add(new TextBlock
            {
                Text = identity.Kind == ServerIdentityKind.SshHostKey
                    ? "The server's host key is not known. Verify the fingerprint with the server administrator before trusting it."
                    : "The server's certificate could not be verified (self-signed, expired or name mismatch).",
                TextWrapping = TextWrapping.Wrap,
            });
        }

        panel.Children.Add(Labeled("Server", $"{identity.Host}:{identity.Port}"));
        panel.Children.Add(Labeled("Algorithm", identity.Algorithm));
        panel.Children.Add(new TextBlock { Text = "Fingerprint (SHA-256)", Foreground = SecondaryBrush() });
        panel.Children.Add(new TextBlock { Text = identity.Fingerprint, FontFamily = new FontFamily("Consolas"), TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true });
        panel.Children.Add(new TextBlock { Text = identity.Details, TextWrapping = TextWrapping.Wrap, Foreground = SecondaryBrush(), IsTextSelectionEnabled = true });

        var dialog = new ContentDialog
        {
            Title = changed ? "Server identity changed" : "Unknown server " + kind,
            Content = panel,
            PrimaryButtonText = "Trust always",
            SecondaryButtonText = "Trust once",
            CloseButtonText = "Disconnect",
            DefaultButton = changed ? ContentDialogButton.Close : ContentDialogButton.Primary,
        };

        return await ShowAsync(dialog) switch
        {
            ContentDialogResult.Primary => HostPromptResult.TrustAlways,
            ContentDialogResult.Secondary => HostPromptResult.TrustOnce,
            _ => HostPromptResult.Reject,
        };
    }

    /// <summary>Shows the chmod editor. Returns octal digits (e.g. 755) and whether to recurse, or null.</summary>
    public async Task<(int Octal, bool Recursive)?> ShowPermissionsAsync(string title, int? currentMode, bool allowRecursive)
    {
        var mode = currentMode ?? 0x1A4; // 644
        var grid = new Grid { ColumnSpacing = 16, RowSpacing = 6 };
        for (var i = 0; i < 4; i++)
        {
            grid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        }

        for (var i = 0; i < 4; i++)
        {
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
        }

        string[] who = ["Owner", "Group", "Public"];
        string[] what = ["Read", "Write", "Execute"];
        for (var c = 0; c < 3; c++)
        {
            var header = new TextBlock { Text = what[c], Foreground = SecondaryBrush() };
            Grid.SetColumn(header, c + 1);
            grid.Children.Add(header);
        }

        var boxes = new CheckBox[9];
        var octalBox = new TextBox { Header = "Numeric value", Width = 140, MaxLength = 4 };
        var updating = false;

        void SyncText()
        {
            if (updating)
            {
                return;
            }

            updating = true;
            var m = 0;
            for (var i = 0; i < 9; i++)
            {
                if (boxes[i].IsChecked == true)
                {
                    m |= 1 << (8 - i);
                }
            }

            mode = (mode & 0xE00) | m;
            octalBox.Text = Permissions.ModeToOctalDigits(mode).ToString("000", CultureInfo.InvariantCulture);
            updating = false;
        }

        for (var r = 0; r < 3; r++)
        {
            var label = new TextBlock { Text = who[r], VerticalAlignment = VerticalAlignment.Center };
            Grid.SetRow(label, r + 1);
            grid.Children.Add(label);
            for (var c = 0; c < 3; c++)
            {
                var index = (r * 3) + c;
                var box = new CheckBox { IsChecked = (mode & (1 << (8 - index))) != 0, MinWidth = 0 };
                box.Checked += (_, _) => SyncText();
                box.Unchecked += (_, _) => SyncText();
                Grid.SetRow(box, r + 1);
                Grid.SetColumn(box, c + 1);
                grid.Children.Add(box);
                boxes[index] = box;
            }
        }

        octalBox.Text = Permissions.ModeToOctalDigits(mode).ToString("000", CultureInfo.InvariantCulture);
        octalBox.TextChanged += (_, _) =>
        {
            if (updating || octalBox.Text.Length < 3 || !octalBox.Text.All(ch => ch is >= '0' and <= '7'))
            {
                return;
            }

            updating = true;
            mode = Permissions.OctalDigitsToMode(int.Parse(octalBox.Text, CultureInfo.InvariantCulture));
            for (var i = 0; i < 9; i++)
            {
                boxes[i].IsChecked = (mode & (1 << (8 - i))) != 0;
            }

            updating = false;
        };

        var recursive = new CheckBox { Content = "Apply to all files and folders inside", Visibility = allowRecursive ? Visibility.Visible : Visibility.Collapsed };
        var panel = new StackPanel { Spacing = 14 };
        panel.Children.Add(grid);
        panel.Children.Add(octalBox);
        panel.Children.Add(recursive);

        var dialog = new ContentDialog
        {
            Title = title,
            Content = panel,
            PrimaryButtonText = "Apply",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
        };

        if (await ShowAsync(dialog) != ContentDialogResult.Primary)
        {
            return null;
        }

        return (Permissions.ModeToOctalDigits(mode), recursive.IsChecked == true);
    }

    public async Task<SyncRequest?> ShowSynchronizeAsync(string localPath, string remotePath)
    {
        var direction = new RadioButtons { Header = "Direction" };
        direction.Items.Add($"Upload: make the server match this PC");
        direction.Items.Add($"Download: make this PC match the server");
        direction.SelectedIndex = 0;
        var timestamps = new CheckBox { Content = "Compare modification times (otherwise sizes only)", IsChecked = true };
        var delete = new CheckBox { Content = "Delete files that do not exist at the source (mirror)" };

        var panel = new StackPanel { Spacing = 12, MinWidth = 480 };
        panel.Children.Add(Labeled("Local", localPath));
        panel.Children.Add(Labeled("Remote", remotePath));
        panel.Children.Add(direction);
        panel.Children.Add(timestamps);
        panel.Children.Add(delete);

        var dialog = new ContentDialog
        {
            Title = "Synchronize folders",
            Content = panel,
            PrimaryButtonText = "Preview",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
        };

        if (await ShowAsync(dialog) != ContentDialogResult.Primary)
        {
            return null;
        }

        return new SyncRequest(direction.SelectedIndex == 1 ? SyncDirection.RemoteToLocal : SyncDirection.LocalToRemote, delete.IsChecked == true, timestamps.IsChecked == true);
    }

    public async Task<bool> ShowSettingsAsync(AppSettings settings)
    {
        NumberBox Number(string header, double value, double min, double max) => new()
        {
            Header = header,
            Value = value,
            Minimum = min,
            Maximum = max,
            SpinButtonPlacementMode = NumberBoxSpinButtonPlacementMode.Inline,
            SmallChange = 1,
            Width = 220,
            HorizontalAlignment = HorizontalAlignment.Left,
        };

        var concurrency = Number("Simultaneous transfers", settings.MaxConcurrentTransfers, 1, 32);
        var retries = Number("Retry failed transfers (times)", settings.RetryCount, 0, 20);
        var upLimit = Number("Upload limit (KB/s, 0 = unlimited)", settings.UploadLimitKBps, 0, 10_000_000);
        var downLimit = Number("Download limit (KB/s, 0 = unlimited)", settings.DownloadLimitKBps, 0, 10_000_000);
        var keepAlive = Number("Keep-alive interval (seconds, 0 = off)", settings.KeepAliveSeconds, 0, 3600);

        var conflict = new ComboBox { Header = "When a file already exists", Width = 320 };
        var conflictValues = new (string, ConflictAction)[]
        {
            ("Ask me", ConflictAction.Ask),
            ("Overwrite", ConflictAction.Overwrite),
            ("Overwrite if source is newer", ConflictAction.OverwriteIfNewer),
            ("Overwrite if size or date differs", ConflictAction.OverwriteIfDifferent),
            ("Resume", ConflictAction.Resume),
            ("Keep both (rename)", ConflictAction.Rename),
            ("Skip", ConflictAction.Skip),
        };
        foreach (var (label, _) in conflictValues)
        {
            conflict.Items.Add(label);
        }

        conflict.SelectedIndex = Math.Max(0, Array.FindIndex(conflictValues, v => v.Item2 == settings.DefaultConflictAction));

        var theme = new ComboBox { Header = "Theme", Width = 220 };
        foreach (var t in Enum.GetNames<AppTheme>())
        {
            theme.Items.Add(t);
        }

        theme.SelectedIndex = (int)settings.Theme;

        var preserve = new ToggleSwitch { Header = "Preserve file modification times", IsOn = settings.PreserveTimestamps };
        var hidden = new ToggleSwitch { Header = "Show hidden files", IsOn = settings.ShowHiddenFiles };
        var confirmDelete = new ToggleSwitch { Header = "Confirm before deleting", IsOn = settings.ConfirmDelete };
        var doubleClick = new ToggleSwitch { Header = "Double-click on a file", OnContent = "Transfers it", OffContent = "Opens it", IsOn = settings.DoubleClickTransfers };
        var exclude = new TextBox { Header = "Skip these files when transferring folders (wildcards, separated by ;)", Text = settings.ExcludePatterns };

        var left = new StackPanel { Spacing = 12 };
        left.Children.Add(new TextBlock { Text = "Transfers", Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"] });
        left.Children.Add(concurrency);
        left.Children.Add(retries);
        left.Children.Add(upLimit);
        left.Children.Add(downLimit);
        left.Children.Add(conflict);
        left.Children.Add(preserve);

        var right = new StackPanel { Spacing = 12 };
        right.Children.Add(new TextBlock { Text = "Interface", Style = (Style)Application.Current.Resources["BodyStrongTextBlockStyle"] });
        right.Children.Add(theme);
        right.Children.Add(hidden);
        right.Children.Add(confirmDelete);
        right.Children.Add(doubleClick);
        right.Children.Add(keepAlive);

        var columns = new Grid { ColumnSpacing = 32 };
        columns.ColumnDefinitions.Add(new ColumnDefinition());
        columns.ColumnDefinitions.Add(new ColumnDefinition());
        Grid.SetColumn(right, 1);
        columns.Children.Add(left);
        columns.Children.Add(right);

        var root = new StackPanel { Spacing = 16, MinWidth = 640 };
        root.Children.Add(columns);
        root.Children.Add(exclude);

        var dialog = new ContentDialog
        {
            Title = "Settings",
            Content = new ScrollViewer { Content = root, MaxHeight = 600 },
            PrimaryButtonText = "Save",
            CloseButtonText = "Cancel",
            DefaultButton = ContentDialogButton.Primary,
        };

        if (await ShowAsync(dialog) != ContentDialogResult.Primary)
        {
            return false;
        }

        static int Int(NumberBox box, int fallback) => double.IsNaN(box.Value) ? fallback : (int)Math.Round(box.Value);
        settings.MaxConcurrentTransfers = Int(concurrency, 4);
        settings.RetryCount = Int(retries, 3);
        settings.UploadLimitKBps = Int(upLimit, 0);
        settings.DownloadLimitKBps = Int(downLimit, 0);
        settings.KeepAliveSeconds = Int(keepAlive, 60);
        settings.DefaultConflictAction = conflictValues[Math.Max(0, conflict.SelectedIndex)].Item2;
        settings.Theme = (AppTheme)Math.Max(0, theme.SelectedIndex);
        settings.PreserveTimestamps = preserve.IsOn;
        settings.ShowHiddenFiles = hidden.IsOn;
        settings.ConfirmDelete = confirmDelete.IsOn;
        settings.DoubleClickTransfers = doubleClick.IsOn;
        settings.ExcludePatterns = exclude.Text;
        return true;
    }

    public async Task ShowAboutAsync()
    {
        var version = typeof(DialogService).Assembly.GetName().Version?.ToString(3) ?? "1.0.0";
        var panel = new StackPanel { Spacing = 8 };
        panel.Children.Add(new TextBlock { Text = $"SweetFTP {version}", Style = (Style)Application.Current.Resources["SubtitleTextBlockStyle"] });
        panel.Children.Add(new TextBlock { Text = "A friendly FTP, FTPS and SFTP client for Windows.", TextWrapping = TextWrapping.Wrap });
        panel.Children.Add(new TextBlock { Text = "Built with WinUI 3, FluentFTP and SSH.NET.", Foreground = SecondaryBrush() });
        panel.Children.Add(new TextBlock { Text = $"Settings folder: {JsonFile.AppDataDirectory}", Foreground = SecondaryBrush(), TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true });
        await ShowAsync(new ContentDialog { Title = "About", Content = panel, CloseButtonText = "Close" });
    }

    private static FrameworkElement Labeled(string label, string value)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8 };
        panel.Children.Add(new TextBlock { Text = label + ":", Foreground = SecondaryBrush(), MinWidth = 80 });
        panel.Children.Add(new TextBlock { Text = value, TextWrapping = TextWrapping.Wrap, IsTextSelectionEnabled = true, MaxWidth = 460 });
        return panel;
    }

    private static Brush SecondaryBrush() => (Brush)Application.Current.Resources["TextFillColorSecondaryBrush"];
}
