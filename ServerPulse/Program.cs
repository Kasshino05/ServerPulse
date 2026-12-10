using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Management;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Threading;
using ServerPulse;

internal class Program
{
    static bool IsMonitorableNetworkAdapter(NetworkInterface adapter)
    {
        if (adapter.OperationalStatus != OperationalStatus.Up)
            return false;

        if (adapter.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
            return false;

        string description = adapter.Description ?? string.Empty;
        string name = adapter.Name ?? string.Empty;

        string[] excludedTerms =
        {
            "WFP", "QoS", "LightWeight Filter", "Virtual"
        };

        return !excludedTerms.Any(term =>
            description.Contains(term, StringComparison.OrdinalIgnoreCase) ||
            name.Contains(term, StringComparison.OrdinalIgnoreCase));
    }

    static List<string> GetHardwareSnapshot()
    {
        List<string> hardwareDetails = new();

        using (ManagementClass cpuClass = new("Win32_Processor"))
        using (ManagementObjectCollection cpuResults = cpuClass.GetInstances())
        {
            foreach (ManagementObject cpu in cpuResults)
            {
                using (cpu)
                {
                    hardwareDetails.Add(
                        $"CPU: {cpu["Name"]} | Cores: {cpu["NumberOfCores"]} | Logical Processors: {cpu["NumberOfLogicalProcessors"]}");
                }
            }
        }

        using (ManagementObjectSearcher memorySearcher =
               new("SELECT TotalVisibleMemorySize FROM Win32_OperatingSystem"))
        using (ManagementObjectCollection memoryResults = memorySearcher.Get())
        {
            foreach (ManagementObject memory in memoryResults)
            {
                using (memory)
                {
                    double totalRam = Convert.ToDouble(memory["TotalVisibleMemorySize"]) / 1024.0 / 1024.0;
                    hardwareDetails.Add($"RAM: {totalRam:F2} GB");
                }
            }
        }

        foreach (DriveInfo drive in DriveInfo.GetDrives())
        {
            try
            {
                if (drive.IsReady && drive.DriveType == DriveType.Fixed)
                {
                    hardwareDetails.Add(
                        $"Drive: {drive.Name} | Capacity: {drive.TotalSize} bytes");
                }
            }
            catch (IOException ex)
            {
                Logger.Warning($"Could not read drive {drive.Name}: {ex.Message}");
            }
            catch (UnauthorizedAccessException ex)
            {
                Logger.Warning($"Access denied while reading drive {drive.Name}: {ex.Message}");
            }
        }

        foreach (NetworkInterface adapter in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (adapter.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                continue;

            string description = adapter.Description ?? string.Empty;
            string name = adapter.Name ?? string.Empty;

            string[] excludedTerms =
            {
                "WFP", "QoS", "LightWeight Filter", "Virtual"
            };

            if (excludedTerms.Any(term =>
                    description.Contains(term, StringComparison.OrdinalIgnoreCase) ||
                    name.Contains(term, StringComparison.OrdinalIgnoreCase)))
                continue;

            hardwareDetails.Add($"Network Adapter: {adapter.Name} | {adapter.Description}");
        }

        hardwareDetails.Sort(StringComparer.OrdinalIgnoreCase);
        return hardwareDetails;
    }

    static (double totalRam, double freeRam, double usedRam) GetMemoryUsage(
        ManagementObjectSearcher ramSearcher)
    {
        double totalRam = 0;
        double freeRam = 0;

        using (ManagementObjectCollection results = ramSearcher.Get())
        {
            foreach (ManagementObject ram in results)
            {
                using (ram)
                {
                    totalRam = Convert.ToDouble(ram["TotalVisibleMemorySize"]) / 1024.0 / 1024.0;
                    freeRam = Convert.ToDouble(ram["FreePhysicalMemory"]) / 1024.0 / 1024.0;
                }

                break;
            }
        }

        return (totalRam, freeRam, Math.Max(0, totalRam - freeRam));
    }

    private static void Main()
    {
        DateTime monitoringStarted = DateTime.Now;
        Queue<(DateTime timestamp, float cpu, double ram)> monitoringHistory = new();
        List<string> latestHardwareSnapshot = new();
        bool running = true;

        const float cpuWarningThreshold = 80.0f;
        const double ramWarningThreshold = 85.0;
        const int historyLimit = 60;
        const int historySummaryInterval = 10;
        const int hardwareCheckInterval = 30;

        bool cpuWarningActive = false;
        bool ramWarningActive = false;
        int historyRefreshCounter = 0;
        int hardwareCheckCounter = 0;

        Dictionary<string, (long sent, long received)> previousNetworkStats = new();

        Console.CancelKeyPress += (_, eventArgs) =>
        {
            eventArgs.Cancel = true;
            running = false;
        };

        try
        {
            Logger.Info($"ServerPulse started on {Environment.MachineName}.");

            Console.WriteLine("================================");
            Console.WriteLine("          SERVER PULSE");
            Console.WriteLine("================================");
            Console.WriteLine();
            Console.WriteLine("SYSTEM INFORMATION");
            Console.WriteLine("--------------------------------");
            Console.WriteLine($"Computer Name: {Environment.MachineName}");
            Console.WriteLine($"Operating System: {Environment.OSVersion}");
            Console.WriteLine($".NET Version: {Environment.Version}");
            Console.WriteLine($"Architecture: {RuntimeInformation.OSArchitecture}");
            Console.WriteLine($"Date and Time: {DateTime.Now}");
            Console.WriteLine();

            Console.WriteLine("CPU INFORMATION");
            Console.WriteLine("--------------------------------");

            using (ManagementClass cpuClass = new("Win32_Processor"))
            using (ManagementObjectCollection cpuResults = cpuClass.GetInstances())
            {
                foreach (ManagementObject cpu in cpuResults)
                {
                    using (cpu)
                    {
                        Console.WriteLine($"Processor: {cpu["Name"]}");
                        Console.WriteLine($"Cores: {cpu["NumberOfCores"]}");
                        Console.WriteLine($"Logical Processors: {cpu["NumberOfLogicalProcessors"]}");
                        Console.WriteLine($"Max Clock Speed: {cpu["MaxClockSpeed"]} MHz");
                    }
                }
            }

            Console.WriteLine();
            Console.WriteLine("DISK INFORMATION");
            Console.WriteLine("--------------------------------");

            foreach (DriveInfo drive in DriveInfo.GetDrives())
            {
                try
                {
                    if (!drive.IsReady || drive.DriveType != DriveType.Fixed)
                        continue;

                    double totalSpace = drive.TotalSize / 1024.0 / 1024.0 / 1024.0;
                    double freeSpace = drive.AvailableFreeSpace / 1024.0 / 1024.0 / 1024.0;
                    double usedSpace = totalSpace - freeSpace;
                    double usagePercentage = totalSpace > 0 ? usedSpace / totalSpace * 100 : 0;

                    Console.WriteLine($"Drive: {drive.Name}");
                    Console.WriteLine($"Total: {totalSpace:F2} GB");
                    Console.WriteLine($"Used: {usedSpace:F2} GB");
                    Console.WriteLine($"Free: {freeSpace:F2} GB");
                    Console.WriteLine($"Usage: {usagePercentage:F2}%");
                    Console.WriteLine();
                }
                catch (IOException ex)
                {
                    Logger.Warning($"Could not read drive {drive.Name}: {ex.Message}");
                }
                catch (UnauthorizedAccessException ex)
                {
                    Logger.Warning($"Access denied while reading drive {drive.Name}: {ex.Message}");
                }
            }

            using ManagementObjectSearcher ramSearcher =
                new("SELECT TotalVisibleMemorySize, FreePhysicalMemory FROM Win32_OperatingSystem");

            using PerformanceCounter cpuCounter =
                new("Processor", "% Processor Time", "_Total");

            // The first CPU counter value is only an initialization sample.
            cpuCounter.NextValue();

            foreach (NetworkInterface adapter in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (!IsMonitorableNetworkAdapter(adapter))
                    continue;

                try
                {
                    IPv4InterfaceStatistics stats = adapter.GetIPv4Statistics();
                    previousNetworkStats[adapter.Id] = (stats.BytesSent, stats.BytesReceived);
                }
                catch (NetworkInformationException ex)
                {
                    Logger.Warning($"Could not initialize network adapter {adapter.Name}: {ex.Message}");
                }
            }

            latestHardwareSnapshot = GetHardwareSnapshot();

            Console.WriteLine("LIVE SYSTEM MONITORING");
            Console.WriteLine("--------------------------------");
            Console.WriteLine("CPU, RAM and network readings update every second.");
            Console.WriteLine($"History stores the latest {historyLimit} readings.");
            Console.WriteLine($"History summary updates every {historySummaryInterval} seconds.");
            Console.WriteLine($"Hardware changes are checked every {hardwareCheckInterval} seconds.");
            Console.WriteLine($"CPU warning threshold: {cpuWarningThreshold}%");
            Console.WriteLine($"RAM warning threshold: {ramWarningThreshold}%");
            Console.WriteLine("Press CTRL + C to stop.");
            Console.WriteLine();

            while (running)
            {
                Thread.Sleep(1000);

                if (!running)
                    break;

                try
                {
                    float cpuUsage = Math.Clamp(cpuCounter.NextValue(), 0, 100);

                    (double totalRam, double freeRam, double usedRam) =
                        GetMemoryUsage(ramSearcher);

                    double ramUsagePercentage = totalRam > 0
                        ? usedRam / totalRam * 100
                        : 0;

                    Console.WriteLine($"CPU Usage: {cpuUsage:F2}%");
                    Console.WriteLine($"RAM Used: {usedRam:F2} GB / {totalRam:F2} GB");
                    Console.WriteLine($"RAM Free: {freeRam:F2} GB");

                    if (cpuUsage >= cpuWarningThreshold && !cpuWarningActive)
                    {
                        Console.WriteLine();
                        Console.WriteLine("!!! WARNING: HIGH CPU USAGE !!!");
                        Console.WriteLine($"CPU usage has reached {cpuUsage:F2}%.");
                        Logger.Warning($"High CPU usage detected: {cpuUsage:F2}%");
                        cpuWarningActive = true;
                    }
                    else if (cpuUsage < cpuWarningThreshold)
                    {
                        cpuWarningActive = false;
                    }

                    if (ramUsagePercentage >= ramWarningThreshold && !ramWarningActive)
                    {
                        Console.WriteLine();
                        Console.WriteLine("!!! WARNING: HIGH RAM USAGE !!!");
                        Console.WriteLine($"RAM usage has reached {ramUsagePercentage:F2}%.");
                        Logger.Warning($"High RAM usage detected: {ramUsagePercentage:F2}%");
                        ramWarningActive = true;
                    }
                    else if (ramUsagePercentage < ramWarningThreshold)
                    {
                        ramWarningActive = false;
                    }

                    monitoringHistory.Enqueue((DateTime.Now, cpuUsage, usedRam));

                    while (monitoringHistory.Count > historyLimit)
                        monitoringHistory.Dequeue();

                    historyRefreshCounter++;

                    if (historyRefreshCounter >= historySummaryInterval)
                    {
                        historyRefreshCounter = 0;

                        if (monitoringHistory.Count > 0)
                        {
                            float[] cpuReadings = monitoringHistory.Select(reading => reading.cpu).ToArray();
                            double[] ramReadings = monitoringHistory.Select(reading => reading.ram).ToArray();

                            Console.WriteLine();
                            Console.WriteLine("MONITORING HISTORY");
                            Console.WriteLine("--------------------------------");
                            Console.WriteLine($"Stored Readings: {monitoringHistory.Count}/{historyLimit}");
                            Console.WriteLine($"CPU Average: {cpuReadings.Average():F2}%");
                            Console.WriteLine($"CPU Highest: {cpuReadings.Max():F2}%");
                            Console.WriteLine($"CPU Lowest: {cpuReadings.Min():F2}%");
                            Console.WriteLine($"RAM Average: {ramReadings.Average():F2} GB");
                            Console.WriteLine($"RAM Highest: {ramReadings.Max():F2} GB");
                            Console.WriteLine($"RAM Lowest: {ramReadings.Min():F2} GB");
                        }
                    }

                    Console.WriteLine();
                    Console.WriteLine("NETWORK ACTIVITY");
                    Console.WriteLine("--------------------------------");

                    foreach (NetworkInterface adapter in NetworkInterface.GetAllNetworkInterfaces())
                    {
                        if (!IsMonitorableNetworkAdapter(adapter))
                            continue;

                        try
                        {
                            IPv4InterfaceStatistics stats = adapter.GetIPv4Statistics();
                            long sent = stats.BytesSent;
                            long received = stats.BytesReceived;

                            if (previousNetworkStats.TryGetValue(adapter.Id, out var previous))
                            {
                                long sentPerSecond = Math.Max(0, sent - previous.sent);
                                long receivedPerSecond = Math.Max(0, received - previous.received);

                                Console.WriteLine($"Network Adapter: {adapter.Name}");
                                Console.WriteLine($"Upload: {sentPerSecond / 1024.0:F2} KB/s");
                                Console.WriteLine($"Download: {receivedPerSecond / 1024.0:F2} KB/s");
                            }

                            previousNetworkStats[adapter.Id] = (sent, received);
                        }
                        catch (NetworkInformationException ex)
                        {
                            Logger.Warning($"Network monitoring failed for {adapter.Name}: {ex.Message}");
                        }
                    }

                    Console.WriteLine("--------------------------------");

                    hardwareCheckCounter++;

                    if (hardwareCheckCounter >= hardwareCheckInterval)
                    {
                        hardwareCheckCounter = 0;

                        try
                        {
                            List<string> currentHardwareSnapshot = GetHardwareSnapshot();

                            HashSet<string> previousSet =
                                new(latestHardwareSnapshot, StringComparer.OrdinalIgnoreCase);

                            HashSet<string> currentSet =
                                new(currentHardwareSnapshot, StringComparer.OrdinalIgnoreCase);

                            bool hardwareChanged = false;

                            foreach (string item in previousSet.Except(currentSet))
                            {
                                if (!hardwareChanged)
                                {
                                    Console.WriteLine();
                                    Console.WriteLine("!!! HARDWARE CHANGE DETECTED !!!");
                                    hardwareChanged = true;
                                }

                                Console.WriteLine($"Removed: {item}");
                                Logger.Warning($"Hardware removed: {item}");
                            }

                            foreach (string item in currentSet.Except(previousSet))
                            {
                                if (!hardwareChanged)
                                {
                                    Console.WriteLine();
                                    Console.WriteLine("!!! HARDWARE CHANGE DETECTED !!!");
                                    hardwareChanged = true;
                                }

                                Console.WriteLine($"Added: {item}");
                                Logger.Info($"Hardware added: {item}");
                            }

                            if (hardwareChanged)
                            {
                                Console.WriteLine("Hardware inventory has been updated.");
                                Console.WriteLine("--------------------------------");
                                Logger.Info("Hardware inventory has been updated.");
                            }

                            latestHardwareSnapshot = currentHardwareSnapshot;
                        }
                        catch (ManagementException ex)
                        {
                            Logger.Error($"Hardware change check failed: {ex.Message}");
                            Console.WriteLine($"Hardware check failed: {ex.Message}");
                        }
                        catch (UnauthorizedAccessException ex)
                        {
                            Logger.Error($"Access denied during hardware check: {ex.Message}");
                            Console.WriteLine($"Hardware check access error: {ex.Message}");
                        }
                    }
                }
                catch (ManagementException ex)
                {
                    Logger.Error($"WMI monitoring error: {ex}");
                    Console.WriteLine($"Monitoring error: {ex.Message}");
                }
                catch (InvalidOperationException ex)
                {
                    Logger.Error($"Monitoring component error: {ex}");
                    Console.WriteLine($"Monitoring component error: {ex.Message}");
                }
                catch (Exception ex)
                {
                    Logger.Error($"Unexpected monitoring error: {ex}");
                    Console.WriteLine($"Unexpected monitoring error: {ex.Message}");
                }
            }
        }
        catch (ManagementException ex)
        {
            Logger.Error($"ServerPulse could not read Windows system information: {ex}");
            Console.WriteLine($"Windows system information error: {ex.Message}");
        }
        catch (UnauthorizedAccessException ex)
        {
            Logger.Error($"ServerPulse was denied access: {ex}");
            Console.WriteLine($"Access error: {ex.Message}");
        }
        catch (Exception ex)
        {
            Logger.Error($"ServerPulse startup error: {ex}");
            Console.WriteLine($"Startup error: {ex.Message}");
        }
        finally
        {
            DateTime monitoringEnded = DateTime.Now;
            TimeSpan monitoringDuration = monitoringEnded - monitoringStarted;

            Logger.Info("ServerPulse stopped.");

            try
            {
                ReportGenerator reportGenerator = new();
                string reportPath = reportGenerator.GenerateReport(
                    monitoringHistory,
                    monitoringStarted,
                    monitoringEnded,
                    latestHardwareSnapshot);

                Logger.Info($"Monitoring report generated: {reportPath}");
                Console.WriteLine();
                Console.WriteLine($"Monitoring report generated: {reportPath}");
            }
            catch (Exception ex)
            {
                Logger.Error($"Report generation failed: {ex}");
                Console.WriteLine($"Report generation failed: {ex.Message}");
            }

            Console.WriteLine($"Monitoring duration: {monitoringDuration:hh\\:mm\\:ss}");
            Console.WriteLine("ServerPulse has stopped.");
        }
    }
}
