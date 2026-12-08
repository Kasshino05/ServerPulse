
using System;
using System.Management;
using System.Diagnostics;
using System.Threading;
using System.IO;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Collections.Generic;

static bool IsMonitorableNetworkAdapter(NetworkInterface adapter)
{
    if (adapter.OperationalStatus != OperationalStatus.Up)
        return false;

    if (adapter.NetworkInterfaceType == NetworkInterfaceType.Loopback ||
        adapter.NetworkInterfaceType == NetworkInterfaceType.Tunnel)
        return false;

    string description = adapter.Description;

    if (description.Contains("WFP", StringComparison.OrdinalIgnoreCase) ||
        description.Contains("QoS", StringComparison.OrdinalIgnoreCase) ||
        description.Contains("LightWeight Filter", StringComparison.OrdinalIgnoreCase) ||
        description.Contains("Virtual", StringComparison.OrdinalIgnoreCase))
        return false;

    return true;
}

// Collect hardware information for change detection
static List<string> GetHardwareSnapshot()
{
    List<string> hardwareDetails = new();

    // CPU information
    using ManagementClass cpuClass = new("Win32_Processor");

    foreach (ManagementObject cpu in cpuClass.GetInstances())
    {
        hardwareDetails.Add(
            $"CPU: {cpu["Name"]} | Cores: {cpu["NumberOfCores"]} | Logical Processors: {cpu["NumberOfLogicalProcessors"]}");

        cpu.Dispose();
    }

    // RAM information
    using ManagementObjectSearcher memorySearcher =
        new("SELECT TotalVisibleMemorySize FROM Win32_OperatingSystem");

    using (ManagementObjectCollection memoryResults = memorySearcher.Get())
    {
        foreach (ManagementObject memory in memoryResults)
        {
            double totalRam = Convert.ToDouble(memory["TotalVisibleMemorySize"]) / 1024 / 1024;

            hardwareDetails.Add($"RAM: {totalRam:F2} GB");

            memory.Dispose();
        }
    }

    // Fixed disk information
    foreach (DriveInfo drive in DriveInfo.GetDrives())
    {
        if (drive.IsReady && drive.DriveType == DriveType.Fixed)
        {
            hardwareDetails.Add(
                $"Drive: {drive.Name} | Capacity: {drive.TotalSize} bytes");
        }
    }

    // Network adapter information
    foreach (NetworkInterface adapter in NetworkInterface.GetAllNetworkInterfaces())
    {
        if (adapter.NetworkInterfaceType == NetworkInterfaceType.Loopback ||
            adapter.NetworkInterfaceType == NetworkInterfaceType.Tunnel)
            continue;

        string description = adapter.Description;

        if (description.Contains("WFP", StringComparison.OrdinalIgnoreCase) ||
            description.Contains("QoS", StringComparison.OrdinalIgnoreCase) ||
            description.Contains("LightWeight Filter", StringComparison.OrdinalIgnoreCase) ||
            description.Contains("Virtual", StringComparison.OrdinalIgnoreCase))
            continue;

        hardwareDetails.Add(
            $"Network Adapter: {adapter.Name} | {adapter.Description}");
    }

    hardwareDetails.Sort(StringComparer.OrdinalIgnoreCase);

    return hardwareDetails;
}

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

using ManagementClass cpuClass = new("Win32_Processor");

foreach (ManagementObject cpu in cpuClass.GetInstances())
{
    Console.WriteLine($"Processor: {cpu["Name"]}");
    Console.WriteLine($"Cores: {cpu["NumberOfCores"]}");
    Console.WriteLine($"Logical Processors: {cpu["NumberOfLogicalProcessors"]}");
    Console.WriteLine($"Max Clock Speed: {cpu["MaxClockSpeed"]} MHz");

    cpu.Dispose();
}

Console.WriteLine();
Console.WriteLine("DISK INFORMATION");
Console.WriteLine("--------------------------------");

foreach (DriveInfo drive in DriveInfo.GetDrives())
{
    if (drive.IsReady && drive.DriveType == DriveType.Fixed)
    {
        double totalSpace = drive.TotalSize / 1024.0 / 1024 / 1024;
        double freeSpace = drive.AvailableFreeSpace / 1024.0 / 1024 / 1024;
        double usedSpace = totalSpace - freeSpace;
        double usagePercentage = (usedSpace / totalSpace) * 100;

        Console.WriteLine($"Drive: {drive.Name}");
        Console.WriteLine($"Total: {totalSpace:F2} GB");
        Console.WriteLine($"Used: {usedSpace:F2} GB");
        Console.WriteLine($"Free: {freeSpace:F2} GB");
        Console.WriteLine($"Usage: {usagePercentage:F2}%");
    }
}

