using SweetFtp.Core.Utilities;

namespace SweetFtp.App.ViewModels;

/// <summary>The local file system pane. The empty path shows "This PC" (all drives).</summary>
public sealed class LocalPaneViewModel : FilePaneViewModel
{
    public override string Title => "This PC";

    public override bool IsRemote => false;

    public override string? GetParentPath(string path)
    {
        if (string.IsNullOrEmpty(path))
        {
            return null;
        }

        var parent = Path.GetDirectoryName(path.TrimEnd(Path.DirectorySeparatorChar));
        return parent ?? string.Empty; // drive root → "This PC"
    }

    public override string Combine(string directory, string name) => Path.Combine(directory, name);

    protected override Task<List<FileEntry>> LoadEntriesAsync(string path) => Task.Run(() =>
    {
        if (string.IsNullOrEmpty(path))
        {
            return DriveInfo.GetDrives().Select(d =>
            {
                string description;
                try
                {
                    description = d.IsReady
                        ? $"{(string.IsNullOrEmpty(d.VolumeLabel) ? d.DriveType.ToString() : d.VolumeLabel)} · {SizeFormatter.Format(d.AvailableFreeSpace)} free"
                        : d.DriveType.ToString();
                }
                catch (IOException)
                {
                    description = d.DriveType.ToString();
                }

                return new FileEntry { Name = d.Name, FullPath = d.RootDirectory.FullName, Kind = EntryKind.Drive, Description = description };
            }).ToList();
        }

        var directory = new DirectoryInfo(path);
        if (!directory.Exists)
        {
            throw new DirectoryNotFoundException($"'{path}' does not exist.");
        }

        var options = new EnumerationOptions { IgnoreInaccessible = true, AttributesToSkip = 0, ReturnSpecialDirectories = false };
        var result = new List<FileEntry>();
        foreach (var info in directory.EnumerateFileSystemInfos("*", options))
        {
            var hidden = info.Attributes.HasFlag(FileAttributes.Hidden) || info.Attributes.HasFlag(FileAttributes.System);
            result.Add(info is FileInfo file
                ? new FileEntry
                {
                    Name = file.Name,
                    FullPath = file.FullName,
                    Kind = EntryKind.File,
                    Size = file.Length,
                    Modified = file.LastWriteTime,
                    IsHidden = hidden,
                    Permissions = file.IsReadOnly ? "read-only" : null,
                }
                : new FileEntry
                {
                    Name = info.Name,
                    FullPath = info.FullName,
                    Kind = EntryKind.Directory,
                    Modified = info.LastWriteTime,
                    IsHidden = hidden,
                });
        }

        return result;
    });

    public void CreateFolder(string name)
    {
        Directory.CreateDirectory(Path.Combine(CurrentPath, LocalPathHelper.SanitizeFileName(name)));
    }

    public void Rename(FileEntry entry, string newName)
    {
        var target = Path.Combine(Path.GetDirectoryName(entry.FullPath)!, newName);
        if (entry.Kind == EntryKind.Directory)
        {
            Directory.Move(entry.FullPath, target);
        }
        else
        {
            File.Move(entry.FullPath, target);
        }
    }
}
