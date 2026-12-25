using RestoreGuard.Checks;
using RestoreGuard.Core;
using RestoreGuard.Core.Model;
using RestoreGuard.Providers.DbDump;
using RestoreGuard.Providers.Docker;

namespace RestoreGuard.Tests;

public class DbBackupCoverageCheckTests
{
    // Noon UTC on capture day: the 02:00 dumps are hours old, well inside 26h.
    private static readonly DateTimeOffset Now = new(2026, 7, 4, 12, 0, 0, TimeSpan.Zero);

    private static readonly DbBackupCoverageOptions Options =
        new(["lab55"], TimeSpan.FromHours(26));

    private static Service Db(string name, string image, string state = "running", string host = "lab55") =>
        new(name, host, ServiceKind.Container, state, null, [], image);

    private static BackupArtifact Dump(string target, DateTimeOffset ts, long size) =>
        new(BackupTier.LogicalDb, target, $"lab55:/var/backups/db-prod/{target}.sql.gz",
            ts, size, "pg_dumpall", false);

    [Fact]
    public void GoldenFile_RealLabCatchesDocumentDbMethodMismatch()
    {
        // Assemble the inventory exactly as the CLI does, from the real captured DTOs.
        var containers = DockerInspectParser.Parse(Fixtures.Read("docker-inspect-lab55.json"));
        var services = ServiceAssembler.Build("lab55", containers, new Dictionary<string, ComposeProjectConfig?>());
        var backups = DumpListingParser.Parse(Fixtures.Read("dump-listing-lab55.tsv"), "lab55:/var/backups/db-prod");
        var inventory = new LabInventory(Now, services, backups, []);

        var findings = new DbBackupCoverageCheck(Options).Evaluate(inventory).ToList();

        // The one real problem in the capture: exampleapp-prod runs DocumentDB but
        // gets pg_dumpall'd — predicted as a latent risk in docs/backup-topology.md,
        // live in prod since ~2026-07-03.
        var finding = Assert.Single(findings);
        Assert.Equal("db-backup/method-mismatch", finding.RuleId);
        Assert.Equal(Severity.Red, finding.Severity);
        Assert.Equal("exampleapp-prod-postgres-1", finding.Service);
        // authgate-kc-prod (fresh valid dump) is clean; appfour-postgres is exited (skipped).
    }

    [Theory]
    [InlineData("postgres:17", "", "pg_dumpall")]
    [InlineData("ghcr.io/immich-app/postgres:14-vectorchord0.4.3", "", "pg_dumpall")]
    [InlineData("percona/percona-distribution-postgresql:16", "", "pg_dumpall")]
    [InlineData("percona:8.0", "", "mysqldump")]
    [InlineData("percona/percona-server-mongodb:7.0", "", "mongodump")]
    [InlineData("ghcr.io/ferretdb/postgres-documentdb:17", "", null)]
    // Images the owner built: only the data folder tells.
    [InlineData("my-app-db", "/var/lib/postgresql/data", "pg_dumpall")]
    [InlineData("my-app-db", "/var/lib/postgresql", "pg_dumpall")] // PostgreSQL 18 moved the volume up
    [InlineData("my-app-db", "/var/lib/mysql", "mysqldump")]
    [InlineData("my-app-db", "/data/configdb", "mongodump")]
    [InlineData("my-ferretdb", "/var/lib/postgresql/data", null)]
    public void DatabasesAreRecognizedByNameOrDataFolder(string image, string dataFolder, string? dumpMethod)
    {
        var container = Db("db", image) with { LiveMounts = [new MountSpec("data", dataFolder, false)] };

        Assert.True(DatabaseContainer.IsDatabase(container));
        Assert.Equal(dumpMethod, DatabaseContainer.DumpMethod(container));
    }

    [Theory]
    [InlineData("prometheuscommunity/postgres-exporter:v0.15.0")]
    [InlineData("prom/mysqld-exporter")]
    [InlineData("mongo-express:1.0")]
    [InlineData("postgrest/postgrest:v12")]
    [InlineData("supabase/postgres-meta:v0.84")]
    [InlineData("prodrigestivill/postgres-backup-local:16")]
    [InlineData("fradelg/mysql-cron-backup")]
    [InlineData("ghcr.io/ferretdb/ferretdb:2.0")] // the proxy: its data is in another container
    [InlineData("nginx:1.27")]
    public void ToolsAroundADatabase_NeedNoDump(string image)
    {
        Assert.False(DatabaseContainer.IsDatabase(Db("tool", image)));
        Assert.Empty(new DbBackupCoverageCheck(Options with { RequireProdNaming = false })
            .Evaluate(new LabInventory(Now, [Db("tool", image)], [], [])));
    }

