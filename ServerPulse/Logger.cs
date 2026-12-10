using System;
using System.IO;

namespace ServerPulse;

public static class Logger
{
    private static readonly object SyncLock = new();

    private static readonly string LogDirectory =
        Path.Combine(AppContext.BaseDirectory, "logs");

    private static readonly string LogFile =
        Path.Combine(LogDirectory, "serverpulse.log");

    public static void Info(string message) => WriteLog("INFO", message);

    public static void Warning(string message) => WriteLog("WARNING", message);

    public static void Error(string message) => WriteLog("ERROR", message);

    private static void WriteLog(string level, string message)
    {
        try
        {
            Directory.CreateDirectory(LogDirectory);

            string timestamp = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss");
            string logEntry = $"[{timestamp}] {level} - {message}{Environment.NewLine}";

            lock (SyncLock)
            {
                File.AppendAllText(LogFile, logEntry);
            }
        }
        catch (IOException ex)
        {
            Console.Error.WriteLine($"Logging I/O error: {ex.Message}");
        }
        catch (UnauthorizedAccessException ex)
        {
            Console.Error.WriteLine($"Logging permission error: {ex.Message}");
        }
    }
}
