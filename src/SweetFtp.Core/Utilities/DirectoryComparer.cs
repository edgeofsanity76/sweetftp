using SweetFtp.Core.Models;

namespace SweetFtp.Core.Utilities;

public enum CompareStatus
{
    None,
    Same,
    OnlyLocal,
    OnlyRemote,
    LocalNewer,
    RemoteNewer,
    SizeDiffers,
    TypeMismatch,
}

/// <summary>Compares a local and a remote directory listing by name, size and timestamp.</summary>
public static class DirectoryComparer
{
    /// <summary>Timestamps closer than this are considered equal (FTP MDTM granularity, DST, FAT etc.).</summary>
    public static TimeSpan DefaultTolerance { get; } = TimeSpan.FromSeconds(2);

    public sealed record Result(IReadOnlyDictionary<string, CompareStatus> Local, IReadOnlyDictionary<string, CompareStatus> Remote);

    public static Result Compare(
        IEnumerable<LocalItem> local,
        IEnumerable<RemoteItem> remote,
        bool compareTimestamps = true,
        TimeSpan? tolerance = null,
        bool ignoreCase = true)
    {
        var comparer = ignoreCase ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;
        var tol = tolerance ?? DefaultTolerance;
        var localMap = new Dictionary<string, LocalItem>(comparer);
        foreach (var l in local)
        {
            localMap.TryAdd(l.Name, l);
        }

        var remoteMap = new Dictionary<string, RemoteItem>(comparer);
        foreach (var r in remote.Where(r => !r.IsDotEntry))
        {
            remoteMap.TryAdd(r.Name, r);
        }

        var localResult = new Dictionary<string, CompareStatus>(comparer);
        var remoteResult = new Dictionary<string, CompareStatus>(comparer);

        foreach (var (name, l) in localMap)
        {
            if (!remoteMap.TryGetValue(name, out var r))
            {
                localResult[name] = CompareStatus.OnlyLocal;
                continue;
            }

            var status = CompareEntries(l, r, compareTimestamps, tol);
            localResult[name] = status;
            remoteResult[name] = status;
        }

        foreach (var name in remoteMap.Keys)
        {
            if (!localMap.ContainsKey(name))
            {
                remoteResult[name] = CompareStatus.OnlyRemote;
            }
        }

        return new Result(localResult, remoteResult);
    }

    public static CompareStatus CompareEntries(LocalItem l, RemoteItem r, bool compareTimestamps, TimeSpan tolerance)
    {
        if (l.IsDirectory != r.IsDirectory)
        {
            return CompareStatus.TypeMismatch;
        }

        if (l.IsDirectory)
        {
            return CompareStatus.Same;
        }

        if (compareTimestamps && r.ModifiedUtc is { } rTime)
        {
            var delta = l.ModifiedUtc - rTime;
            if (delta > tolerance)
            {
                return CompareStatus.LocalNewer;
            }

            if (delta < -tolerance)
            {
                return CompareStatus.RemoteNewer;
            }
        }

        return l.Size == r.Size ? CompareStatus.Same : CompareStatus.SizeDiffers;
    }
}
