using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace ServerPulse;

internal class ReportGenerator
{
    public string GenerateReport(
        Queue<(DateTime timestamp, float cpu, double ram)> monitoringHistory,
        DateTime monitoringStarted,
        DateTime monitoringEnded,
        IReadOnlyCollection<string> hardwareSnapshot)
    {
        ArgumentNullException.ThrowIfNull(monitoringHistory);
        ArgumentNullException.ThrowIfNull(hardwareSnapshot);

        var readings = monitoringHistory.ToArray();
        DateTime reportDate = DateTime.Now;
        TimeSpan duration = monitoringEnded - monitoringStarted;

        StringBuilder report = new();

        report.AppendLine("================================================");
        report.AppendLine("                 SERVERPULSE REPORT");
        report.AppendLine("================================================");
        report.AppendLine($"Computer: {Environment.MachineName}");
        report.AppendLine($"Operating System: {Environment.OSVersion}");
        report.AppendLine($".NET Version: {Environment.Version}");
        report.AppendLine($"Architecture: {System.Runtime.InteropServices.RuntimeInformation.OSArchitecture}");
        report.AppendLine($"Report generated: {reportDate}");
        report.AppendLine($"Monitoring started: {monitoringStarted}");
        report.AppendLine($"Monitoring ended: {monitoringEnded}");
        report.AppendLine($"Monitoring duration: {duration:hh\\:mm\\:ss}");
        report.AppendLine();

        report.AppendLine("CPU STATISTICS");
        report.AppendLine("--------------------------------");
        if (readings.Length > 0)
        {
            float[] cpu = readings.Select(item => item.cpu).ToArray();
            report.AppendLine($"Average CPU: {cpu.Average().ToString("F2", CultureInfo.InvariantCulture)}%");
            report.AppendLine($"Highest CPU: {cpu.Max().ToString("F2", CultureInfo.InvariantCulture)}%");
            report.AppendLine($"Lowest CPU: {cpu.Min().ToString("F2", CultureInfo.InvariantCulture)}%");
        }
        else
        {
            report.AppendLine("No CPU readings were collected.");
        }

        report.AppendLine();
        report.AppendLine("RAM STATISTICS");
        report.AppendLine("--------------------------------");
        if (readings.Length > 0)
        {
            double[] ram = readings.Select(item => item.ram).ToArray();
            report.AppendLine($"Average RAM used: {ram.Average().ToString("F2", CultureInfo.InvariantCulture)} GB");
            report.AppendLine($"Highest RAM used: {ram.Max().ToString("F2", CultureInfo.InvariantCulture)} GB");
            report.AppendLine($"Lowest RAM used: {ram.Min().ToString("F2", CultureInfo.InvariantCulture)} GB");
        }
        else
        {
            report.AppendLine("No RAM readings were collected.");
        }

        report.AppendLine();
        report.AppendLine("READING INFORMATION");
        report.AppendLine("--------------------------------");
        report.AppendLine($"Readings included: {readings.Length}");
        report.AppendLine("Note: The live history keeps only the latest 60 readings.");

        report.AppendLine();
        report.AppendLine("LATEST HARDWARE INVENTORY");
        report.AppendLine("--------------------------------");
        if (hardwareSnapshot.Count > 0)
        {
            foreach (string item in hardwareSnapshot.OrderBy(
                         item => item, StringComparer.OrdinalIgnoreCase))
            {
                report.AppendLine(item);
            }
        }
        else
        {
            report.AppendLine("Hardware inventory was not available.");
        }

        report.AppendLine();
        report.AppendLine("================================================");
        report.AppendLine("                 END OF REPORT");
        report.AppendLine("================================================");

        string reportDirectory = Path.Combine(AppContext.BaseDirectory, "reports");
        Directory.CreateDirectory(reportDirectory);

        string reportFile = Path.Combine(
            reportDirectory,
            $"ServerPulse_Report_{reportDate:yyyy-MM-dd_HH-mm-ss}.txt");

        File.WriteAllText(reportFile, report.ToString(), Encoding.UTF8);
        return reportFile;
    }
}
