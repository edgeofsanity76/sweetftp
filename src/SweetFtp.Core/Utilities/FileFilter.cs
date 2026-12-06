using System.Text.RegularExpressions;

namespace SweetFtp.Core.Utilities;

/// <summary>
/// Matches file names against a list of wildcard patterns separated by ';' or ',' (e.g. "*.tmp; Thumbs.db; .git").
/// Matching is case-insensitive.
/// </summary>
public sealed class FileFilter
{
    private readonly Regex[] _patterns;

    public FileFilter(string? patterns)
    {
        Patterns = patterns ?? string.Empty;
        _patterns = Patterns
            .Split([';', ','], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(WildcardToRegex)
            .ToArray();
    }

    public static FileFilter Empty { get; } = new(null);

    public string Patterns { get; }

    public bool IsEmpty => _patterns.Length == 0;

    public bool IsMatch(string fileName) => _patterns.Any(p => p.IsMatch(fileName));

    /// <summary>For a quick "type to filter" box: an empty filter matches everything; text without wildcards matches as a substring.</summary>
    public static bool QuickMatch(string fileName, string? filterText)
    {
        if (string.IsNullOrWhiteSpace(filterText))
        {
            return true;
        }

        filterText = filterText.Trim();
        if (filterText.Contains('*') || filterText.Contains('?'))
        {
            return new FileFilter(filterText).IsMatch(fileName);
        }

        return fileName.Contains(filterText, StringComparison.OrdinalIgnoreCase);
    }

    private static Regex WildcardToRegex(string pattern)
    {
        var escaped = Regex.Escape(pattern).Replace(@"\*", ".*").Replace(@"\?", ".");
        return new Regex("^" + escaped + "$", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    }
}