    [Fact]
    public void TwoEnginesOnOneHost_EachJobAnswersForItsOwn()
    {
        // One script dumps both kinds into one folder: one entry per method.
        var postgres = Options with { RequireProdNaming = false, Folder = "lab55:/dumps" };
        var check = new DbBackupCoverageCheck(postgres, postgres with { Method = "mysqldump" });
        BackupArtifact[] Dumped(string name) =>
        [
            .. from method in new[] { "pg_dumpall", "mysqldump" }
               select Dump(name, Now.AddHours(-3), 50000) with { Method = method, Location = $"lab55:/dumps/{name}_20260704.sql.gz" },
        ];

        Assert.Empty(check.Evaluate(new LabInventory(Now,
            [Db("app-db", "postgres:17"), Db("proxy-db", "mariadb:11")], [.. Dumped("app-db"), .. Dumped("proxy-db")], [])));

        // Without a job for it, the engine is still a mismatch.
        var alone = new DbBackupCoverageCheck(postgres);
        Assert.Equal("db-backup/method-mismatch", Assert.Single(alone.Evaluate(new LabInventory(Now,
            [Db("proxy-db", "mariadb:11")], Dumped("proxy-db"), []))).RuleId);
    }

    [Fact]
    public void TwoJobsForOneHost_EitherDumpCounts_AndAGapIsReportedOnce()
    {
        var first = Options with { RequireProdNaming = false, Folder = "lab55:/dumps" };
        var check = new DbBackupCoverageCheck(first, first with { Folder = "lab55:/dumps/app2" });
        BackupArtifact At(string folder, string name) =>
            Dump(name, Now.AddHours(-3), 50000) with { Location = $"{folder}/{name}_20260704.sql.gz" };

        var finding = Assert.Single(check.Evaluate(new LabInventory(Now,
            [Db("app1", "postgres:17"), Db("app2", "postgres:17"), Db("app3", "postgres:17")],
            [At("lab55:/dumps", "app1"), At("lab55:/dumps/app2", "app2"), At("lab55:/elsewhere", "app3")], [])));

        Assert.Equal(("db-backup/uncovered", "app3"), (finding.RuleId, finding.Service));
    }

    [Theory]
    [InlineData("postgis/postgis:16-3.4")]
    [InlineData("timescale/timescaledb:latest-pg16")]
    [InlineData("pgvector/pgvector:pg16")]
    [InlineData("tensorchord/pgvecto-rs:pg14-v0.2.0")] // Immich shipped this one for years
    public void PostgresUnderAnotherName_NeedsADumpToo(string image)
    {
        var check = new DbBackupCoverageCheck(Options with { RequireProdNaming = false });

        var finding = Assert.Single(check.Evaluate(new LabInventory(Now, [Db("app-db", image)], [], [])));
        Assert.Equal("db-backup/uncovered", finding.RuleId);
        Assert.Empty(check.Evaluate(new LabInventory(Now, [Db("app-db", image)], [Dump("app-db", Now.AddHours(-3), 50000)], [])));
    }

    [Fact]
    public void GoldenFile_MariadbJobOnLab98_CleanWhenFreshAndRightMethod()
    {
        // 2026-07-05 capture of the new mysqldump job on lab98 (dumps ~11:02Z).
        var now = new DateTimeOffset(2026, 7, 5, 18, 0, 0, TimeSpan.Zero);
        var backups = DumpListingParser.Parse(
            Fixtures.Read("dump-listing-lab98.tsv"), "lab98:/var/backups/db-98", sqlMethod: "mysqldump");
        Assert.All(backups, b => Assert.Equal("mysqldump", b.Method));

        string[] names = ["seafile-db", "photoprism-db_al", "photoprism-db_at", "mariadb_npm", "mariadb_wp"];
        var services = names.Select(n => Db(n, "mariadb:10.11", host: "lab98")).ToList();
        services.Add(Db("brand-new-db", "mariadb:11", host: "lab98")); // no dump yet

        var options = new DbBackupCoverageOptions(["lab98"], TimeSpan.FromHours(26),
            Method: "mysqldump", RequireProdNaming: false);
        var findings = new DbBackupCoverageCheck(options)
            .Evaluate(new LabInventory(now, services, backups, [])).ToList();

        // All five real DBs are covered and method-correct; only the new one flags.
        var finding = Assert.Single(findings);
        Assert.Equal(("db-backup/uncovered", "brand-new-db"), (finding.RuleId, finding.Service));
    }

