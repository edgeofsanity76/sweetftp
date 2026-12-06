using SweetFtp.Core.Storage;

namespace SweetFtp.App.Services;

/// <summary>Appends unexpected exceptions to %APPDATA%\SweetFTP\error.log.</summary>
public static class CrashLog
{
    private static readonly Lock Gate = new();

    public static string FilePath => Path.Combine(JsonFile.AppDataDirectory, "error.log");

    public static void Write(Exception? exception)
    {
        if (exception is null)
        {
            return;
        }

        try
        {
            lock (Gate)
            {
                File.AppendAllText(FilePath, $"[{DateTime.Now:O}] {exception}{Environment.NewLine}{Environment.NewLine}");
            }
        }
        catch (IOException)
        {
        }
    }
}