using ManagementObjectSearcher ramSearcher =
    new("SELECT TotalVisibleMemorySize, FreePhysicalMemory FROM Win32_OperatingSystem");

using PerformanceCounter cpuCounter =
    new("Processor", "% Processor Time", "_Total");

cpuCounter.NextValue();

Dictionary<string, (long sent, long received)> previousNetworkStats = new();

foreach (NetworkInterface adapter in NetworkInterface.GetAllNetworkInterfaces())
{
    if (IsMonitorableNetworkAdapter(adapter))
    {
        var stats = adapter.GetIPv4Statistics();

        previousNetworkStats[adapter.Id] =
            (stats.BytesSent, stats.BytesReceived);
    }
}

// CPU and RAM history: last 60 readings
Queue<(DateTime timestamp, float cpu, double ram)> monitoringHistory = new();

// History summary refresh counter
int historyRefreshCounter = 0;

// Warning thresholds
const float cpuWarningThreshold = 80.0f;
const double ramWarningThreshold = 85.0;

// Prevent repeated warnings while usage stays above threshold
bool cpuWarningActive = false;
bool ramWarningActive = false;

// Initial hardware snapshot
List<string> previousHardwareSnapshot = GetHardwareSnapshot();

// Check hardware every 30 seconds
int hardwareCheckCounter = 0;
const int hardwareCheckInterval = 30;

Console.WriteLine();
Console.WriteLine("LIVE SYSTEM MONITORING");
Console.WriteLine("--------------------------------");
Console.WriteLine("CPU, RAM and network readings update every second.");
Console.WriteLine("History stores the last 60 readings.");
Console.WriteLine("History summary updates every 10 seconds.");
Console.WriteLine("Hardware changes are checked every 30 seconds.");
Console.WriteLine($"CPU warning threshold: {cpuWarningThreshold}%");
Console.WriteLine($"RAM warning threshold: {ramWarningThreshold}%");
Console.WriteLine("Press CTRL + C to stop.");
Console.WriteLine();

