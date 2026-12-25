using RestoreGuard.Checks;
using RestoreGuard.Core;
using RestoreGuard.Core.Model;

namespace RestoreGuard.Tests;

public class CheckEngineTests
{
    private static readonly DateTimeOffset Now = new(2026, 7, 4, 12, 0, 0, TimeSpan.Zero);

    private sealed class FixedCheck(params Finding[] findings) : ICheck
    {
        public string RuleId => "test-rule";
        public IEnumerable<Finding> Evaluate(LabInventory inventory) => findings;
    }

    private static Finding RedFinding(string service = "vaultwarden", string host = "lab98") =>
        new("test-rule", Severity.Red, service, host, "evidence", "action");

    private static LabInventory InventoryWith(params string[] serviceNames) =>
        new(Now,
            serviceNames.Select(n => new Service(n, "lab98", ServiceKind.Container, "running", null, [], null)).ToList(),
            [], []);

    [Fact]
    public void EmptyInventoryIsGreen()
    {
        var report = new CheckEngine([]).Run(LabInventory.Empty, [], Now);

        Assert.Equal(Severity.Green, report.Overall);
        Assert.Empty(report.Findings);
    }

    [Fact]
    public void UnsuppressedFindingSurfacesAndDrivesOverall()
    {
        var engine = new CheckEngine([new FixedCheck(RedFinding())]);

        var report = engine.Run(LabInventory.Empty, [], Now);

        Assert.Equal(Severity.Red, report.Overall);
        Assert.Single(report.Findings);
        Assert.Empty(report.SuppressedFindings);
    }

    [Fact]
    public void MatchingSuppressionMovesFindingToSuppressedBucket()
    {
        var engine = new CheckEngine([new FixedCheck(RedFinding())]);
        var suppression = new Suppression("lab98", "vaultwarden", "test-rule", "accepted", new DateOnly(2026, 6, 29));

        var report = engine.Run(InventoryWith("vaultwarden"), [suppression], Now);

        Assert.Equal(Severity.Green, report.Overall);
        Assert.Empty(report.Findings);
        Assert.Single(report.SuppressedFindings);
        Assert.Single(report.ActiveSuppressions);
    }

    [Fact]
    public void ExpiredSuppressionNoLongerHidesFindingAndFailsLoud()
    {
        var engine = new CheckEngine([new FixedCheck(RedFinding())]);
        var expired = new Suppression("lab98", "vaultwarden", "test-rule", "accepted",
            new DateOnly(2026, 1, 1), Expires: new DateOnly(2026, 6, 1));

        var report = engine.Run(InventoryWith("vaultwarden"), [expired], Now);

        Assert.Equal(Severity.Red, report.Overall);
        Assert.Equal(2, report.Findings.Count);
        Assert.Contains(report.Findings, f => f.RuleId == "test-rule");
        // The rotting entry itself is a finding — expired suppressions must not linger.
        Assert.Contains(report.Findings, f => f.RuleId == "suppression/expired");
        Assert.Empty(report.SuppressedFindings);
    }

    [Fact]
    public void SuppressionForOtherServiceDoesNotMatch()
    {
        var engine = new CheckEngine([new FixedCheck(RedFinding(service: "gitea"))]);
        var suppression = new Suppression("lab98", "vaultwarden", "test-rule", "accepted", new DateOnly(2026, 6, 29));

        var report = engine.Run(InventoryWith("gitea", "vaultwarden"), [suppression], Now);

        Assert.Single(report.Findings);
        Assert.Empty(report.SuppressedFindings);
    }

    [Fact]
    public void SuppressionWhoseTargetVanishedFailsLoud()
    {
        // The Zitadel->Keycloak rot: the suppressed container no longer exists.
        var suppression = new Suppression("lab55", "authgate-zitadel-postgres",
            "db-backup/unmatched", "was staging zitadel", new DateOnly(2026, 6, 29));

        var report = new CheckEngine([]).Run(InventoryWith("authgate-kc-prod-postgres-1"), [suppression], Now);

        var finding = Assert.Single(report.Findings);
        Assert.Equal(("suppression/unknown-target", Severity.Yellow), (finding.RuleId, finding.Severity));
    }

