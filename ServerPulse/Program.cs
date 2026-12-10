
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Management;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Threading;

internal class Program
{
    private static readonly string BaseDirectory = AppContext.BaseDirectory;
    private static readonly string LogDirectory = Path.Combine(BaseDirectory, "logs");
    private static readonly string ReportDirectory = Path.Combine(BaseDirectory, "reports");
    private static readonly string LogFilePath = Path.Combine(LogDirectory, "serverpulse.log");

    private static ServerPulseConfig _config = new();

    private static readonly Queue<double> CpuHistory = new();
    private static readonly Queue<double> RamHistory = new();

    private static double _lastCpu;
    private static double _lastRam;
    private static double _lastNetworkSent;
    private static double _lastNetworkReceived;
    private static DateTime _lastNetworkSample = DateTime.MinValue;

    private static bool _cpuWarningActive;
    private static bool _ramWarningActive;

    private static bool IsMonitorableNetworkAdapter(NetworkInterface adapter)
    {
        if (adapter.OperationalStatus != OperationalStatus.Up)
            return false;

        if (adapter.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
            return false;

        string description = adapter.Description ?? string.Empty;
        string name = adapter.Name ?? string.Empty;

        string[] excludedTerms =
        {
            "WFP",
            "QoS",
            "LightWeight Filter",
            "Virtual"
        };

        return !excludedTerms.Any(term =>
            description.Contains(term, StringComparison.OrdinalIgnoreCase) ||
            name.Contains(term, StringComparison.OrdinalIgnoreCase));
    }

    private static List<string> GetHardwareSnapshot()
    {
        List<string> hardwareDetails = new();

        try
        {
            using ManagementObjectSearcher cpuSearcher =
                new("SELECT Name FROM Win32_Processor");

            foreach (ManagementObject item in cpuSearcher.Get())
            {
                string name = item["Name"]?.ToString() ?? "Unknown CPU";
                hardwareDetails.Add($"CPU: {name}");
            }
        }
        catch (Exception ex)
        {
            hardwareDetails.Add($"CPU information unavailable: {ex.Message}");
        }

        try
        {
            using ManagementObjectSearcher memorySearcher =
                new("SELECT Capacity FROM Win32_PhysicalMemory");

            int index = 1;

            foreach (ManagementObject item in memorySearcher.Get())
            {
                string capacity = item["Capacity"]?.ToString() ?? "0";

                if (ulong.TryParse(capacity, out ulong bytes))
                {
                    double gigabytes = bytes / 1024d / 1024d / 1024d;
                    hardwareDetails.Add($"RAM Module {index}: {gigabytes:F2} GB");
                    index++;
                }
            }
        }
        catch (Exception ex)
        {
            hardwareDetails.Add($"RAM information unavailable: {ex.Message}");
        }

        foreach (DriveInfo drive in DriveInfo.GetDrives())
        {
            if (!drive.IsReady)
                continue;

            hardwareDetails.Add(
                $"Drive: {drive.Name} | {drive.DriveFormat} | " +
                $"{drive.TotalSize / 1024d / 1024d / 1024d:F2} GB");
        }

        foreach (NetworkInterface adapter in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (!IsMonitorableNetworkAdapter(adapter))
                continue;

            hardwareDetails.Add(
                $"Network Adapter: {adapter.Name} | {adapter.Description}");
        }

        hardwareDetails.Sort(StringComparer.OrdinalIgnoreCase);
        return hardwareDetails;
    }

    private static double GetCpuUsage(PerformanceCounter cpuCounter)
    {
        try
        {
            return Math.Clamp(cpuCounter.NextValue(), 0, 100);
        }
        catch
        {
            return 0;
        }
    }

    private static double GetMemoryUsage()
    {
        try
        {
            using ManagementObjectSearcher searcher = new(
                "SELECT TotalVisibleMemorySize, FreePhysicalMemory FROM Win32_OperatingSystem");

            foreach (ManagementObject item in searcher.Get())
            {
                double total = Convert.ToDouble(item["TotalVisibleMemorySize"]);
                double free = Convert.ToDouble(item["FreePhysicalMemory"]);

                if (total <= 0)
                    return 0;

                return Math.Clamp(((total - free) / total) * 100, 0, 100);
            }
        }
        catch (Exception ex)
        {
            Log($"Could not read RAM usage: {ex.Message}");
        }

        return 0;
    }

    private static (double Sent, double Received) GetNetworkTotals()
    {
        double sent = 0;
        double received = 0;

        foreach (NetworkInterface adapter in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (!IsMonitorableNetworkAdapter(adapter))
                continue;

            try
            {
                IPv4InterfaceStatistics stats = adapter.GetIPv4Statistics();
                sent += stats.BytesSent;
                received += stats.BytesReceived;
            }
            catch
            {
                // An adapter may disappear while it is being sampled.
            }
        }

        return (sent, received);
    }

    private static (double Upload, double Download) GetNetworkRates()
    {
        (double sent, double received) = GetNetworkTotals();
        DateTime now = DateTime.UtcNow;

        if (_lastNetworkSample == DateTime.MinValue)
        {
            _lastNetworkSent = sent;
            _lastNetworkReceived = received;
            _lastNetworkSample = now;
            return (0, 0);
        }

        double seconds = (now - _lastNetworkSample).TotalSeconds;

        if (seconds <= 0)
            return (0, 0);

        double upload = Math.Max(0, sent - _lastNetworkSent) / 1024d / seconds;
        double download = Math.Max(0, received - _lastNetworkReceived) / 1024d / seconds;

        _lastNetworkSent = sent;
        _lastNetworkReceived = received;
        _lastNetworkSample = now;

        return (upload, download);
    }

    private static void AddHistory(double cpu, double ram)
    {
        CpuHistory.Enqueue(cpu);
        RamHistory.Enqueue(ram);

        while (CpuHistory.Count > _config.Monitoring.HistoryLimit)
            CpuHistory.Dequeue();

        while (RamHistory.Count > _config.Monitoring.HistoryLimit)
            RamHistory.Dequeue();
    }

    private static void CheckThresholds(double cpu, double ram)
    {
        if (_config.Monitoring.EnableCpuMonitoring)
        {
            bool overCpuThreshold = cpu >= _config.Monitoring.CpuWarningThreshold;

            if (overCpuThreshold && !_cpuWarningActive)
            {
                string message =
                    $"CPU usage warning: {cpu:F1}% (threshold: " +
                    $"{_config.Monitoring.CpuWarningThreshold:F1}%).";

                Console.ForegroundColor = ConsoleColor.Yellow;
                Console.WriteLine(message);
                Console.ResetColor();
                Log(message);
            }

            _cpuWarningActive = overCpuThreshold;
        }

        if (_config.Monitoring.EnableRamMonitoring)
        {
            bool overRamThreshold = ram >= _config.Monitoring.RamWarningThreshold;

            if (overRamThreshold && !_ramWarningActive)
            {
                string message =
                    $"RAM usage warning: {ram:F1}% (threshold: " +
                    $"{_config.Monitoring.RamWarningThreshold:F1}%).";

                Console.ForegroundColor = ConsoleColor.Yellow;
                Console.WriteLine(message);
                Console.ResetColor();
                Log(message);
            }

            _ramWarningActive = overRamThreshold;
        }
    }

    private static void PrintHistorySummary()
    {
        if (CpuHistory.Count == 0 || RamHistory.Count == 0)
            return;

        double cpuAverage = CpuHistory.Average();
        double cpuHighest = CpuHistory.Max();
        double cpuLowest = CpuHistory.Min();

        double ramAverage = RamHistory.Average();
        double ramHighest = RamHistory.Max();
        double ramLowest = RamHistory.Min();

        Console.WriteLine();
        Console.ForegroundColor = ConsoleColor.Cyan;
        Console.WriteLine("========== MONITORING SUMMARY ==========");
        Console.ResetColor();

        Console.WriteLine(
            $"CPU  | Average: {cpuAverage:F1}% | Highest: {cpuHighest:F1}% | Lowest: {cpuLowest:F1}%");

        Console.WriteLine(
            $"RAM  | Average: {ramAverage:F1}% | Highest: {ramHighest:F1}% | Lowest: {ramLowest:F1}%");

        Console.WriteLine("========================================");
        Console.WriteLine();

        Log(
            $"History summary - CPU avg/high/low: {cpuAverage:F1}/{cpuHighest:F1}/{cpuLowest:F1}%; " +
            $"RAM avg/high/low: {ramAverage:F1}/{ramHighest:F1}/{ramLowest:F1}%");
    }

    private static void Log(string message)
    {
        if (!_config.Logging.Enabled)
            return;

        try
        {
            Directory.CreateDirectory(LogDirectory);

            File.AppendAllText(
                LogFilePath,
                $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {message}{Environment.NewLine}");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Logging error: {ex.Message}");
        }
    }

    private static void CleanOldLogs()
    {
        if (!_config.Logging.Enabled || _config.Logging.RetentionDays <= 0)
            return;

        try
        {
            if (!Directory.Exists(LogDirectory))
                return;

            DateTime cutoff = DateTime.Now.AddDays(-_config.Logging.RetentionDays);

            foreach (string file in Directory.GetFiles(LogDirectory, "*.log"))
            {
                if (File.GetLastWriteTime(file) < cutoff)
                    File.Delete(file);
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Log cleanup error: {ex.Message}");
        }
    }

    private static void GenerateReport()
    {
        if (!_config.Reporting.Enabled)
            return;

        try
        {
            Directory.CreateDirectory(ReportDirectory);

            string reportPath = Path.Combine(
                ReportDirectory,
                $"ServerPulse_Report_{DateTime.Now:yyyyMMdd_HHmmss}.txt");

            List<string> lines = new()
            {
                "SERVERPULSE MONITORING REPORT",
                $"Computer: {Environment.MachineName}",
                $"Generated: {DateTime.Now:yyyy-MM-dd HH:mm:ss}",
                "",
                "CURRENT READINGS",
                $"CPU usage: {_lastCpu:F1}%",
                $"RAM usage: {_lastRam:F1}%",
                "",
                "CPU HISTORY",
                $"Average: {(CpuHistory.Count > 0 ? CpuHistory.Average() : 0):F1}%",
                $"Highest: {(CpuHistory.Count > 0 ? CpuHistory.Max() : 0):F1}%",
                $"Lowest: {(CpuHistory.Count > 0 ? CpuHistory.Min() : 0):F1}%",
                "",
                "RAM HISTORY",
                $"Average: {(RamHistory.Count > 0 ? RamHistory.Average() : 0):F1}%",
                $"Highest: {(RamHistory.Count > 0 ? RamHistory.Max() : 0):F1}%",
                $"Lowest: {(RamHistory.Count > 0 ? RamHistory.Min() : 0):F1}%",
                "",
                "HARDWARE"
            };

            lines.AddRange(GetHardwareSnapshot());
            File.WriteAllLines(reportPath, lines);

            Console.ForegroundColor = ConsoleColor.Green;
            Console.WriteLine($"Report generated: {reportPath}");
            Console.ResetColor();

            Log($"Report generated: {reportPath}");
        }
        catch (Exception ex)
        {
            Console.WriteLine($"Report generation error: {ex.Message}");
            Log($"Report generation error: {ex.Message}");
        }
    }

    private static List<string> LoadConfiguration()
    {
        List<string> warnings = new();
        string configPath = Path.Combine(BaseDirectory, "appsettings.json");

        if (!File.Exists(configPath))
        {
            warnings.Add("appsettings.json was not found. Default settings will be used.");
            return warnings;
        }

        try
        {
            string json = File.ReadAllText(configPath);

            ServerPulseConfig? loaded =
                JsonSerializer.Deserialize<ServerPulseConfig>(
                    json,
                    new JsonSerializerOptions
                    {
                        PropertyNameCaseInsensitive = true
                    });

            if (loaded is null)
            {
                warnings.Add("Configuration file was empty or invalid. Default settings will be used.");
                return warnings;
            }

            _config = loaded;
        }
        catch (Exception ex)
        {
            warnings.Add($"Could not load appsettings.json: {ex.Message}");
            warnings.Add("Default settings will be used.");
        }

        ValidateConfiguration(warnings);
        return warnings;
    }

    private static void ValidateConfiguration(List<string> warnings)
    {
        if (_config.Monitoring.CpuWarningThreshold is < 1 or > 100)
        {
            warnings.Add("CPU threshold must be between 1 and 100. Using 80.");
            _config.Monitoring.CpuWarningThreshold = 80;
        }

        if (_config.Monitoring.RamWarningThreshold is < 1 or > 100)
        {
            warnings.Add("RAM threshold must be between 1 and 100. Using 85.");
            _config.Monitoring.RamWarningThreshold = 85;
        }

        if (_config.Monitoring.SampleIntervalSeconds < 1)
        {
            warnings.Add("Sample interval must be at least 1 second. Using 1.");
            _config.Monitoring.SampleIntervalSeconds = 1;
        }

        if (_config.Monitoring.HistorySummaryIntervalSeconds < 1)
        {
            warnings.Add("History summary interval must be at least 1 second. Using 10.");
            _config.Monitoring.HistorySummaryIntervalSeconds = 10;
        }

        if (_config.Monitoring.HardwareCheckIntervalSeconds < 1)
        {
            warnings.Add("Hardware check interval must be at least 1 second. Using 30.");
            _config.Monitoring.HardwareCheckIntervalSeconds = 30;
        }

        if (_config.Monitoring.HistoryLimit < 1)
        {
            warnings.Add("History limit must be at least 1. Using 60.");
            _config.Monitoring.HistoryLimit = 60;
        }
    }

    private static void PrintSystemInformation()
    {
        Console.ForegroundColor = ConsoleColor.Cyan;
        Console.WriteLine("========================================");
        Console.WriteLine("             SERVERPULSE");
        Console.WriteLine("========================================");
        Console.ResetColor();

        Console.WriteLine($"Computer: {Environment.MachineName}");
        Console.WriteLine($"Operating System: {RuntimeInformation.OSDescription}");
        Console.WriteLine($".NET Version: {Environment.Version}");
        Console.WriteLine($"Architecture: {RuntimeInformation.OSArchitecture}");
        Console.WriteLine();
    }

    private static void PrintConfiguration()
    {
        Console.WriteLine("CONFIGURATION");
        Console.WriteLine($"CPU monitoring: {_config.Monitoring.EnableCpuMonitoring}");
        Console.WriteLine($"RAM monitoring: {_config.Monitoring.EnableRamMonitoring}");
        Console.WriteLine($"Network monitoring: {_config.Monitoring.EnableNetworkMonitoring}");
        Console.WriteLine($"CPU warning threshold: {_config.Monitoring.CpuWarningThreshold}%");
        Console.WriteLine($"RAM warning threshold: {_config.Monitoring.RamWarningThreshold}%");
        Console.WriteLine($"Sample interval: {_config.Monitoring.SampleIntervalSeconds} second(s)");
        Console.WriteLine();
    }

    private static void Main()
    {
        if (!OperatingSystem.IsWindows())
        {
            Console.WriteLine("ServerPulse currently requires Windows.");
            return;
        }

        List<string> configWarnings = LoadConfiguration();

        PrintSystemInformation();
        PrintConfiguration();

        foreach (string warning in configWarnings)
        {
            Console.ForegroundColor = ConsoleColor.Yellow;
            Console.WriteLine($"Configuration warning: {warning}");
            Console.ResetColor();
            Log(warning);
        }

        CleanOldLogs();
        Log("ServerPulse started.");

        List<string> previousHardware = GetHardwareSnapshot();
        DateTime lastSummary = DateTime.Now;
        DateTime lastHardwareCheck = DateTime.Now;

        try
        {
            using PerformanceCounter cpuCounter =
                new("Processor", "% Processor Time", "_Total");

            cpuCounter.NextValue();

            Console.WriteLine("Monitoring started. Press Ctrl+C to stop.");
            Console.WriteLine();

            while (true)
            {
                Thread.Sleep(_config.Monitoring.SampleIntervalSeconds * 1000);

                _lastCpu = _config.Monitoring.EnableCpuMonitoring
                    ? GetCpuUsage(cpuCounter)
                    : 0;

                _lastRam = _config.Monitoring.EnableRamMonitoring
                    ? GetMemoryUsage()
                    : 0;

                AddHistory(_lastCpu, _lastRam);
                CheckThresholds(_lastCpu, _lastRam);

                Console.Write(
                    $"[{DateTime.Now:HH:mm:ss}] " +
                    $"CPU: {(_config.Monitoring.EnableCpuMonitoring ? $"{_lastCpu:F1}%" : "OFF")} | " +
                    $"RAM: {(_config.Monitoring.EnableRamMonitoring ? $"{_lastRam:F1}%" : "OFF")}");

                if (_config.Monitoring.EnableNetworkMonitoring)
                {
                    (double upload, double download) = GetNetworkRates();
                    Console.Write($" | Upload: {upload:F2} KB/s | Download: {download:F2} KB/s");
                }

                Console.WriteLine();

                DateTime now = DateTime.Now;

                if ((now - lastSummary).TotalSeconds >=
                    _config.Monitoring.HistorySummaryIntervalSeconds)
                {
                    PrintHistorySummary();
                    lastSummary = now;
                }

                if (_config.Monitoring.EnableHardwareMonitoring &&
                    (now - lastHardwareCheck).TotalSeconds >=
                    _config.Monitoring.HardwareCheckIntervalSeconds)
                {
                    List<string> currentHardware = GetHardwareSnapshot();

                    List<string> added = currentHardware
                        .Except(previousHardware, StringComparer.OrdinalIgnoreCase)
                        .ToList();

                    List<string> removed = previousHardware
                        .Except(currentHardware, StringComparer.OrdinalIgnoreCase)
                        .ToList();

                    foreach (string item in added)
                    {
                        string message = $"Hardware detected: {item}";
                        Console.ForegroundColor = ConsoleColor.Green;
                        Console.WriteLine(message);
                        Console.ResetColor();
                        Log(message);
                    }

                    foreach (string item in removed)
                    {
                        string message = $"Hardware removed: {item}";
                        Console.ForegroundColor = ConsoleColor.Yellow;
                        Console.WriteLine(message);
                        Console.ResetColor();
                        Log(message);
                    }

                    previousHardware = currentHardware;
                    lastHardwareCheck = now;
                }
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"ServerPulse stopped because of an error: {ex.Message}");
            Log($"Unexpected error: {ex}");
        }
        finally
        {
            GenerateReport();
            Log("ServerPulse stopped.");
            Console.WriteLine();
            Console.WriteLine("ServerPulse has stopped.");
        }
    }
}

internal sealed class ServerPulseConfig
{
    public MonitoringConfig Monitoring { get; set; } = new();
    public LoggingConfig Logging { get; set; } = new();
    public ReportingConfig Reporting { get; set; } = new();
}

internal sealed class MonitoringConfig
{
    public double CpuWarningThreshold { get; set; } = 80;
    public double RamWarningThreshold { get; set; } = 85;

    public int SampleIntervalSeconds { get; set; } = 1;
    public int HistorySummaryIntervalSeconds { get; set; } = 10;
    public int HardwareCheckIntervalSeconds { get; set; } = 30;
    public int HistoryLimit { get; set; } = 60;

    public bool EnableCpuMonitoring { get; set; } = true;
    public bool EnableRamMonitoring { get; set; } = true;
    public bool EnableNetworkMonitoring { get; set; } = true;
    public bool EnableHardwareMonitoring { get; set; } = true;
}

internal sealed class LoggingConfig
{
    public bool Enabled { get; set; } = true;
    public int RetentionDays { get; set; } = 30;
}

internal sealed class ReportingConfig
{
    public bool Enabled { get; set; } = true;
}