while (true)
{
    Thread.Sleep(1000);

    float cpuUsage = cpuCounter.NextValue();

    double totalRam = 0;
    double usedRam = 0;
    double freeRam = 0;

    using (ManagementObjectCollection ramResults = ramSearcher.Get())
    {
        foreach (ManagementObject ram in ramResults)
        {
            totalRam = Convert.ToDouble(ram["TotalVisibleMemorySize"]) / 1024 / 1024;
            freeRam = Convert.ToDouble(ram["FreePhysicalMemory"]) / 1024 / 1024;
            usedRam = totalRam - freeRam;

            ram.Dispose();
        }
    }

    double ramUsagePercentage = totalRam > 0
        ? (usedRam / totalRam) * 100
        : 0;

    Console.WriteLine($"CPU Usage: {cpuUsage:F2}%");
    Console.WriteLine($"RAM Used: {usedRam:F2} GB / {totalRam:F2} GB");
    Console.WriteLine($"RAM Free: {freeRam:F2} GB");

    // CPU warning: trigger only when crossing threshold
    if (cpuUsage >= cpuWarningThreshold && !cpuWarningActive)
    {
        Console.WriteLine();
        Console.WriteLine("!!! WARNING: HIGH CPU USAGE !!!");
        Console.WriteLine($"CPU usage has reached {cpuUsage:F2}%.");
        cpuWarningActive = true;
    }
    else if (cpuUsage < cpuWarningThreshold)
    {
        cpuWarningActive = false;
    }

    // RAM warning: trigger only when crossing threshold
    if (ramUsagePercentage >= ramWarningThreshold && !ramWarningActive)
    {
        Console.WriteLine();
        Console.WriteLine("!!! WARNING: HIGH RAM USAGE !!!");
        Console.WriteLine($"RAM usage has reached {ramUsagePercentage:F2}%.");
        ramWarningActive = true;
    }
    else if (ramUsagePercentage < ramWarningThreshold)
    {
        ramWarningActive = false;
    }

    // Save the current reading
    monitoringHistory.Enqueue((DateTime.Now, cpuUsage, usedRam));

    // Keep only the latest 60 readings
    while (monitoringHistory.Count > 60)
    {
        monitoringHistory.Dequeue();
    }

    historyRefreshCounter++;

    // Display history summary every 10 seconds
    if (historyRefreshCounter >= 10)
    {
        historyRefreshCounter = 0;

        double totalCpu = 0;
        double totalRamUsage = 0;

        float highestCpu = float.MinValue;
        float lowestCpu = float.MaxValue;

        double highestRam = double.MinValue;
        double lowestRam = double.MaxValue;

        foreach (var reading in monitoringHistory)
        {
            totalCpu += reading.cpu;
            totalRamUsage += reading.ram;

            highestCpu = Math.Max(highestCpu, reading.cpu);
            lowestCpu = Math.Min(lowestCpu, reading.cpu);

            highestRam = Math.Max(highestRam, reading.ram);
            lowestRam = Math.Min(lowestRam, reading.ram);
        }

        int readingCount = monitoringHistory.Count;

        Console.WriteLine();
        Console.WriteLine("MONITORING HISTORY");
        Console.WriteLine("--------------------------------");
        Console.WriteLine($"Stored Readings: {readingCount}/60");
        Console.WriteLine($"CPU Average: {totalCpu / readingCount:F2}%");
        Console.WriteLine($"CPU Highest: {highestCpu:F2}%");
        Console.WriteLine($"CPU Lowest: {lowestCpu:F2}%");
        Console.WriteLine($"RAM Average: {totalRamUsage / readingCount:F2} GB");
        Console.WriteLine($"RAM Highest: {highestRam:F2} GB");
        Console.WriteLine($"RAM Lowest: {lowestRam:F2} GB");
    }

    Console.WriteLine();
    Console.WriteLine("NETWORK ACTIVITY");
    Console.WriteLine("--------------------------------");

    foreach (NetworkInterface adapter in NetworkInterface.GetAllNetworkInterfaces())
    {
        if (!IsMonitorableNetworkAdapter(adapter))
            continue;

        var stats = adapter.GetIPv4Statistics();

        long sent = stats.BytesSent;
        long received = stats.BytesReceived;

        if (previousNetworkStats.TryGetValue(adapter.Id, out var previous))
        {
            long sentPerSecond = Math.Max(0, sent - previous.sent);
            long receivedPerSecond = Math.Max(0, received - previous.received);

            double uploadSpeed = sentPerSecond / 1024.0;
            double downloadSpeed = receivedPerSecond / 1024.0;

            Console.WriteLine($"Network Adapter: {adapter.Name}");
            Console.WriteLine($"Upload: {uploadSpeed:F2} KB/s");
            Console.WriteLine($"Download: {downloadSpeed:F2} KB/s");
        }

        previousNetworkStats[adapter.Id] = (sent, received);
    }

    Console.WriteLine("--------------------------------");

    // Check for hardware changes every 30 seconds
    hardwareCheckCounter++;

    if (hardwareCheckCounter >= hardwareCheckInterval)
    {
        hardwareCheckCounter = 0;

        List<string> currentHardwareSnapshot = GetHardwareSnapshot();

        HashSet<string> previousHardwareSet =
            new(previousHardwareSnapshot, StringComparer.OrdinalIgnoreCase);

        HashSet<string> currentHardwareSet =
            new(currentHardwareSnapshot, StringComparer.OrdinalIgnoreCase);

        bool hardwareChanged = false;

        foreach (string item in previousHardwareSet)
        {
            if (!currentHardwareSet.Contains(item))
            {
                if (!hardwareChanged)
                {
                    Console.WriteLine();
                    Console.WriteLine("!!! HARDWARE CHANGE DETECTED !!!");
                    hardwareChanged = true;
                }

                Console.WriteLine($"Removed: {item}");
            }
        }

        foreach (string item in currentHardwareSet)
        {
            if (!previousHardwareSet.Contains(item))
            {
                if (!hardwareChanged)
                {
                    Console.WriteLine();
                    Console.WriteLine("!!! HARDWARE CHANGE DETECTED !!!");
                    hardwareChanged = true;
                }

                Console.WriteLine($"Added: {item}");
            }
        }

        if (hardwareChanged)
        {
            Console.WriteLine("Hardware inventory has been updated.");
            Console.WriteLine("--------------------------------");
        }

        previousHardwareSnapshot = currentHardwareSnapshot;
    }
}
