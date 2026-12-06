namespace SweetFtp.Core.Models;

public enum LogLevel
{
    Info,
    Command,
    Response,
    Success,
    Warning,
    Error,
}

/// <summary>A line in the message log.</summary>
public sealed record LogEntry(DateTime Time, LogLevel Level, string Message, string? Source = null)
{
    public static LogEntry Create(LogLevel level, string message, string? source = null) => new(DateTime.Now, level, message, source);

    public override string ToString() => $"{Time:HH:mm:ss} [{Level}] {(Source is null ? string.Empty : Source + ": ")}{Message}";
}
