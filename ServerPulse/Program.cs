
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

Console.WriteLine();
Console.WriteLine("LIVE SYSTEM MONITORING");
Console.WriteLine("--------------------------------");
Console.WriteLine("CPU, RAM and network readings update every second.");
Console.WriteLine("Press CTRL + C to stop.");
Console.WriteLine();

while (true)
{
    Thread.Sleep(1000);

    float cpuUsage = cpuCounter.NextValue();

    Console.WriteLine($"CPU Usage: {cpuUsage:F2}%");

    foreach (ManagementObject ram in ramSearcher.Get())
    {
        double totalRam = Convert.ToDouble(ram["TotalVisibleMemorySize"]) / 1024 / 1024;
        double freeRam = Convert.ToDouble(ram["FreePhysicalMemory"]) / 1024 / 1024;
        double usedRam = totalRam - freeRam;

        Console.WriteLine($"RAM Used: {usedRam:F2} GB / {totalRam:F2} GB");
        Console.WriteLine($"RAM Free: {freeRam:F2} GB");

        ram.Dispose();
    }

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
}