    [Fact]
    public void MariadbUnderPgDumpJob_IsMethodMismatch()
    {
        var inventory = new LabInventory(Now,
            [Db("cache-prod-mariadb-1", "mariadb:11")],
            [Dump("cache-prod-mariadb-1", Now.AddHours(-5), 9000)], []);

        var findings = new DbBackupCoverageCheck(Options).Evaluate(inventory).ToList();

        var mismatch = Assert.Single(findings, f => f.RuleId == "db-backup/method-mismatch");
        Assert.Contains("needs mysqldump", mismatch.Evidence);
    }

    [Fact]
    public void WithoutProdNaming_StagingDbsAreExpectedToo()
    {
        var options = new DbBackupCoverageOptions(["lab55"], TimeSpan.FromHours(26),
            RequireProdNaming: false);
        var inventory = new LabInventory(Now,
            [Db("app-staging-postgres-1", "postgres:17")], [], []);

        var finding = Assert.Single(new DbBackupCoverageCheck(options).Evaluate(inventory));
        Assert.Equal("db-backup/uncovered", finding.RuleId);
    }

    [Fact]
    public void UnmatchedRunningDbIsRed()
    {
        var inventory = new LabInventory(Now, [Db("adhoc-postgres", "postgres:16")], [], []);

        var finding = Assert.Single(new DbBackupCoverageCheck(Options).Evaluate(inventory));
        Assert.Equal("db-backup/unmatched", finding.RuleId);
        Assert.Equal(Severity.Red, finding.Severity);
    }

    [Theory]
    [InlineData(1, null)]
    [InlineData(100, "db-backup/stale")]
    public void DbWithoutProdInItsNameIsJudgedByItsDump(int ageHours, string? rule)
    {
        var inventory = new LabInventory(Now, [Db("adhoc-postgres", "postgres:16")],
            [Dump("adhoc-postgres", Now.AddHours(-ageHours), 50_000)], []);

        Assert.Equal(rule, new DbBackupCoverageCheck(Options).Evaluate(inventory).SingleOrDefault()?.RuleId);
    }

    [Fact]
    public void ProdDbWithoutAnyDumpIsRed()
    {
        var inventory = new LabInventory(Now, [Db("newapp-prod-postgres-1", "postgres:17")], [], []);

        var finding = Assert.Single(new DbBackupCoverageCheck(Options).Evaluate(inventory));
        Assert.Equal("db-backup/uncovered", finding.RuleId);
    }

    [Fact]
    public void StaleDumpIsRed()
    {
        var inventory = new LabInventory(Now,
            [Db("app-prod-postgres-1", "postgres:17")],
            [Dump("app-prod-postgres-1", Now.AddDays(-3), 5000)], []);

        var finding = Assert.Single(new DbBackupCoverageCheck(Options).Evaluate(inventory));
        Assert.Equal("db-backup/stale", finding.RuleId);
    }

    [Fact]
    public void ZeroByteDumpIsRed_TinyDumpIsYellow()
    {
        var empty = new LabInventory(Now,
            [Db("a-prod-postgres-1", "postgres:17")],
            [Dump("a-prod-postgres-1", Now.AddHours(-10), 0)], []);
        Assert.Equal("db-backup/empty",
            Assert.Single(new DbBackupCoverageCheck(Options).Evaluate(empty)).RuleId);

        var tiny = new LabInventory(Now,
            [Db("b-prod-postgres-1", "postgres:17")],
            [Dump("b-prod-postgres-1", Now.AddHours(-10), 1398)], []);
        var finding = Assert.Single(new DbBackupCoverageCheck(Options).Evaluate(tiny));
        Assert.Equal("db-backup/small", finding.RuleId);
        Assert.Equal(Severity.Yellow, finding.Severity);
    }

    [Fact]
    public void StagingStoppedAndUncoveredHostsAreSkipped()
    {
        var inventory = new LabInventory(Now,
            [
                Db("app-staging-postgres-1", "postgres:17"),
                Db("old-postgres", "postgres:15", state: "exited"),
                Db("seafile-db", "mariadb:10", host: "lab98"), // covered by PBS images, not Tier 3
            ],
            [], []);

        Assert.Empty(new DbBackupCoverageCheck(Options).Evaluate(inventory));
    }
}
