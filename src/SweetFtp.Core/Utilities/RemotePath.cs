namespace SweetFtp.Core.Utilities;

/// <summary>Helpers for POSIX-style remote paths (always '/' separated).</summary>
public static class RemotePath
{
    public const char Separator = '/';

    public static string Normalize(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return "/";
        }

        path = path.Replace('\\', '/');
        var absolute = path.StartsWith('/');
        var stack = new List<string>();
        foreach (var segment in path.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (segment == ".")
            {
                continue;
            }

            if (segment == "..")
            {
                if (stack.Count > 0 && stack[^1] != "..")
                {
                    stack.RemoveAt(stack.Count - 1);
                }
                else if (!absolute)
                {
                    stack.Add("..");
                }

                continue;
            }

            stack.Add(segment);
        }

        var joined = string.Join('/', stack);
        return absolute ? "/" + joined : (joined.Length == 0 ? "." : joined);
    }

    public static string Combine(string basePath, params string[] parts)
    {
        var result = string.IsNullOrEmpty(basePath) ? "/" : basePath.Replace('\\', '/');
        foreach (var raw in parts)
        {
            if (string.IsNullOrEmpty(raw))
            {
                continue;
            }

            var part = raw.Replace('\\', '/');
            if (part.StartsWith('/'))
            {
                result = part;
                continue;
            }

            result = result.EndsWith('/') ? result + part : result + "/" + part;
        }

        return Normalize(result);
    }

    public static string GetParent(string path)
    {
        var normalized = Normalize(path);
        if (normalized == "/")
        {
            return "/";
        }

        var index = normalized.LastIndexOf('/');
        return index <= 0 ? "/" : normalized[..index];
    }

    public static string GetFileName(string path)
    {
        var normalized = Normalize(path);
        if (normalized == "/")
        {
            return string.Empty;
        }

        var index = normalized.LastIndexOf('/');
        return index < 0 ? normalized : normalized[(index + 1)..];
    }

    public static bool IsRoot(string path) => Normalize(path) == "/";

    /// <summary>Converts a relative local path (using '\') to a relative remote path.</summary>
    public static string FromLocalRelative(string relative) => relative.Replace(Path.DirectorySeparatorChar, '/').Replace(Path.AltDirectorySeparatorChar, '/');

    /// <summary>Converts a relative remote path to a local relative path, replacing characters invalid on Windows.</summary>
    public static string ToLocalRelative(string relative)
    {
        var parts = relative.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(LocalPathHelper.SanitizeFileName);
        return Path.Combine(parts.ToArray());
    }

    /// <summary>Breadcrumb segments, e.g. "/a/b" → ["/", "/a", "/a/b"].</summary>
    public static IReadOnlyList<(string Name, string Path)> Breadcrumbs(string path)
    {
        var list = new List<(string, string)> { ("/", "/") };
        var current = string.Empty;
        foreach (var segment in Normalize(path).Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            current += "/" + segment;
            list.Add((segment, current));
        }

        return list;
    }
}
