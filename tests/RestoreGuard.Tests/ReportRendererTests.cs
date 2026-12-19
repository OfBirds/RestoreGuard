using RestoreGuard.Cli;
using RestoreGuard.Core;
using RestoreGuard.Core.Model;

namespace RestoreGuard.Tests;

/// <summary>The console summary line. "Clean" counts inventory services no finding names; it
/// used to be inventory size minus finding targets, which undercounted and went negative once
/// non-container checks (file backups, PBS, SQLite, ...) named targets outside the inventory.</summary>
public class ReportRendererTests
{
    private static Service Svc(string host, string name, ServiceKind kind = ServiceKind.Container, string? project = null) =>
        new(name, host, kind, "running", null, [], null, project);

    private static Finding F(Severity severity, string host, string service, string ruleId) =>
        new(ruleId, severity, service, host, "evidence", "action");

    private static string Summary(IReadOnlyList<Service> services, params Finding[] findings) =>
        ReportRenderer.Summary(
            new Report(DateTimeOffset.UnixEpoch, findings, [], []),
            new LabInventory(DateTimeOffset.UnixEpoch, services, [], []));

    [Fact]
    public void ContainerOnly_CleanIsServicesWithoutFindings()
    {
        var summary = Summary(
            [Svc("docker1", "app"), Svc("docker1", "db"), Svc("docker1", "cache")],
            F(Severity.Red, "docker1", "app", "mount-drift/missing-live"),
            F(Severity.Yellow, "docker1", "app", "config-drift/stale-config"),
            F(Severity.Yellow, "docker1", "db", "db-backup/small"));

        Assert.Equal("Summary: 1 RED, 2 YELLOW findings across 2 services; 1 services clean.", summary);
    }

    [Fact]
    public void NonContainerOnly_NeverGoesNegative()
    {
        // A config with only non-container sections: no inventory services at all (was -2).
        var summary = Summary([],
            F(Severity.Red, "nas", "photos", "sqlite/hot-copy"),
            F(Severity.Yellow, "pbs", "datastore1", "pbs/verify-stale"));

        Assert.Equal("Summary: 1 RED, 1 YELLOW findings across 2 services; 0 services clean.", summary);
    }

    [Fact]
    public void Mixed_OnlyFindingsNamingAnInventoryServiceMakeItUnclean()
    {
        // Kubernetes clusters and buckets are inventory services; file-backup sets and
        // datastores are not. db and the bucket stay clean (was 4 - 4 = 0).
        var summary = Summary(
            [Svc("docker1", "app"), Svc("docker1", "db"),
             Svc("cluster-a", "cluster-a cluster", ServiceKind.K8sCluster),
             Svc("backups", "backups bucket", ServiceKind.ObjectStorageBucket)],
            F(Severity.Red, "docker1", "app", "mount-drift/missing-live"),
            F(Severity.Red, "cluster-a", "cluster-a cluster", "k8s-backup/stale"),
            F(Severity.Red, "nas", "documents", "file-backup/stale"),
            F(Severity.Yellow, "pbs", "datastore1", "pbs/gc-stale"));

        Assert.Equal("Summary: 3 RED, 1 YELLOW findings across 4 services; 2 services clean.", summary);
    }

    [Fact]
    public void ComposeProjectFinding_CoversEveryContainerInTheProject()
    {
        var summary = Summary(
            [Svc("docker1", "web-app", project: "web"), Svc("docker1", "web-worker", project: "web"), Svc("docker1", "db")],
            F(Severity.Yellow, "docker1", "web", "mount-drift/unresolved-declared"));

        Assert.Equal("Summary: 0 RED, 1 YELLOW findings across 1 services; 1 services clean.", summary);
    }

    [Fact]
    public void Match_IsCaseInsensitive_LikeSuppressions()
    {
        // suppression/expired echoes host/service as typed in the suppressions file.
        var summary = Summary([Svc("docker1", "App")],
            F(Severity.Yellow, "DOCKER1", "app", "suppression/expired"));

        Assert.Equal("Summary: 0 RED, 1 YELLOW findings across 1 services; 0 services clean.", summary);
    }
}
