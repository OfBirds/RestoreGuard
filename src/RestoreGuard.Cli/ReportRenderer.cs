using RestoreGuard.Core;
using RestoreGuard.Core.Model;

namespace RestoreGuard.Cli;

public static class ReportRenderer
{
    public static void Render(Report report, LabInventory inventory, Coverage coverage)
    {
        Console.WriteLine($"RestoreGuard audit — {report.GeneratedAt:u}");
        Console.WriteLine($"{inventory.Services.Count} services, {inventory.Backups.Count} backup artifacts inspected.");
        Console.WriteLine();

        foreach (var finding in report.Findings
                     .OrderByDescending(f => f.Severity)
                     .ThenBy(f => f.Host).ThenBy(f => f.Service))
        {
            WriteSeverity(finding.Severity);
            Console.WriteLine($" {finding.Host}/{finding.Service}  [{finding.RuleId}]");
            Console.WriteLine($"       {finding.Evidence}");
            Console.WriteLine($"       -> {finding.SuggestedAction}");
            Console.WriteLine();
        }

        Console.WriteLine(Summary(report, inventory));
        if (coverage.NotConfigured.Count > 0)
            Console.WriteLine($"Not checked (no config section): {string.Join(", ", coverage.NotConfigured)}.");

        if (report.SuppressedFindings.Count > 0)
        {
            Console.WriteLine();
            Console.WriteLine($"Suppressed findings ({report.SuppressedFindings.Count}):");
            foreach (var f in report.SuppressedFindings)
                Console.WriteLine($"  - {f.Host}/{f.Service} [{f.RuleId}] {f.Evidence}");
        }

        if (report.ActiveSuppressions.Count > 0)
        {
            Console.WriteLine();
            Console.WriteLine($"Active suppressions ({report.ActiveSuppressions.Count}) — audit these periodically:");
            foreach (var s in report.ActiveSuppressions)
                Console.WriteLine($"  - {s.Host}/{s.Service} [{s.RuleId}] {s.Reason} (decided {s.DecidedOn:yyyy-MM-dd}{(s.Expires is { } e ? $", expires {e:yyyy-MM-dd}" : "")})");
        }

        Console.WriteLine();
        // Nothing bad found in what could be read is not the same as healthy.
        var failed = coverage.Probes.Count(p => !p.Ok);
        WriteSeverity(failed > 0 && report.Overall == Severity.Green ? Severity.Yellow : report.Overall);
        Console.WriteLine($" Overall: {report.Overall}{(failed > 0 ? $", but {failed} of {coverage.Probes.Count} probes failed, so this is not the whole picture" : "")}");
    }

    /// <summary>
    /// "Clean" = inventory services no active finding names. A finding names a service by
    /// (host, name) or by (host, compose project), case-insensitively: the references
    /// CheckEngine accepts as suppression targets. Findings on targets outside the inventory
    /// (file-backup sets, PBS datastores, SQLite dirs, storage) count in "across N services"
    /// but cannot make a service unclean, so the count never goes negative.
    /// </summary>
    internal static string Summary(Report report, LabInventory inventory)
    {
        var servicesWithFindings = report.Findings.Select(f => (f.Host, f.Service)).Distinct().Count();
        var named = report.Findings
            .Select(f => (f.Host.ToLowerInvariant(), f.Service.ToLowerInvariant()))
            .ToHashSet();
        // Known limit: matching is by name. Services sharing a name (a K8s workload and its
        // same-named PVC, a container named like its compose project) all go unclean when one
        // is named, so it errs toward "not clean". Revisit if Finding ever carries a target kind.
        bool Named(string host, string? service) =>
            service is not null && named.Contains((host.ToLowerInvariant(), service.ToLowerInvariant()));
        var clean = inventory.Services.Count(s => !Named(s.Host, s.Name) && !Named(s.Host, s.ComposeProject));
        return $"Summary: {Count(report, Severity.Red)} RED, {Count(report, Severity.Yellow)} YELLOW findings across {servicesWithFindings} services; {clean} services clean.";
    }

    private static int Count(Report report, Severity severity) =>
        report.Findings.Count(f => f.Severity == severity);

    private static void WriteSeverity(Severity severity)
    {
        var (color, label) = severity switch
        {
            Severity.Red => (ConsoleColor.Red, "RED "),
            Severity.Yellow => (ConsoleColor.Yellow, "YELLO"),
            _ => (ConsoleColor.Green, "GREEN"),
        };
        Console.ForegroundColor = color;
        Console.Write($"[{label}]");
        Console.ResetColor();
    }
}
