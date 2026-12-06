namespace SweetFtp.Core.Models;

public enum RemoteItemType
{
    File,
    Directory,
    Link,
}

/// <summary>A file system entry on the server.</summary>
public sealed record RemoteItem(
    string Name,
    string FullPath,
    RemoteItemType Type,
    long Size,
    DateTime? ModifiedUtc,
    string? Permissions = null,
    string? Owner = null,
    string? Group = null,
    string? LinkTarget = null)
{
    public bool IsDirectory => Type == RemoteItemType.Directory;

    /// <summary>True for "." and ".." pseudo entries, which callers normally skip.</summary>
    public bool IsDotEntry => Name is "." or "..";
}

/// <summary>A file system entry on the local machine (used for comparisons and planning).</summary>
public sealed record LocalItem(string Name, string FullPath, bool IsDirectory, long Size, DateTime ModifiedUtc)
{
    public static LocalItem From(FileSystemInfo info) => info switch
    {
        FileInfo f => new LocalItem(f.Name, f.FullName, false, f.Length, f.LastWriteTimeUtc),
        _ => new LocalItem(info.Name, info.FullName, true, 0, info.LastWriteTimeUtc),
    };
}
