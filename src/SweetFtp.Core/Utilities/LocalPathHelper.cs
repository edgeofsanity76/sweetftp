namespace SweetFtp.Core.Utilities;

public static class LocalPathHelper
{
    private static readonly char[] InvalidFileNameChars = ['<', '>', ':', '"', '/', '\\', '|', '?', '*', '\0'];

    private static readonly HashSet<string> ReservedNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    /// <summary>Makes a remote file name safe to use on Windows.</summary>
    public static string SanitizeFileName(string name)
    {
        if (string.IsNullOrEmpty(name))
        {
            return "_";
        }

        var chars = name.Select(c => c < 32 || InvalidFileNameChars.Contains(c) ? '_' : c).ToArray();
        var result = new string(chars).TrimEnd('.', ' ');
        if (result.Length == 0)
        {
            result = "_";
        }

        var stem = Path.GetFileNameWithoutExtension(result);
        if (ReservedNames.Contains(stem))
        {
            result = "_" + result;
        }

        return result;
    }

    /// <summary>Returns "name (1).ext", "name (2).ext", ... until <paramref name="exists"/> returns false.</summary>
    public static string GetUniqueName(string fileName, Func<string, bool> exists)
    {
        if (!exists(fileName))
        {
            return fileName;
        }

        var stem = Path.GetFileNameWithoutExtension(fileName);
        var extension = Path.GetExtension(fileName);
        for (var i = 1; i < 10_000; i++)
        {
            var candidate = $"{stem} ({i}){extension}";
            if (!exists(candidate))
            {
                return candidate;
            }
        }

        return $"{stem} ({Guid.NewGuid():N}){extension}";
    }

    /// <summary>True if <paramref name="path"/> is (or is inside) <paramref name="folder"/>.</summary>
    public static bool IsSubPathOf(string path, string folder)
    {
        var full = Path.GetFullPath(path).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        var parent = Path.GetFullPath(folder).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        return full.StartsWith(parent, StringComparison.OrdinalIgnoreCase);
    }
}