    [Fact]
    public void SuppressionTargetsCanBeStorageOrComposeProjects()
    {
        var inventory = new LabInventory(Now,
            [new Service("telegraf", "lab98", ServiceKind.Container, "running", null, [], null, ComposeProject: "zigbee")],
            [],
            [new StorageTarget("ssd_pool_one/photos", "truenas", 1, 1, "available", null)]);

        List<Suppression> suppressions =
        [
            new("truenas", "ssd_pool_one/photos", "cloudsync/not-off-box", "accepted", new DateOnly(2026, 6, 29)),
            new("lab98", "zigbee", "mount-drift/unresolved-declared", "portainer stack", new DateOnly(2026, 6, 29)),
        ];

        var report = new CheckEngine([]).Run(inventory, suppressions, Now);

        Assert.Empty(report.Findings);
    }

    [Fact]
    public void SuppressionThatHidesAFindingIsNotDead()
    {
        // An orphaned image backup names a guest that is gone, so nothing else knows the name.
        var report = new CheckEngine([new FixedCheck(RedFinding("old-vm", "-"))])
            .Run(LabInventory.Empty, [new("-", "old-vm", "test-rule", "kept on purpose", new DateOnly(2026, 7, 1))], Now);

        Assert.Empty(report.Findings);
        Assert.Single(report.SuppressedFindings);
    }

    [Fact]
    public void SuppressionOfATargetThatIsFineIsNotDead()
    {
        // Findings have these names, but none is a service or a storage. All are healthy here.
        var limit = TimeSpan.FromHours(26);
        BackupArtifact Fresh(BackupTier tier, string target, string? method = null) => new(tier, target, "x", Now, 100, method, false, "ok");
        var inventory = LabInventory.Empty with
        {
            CapturedAt = Now,
            Backups =
            [
                Fresh(BackupTier.FileBackup, "appdata"), Fresh(BackupTier.CloudSync, "photos to cloud", "rclone-offsite"),
                Fresh(BackupTier.CloudSync, "store1", "rclone-pbs-offsite"), Fresh(BackupTier.CloudSync, "tank/docs/sub", "rclone-push"),
            ],
            Dashboard = new DashboardRegistry { IsReachable = true, Services = [new DashboardService { Name = "wiki" }] },
            Hosts = [new DockerHost { IpAddress = "docker", Containers = [new RunningContainer { Name = "wiki", Ports = [new PublishedPort { HostPort = 80 }] }] }],
            ClusterHost = "k3s",
        };
        ICheck[] checks =
        [
            new FileBackupCheck([new("appdata", "nas", limit)]),
            new OffsiteJobCheck([new("photos to cloud", "nas", limit)]),
            new PbsOffsiteCheck(new("pbs", "store1", limit)),
            new PbsMaintenanceCheck(new("main", Now, 1, Now, "OK", HostBackups: [new("laptop", Now)]), new("pbs", limit)),
            new PlexCheck(new(true, Now, 1000, [new("db-2026-07-04", Now, 1000)], []), new("media", "/db", "/backups", limit)),
            new SqliteHotCopyCheck([new("app dbs", "nas", "/copies", [])]),
            new ZfsReplicationCheck([new("tank", "nas", "tank", "nas2", "backup/tank", Now, "a", Now, "a")], [new("tank", limit, limit)]),
            new KubernetesCheck([new("home", [new("shop", "data", "Bound", null)], [], false, [], [], Now)], [new("home", "k3s", limit, VeleroRequired: false)]),
            new TrueNasBackupCheck(new("truenas", limit, limit)),
            new DashboardRegistrationDriftCheck(),
        ];
        (string Host, string Service)[] accepted =
        [
            ("nas", "appdata"), ("nas", "photos to cloud"), ("pbs", "store1"), ("pbs", "main"), ("pbs", "laptop"),
            ("media", "plex media server"), ("media", "plex library db"), ("nas", "app dbs"), ("nas", "tank"), ("nas2", "tank"),
            ("home", "shop/data"), ("truenas", "tank/docs/sub"), ("docker", "docker/wiki"), ("k3s", "dashboard-registry"),
        ];

        var report = new CheckEngine(checks).Run(inventory,
            [.. accepted.Select(a => new Suppression(a.Host, a.Service, "any/rule", "accepted", new DateOnly(2026, 7, 1)))], Now);

        Assert.Empty(report.Findings);
    }
}
