using Microsoft.UI;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Media;
using SweetFtp.Core.Models;
using Windows.UI;

namespace SweetFtp.App.Converters;

/// <summary>Static functions used from x:Bind expressions.</summary>
public static class Bind
{
    private static readonly Dictionary<LogLevel, SolidColorBrush> LogBrushes = [];

    public static bool NotEmpty(string? value) => !string.IsNullOrEmpty(value);

    public static bool Not(bool value) => !value;

    public static Visibility VisibleIf(bool value) => value ? Visibility.Visible : Visibility.Collapsed;

    public static Visibility CollapsedIf(bool value) => value ? Visibility.Collapsed : Visibility.Visible;

    public static Visibility VisibleIfText(string? value) => string.IsNullOrEmpty(value) ? Visibility.Collapsed : Visibility.Visible;

    public static Visibility CollapsedIfText(string? value) => string.IsNullOrEmpty(value) ? Visibility.Visible : Visibility.Collapsed;

    public static Visibility VisibleIfAny(int count) => count > 0 ? Visibility.Visible : Visibility.Collapsed;

    public static Visibility VisibleIfNone(int count) => count == 0 ? Visibility.Visible : Visibility.Collapsed;

    public static string SortLabel(string label, string column, bool descending) =>
        string.Equals(label, column, StringComparison.Ordinal) ? $"{label} {(descending ? "▾" : "▴")}" : label;

    public static string Time(DateTime time) => time.ToString("HH:mm:ss");

    public static string PauseGlyph(bool paused) => paused ? "" : "";

    public static string PauseLabel(bool paused) => paused ? "Resume" : "Pause";

    public static string LockGlyph(bool connected) => connected ? "" : "";

    public static Brush LogBrush(LogLevel level)
    {
        if (!LogBrushes.TryGetValue(level, out var brush))
        {
            var color = level switch
            {
                LogLevel.Command => Color.FromArgb(255, 0x4F, 0x8C, 0xFF),
                LogLevel.Response => Color.FromArgb(255, 0x2E, 0xA0, 0x6A),
                LogLevel.Success => Color.FromArgb(255, 0x2E, 0xA0, 0x6A),
                LogLevel.Warning => Color.FromArgb(255, 0xE0, 0x8E, 0x0B),
                LogLevel.Error => Color.FromArgb(255, 0xE5, 0x39, 0x35),
                _ => Colors.Gray,
            };
            brush = new SolidColorBrush(color);
            LogBrushes[level] = brush;
        }

        return brush;
    }
}
