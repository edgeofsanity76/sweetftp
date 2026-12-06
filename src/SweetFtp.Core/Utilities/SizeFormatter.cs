using System.Globalization;

namespace SweetFtp.Core.Utilities;

public static class SizeFormatter
{
    private static readonly string[] Units = ["B", "KB", "MB", "GB", "TB", "PB"];

    public static string Format(long bytes, CultureInfo? culture = null)
    {
        culture ??= CultureInfo.CurrentCulture;
        if (bytes < 0)
        {
            return string.Empty;
        }

        if (bytes < 1024)
        {
            return bytes.ToString(culture) + " B";
        }

        double value = bytes;
        var unit = 0;
        while (value >= 1024 && unit < Units.Length - 1)
        {
            value /= 1024;
            unit++;
        }

        return value.ToString(value >= 100 ? "0" : value >= 10 ? "0.0" : "0.00", culture) + " " + Units[unit];
    }

    public static string FormatSpeed(double bytesPerSecond, CultureInfo? culture = null) =>
        bytesPerSecond <= 0 ? "—" : Format((long)bytesPerSecond, culture) + "/s";

    public static string FormatDuration(TimeSpan? span)
    {
        if (span is null || span.Value < TimeSpan.Zero || span.Value.TotalDays > 30)
        {
            return "—";
        }

        var s = span.Value;
        return s.TotalHours >= 1 ? $"{(int)s.TotalHours}:{s.Minutes:00}:{s.Seconds:00}" : $"{s.Minutes:00}:{s.Seconds:00}";
    }
}
