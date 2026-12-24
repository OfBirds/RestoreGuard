using System.Text.Json;
using RestoreGuard.Cli;
using RestoreGuard.Providers;
using RestoreGuard.Providers.Docker;
using RestoreGuard.Providers.Kubernetes;
using RestoreGuard.Providers.Plex;

namespace RestoreGuard.Tests;

/// <summary>One host answers, one is broken: the console contract under partial
/// failure. Progress narration must go to stderr only (stdout is the --json
/// contract), every probe must be visibly accounted for, and a dead host must
/// surface as a provider error + exit 1 — never a hang, never silence.</summary>
file sealed class HalfDeadLabSsh : ISshProvider
{
    public Task<SshResult> RunAsync(string hostAlias, string command, CancellationToken ct = default) =>
        Task.FromResult(hostAlias == "goodhost"
            ? new SshResult(0, command.Contains("ps -aq") ? "" : "[]", "")
            : new SshResult(-1, "", $"ssh to '{hostAlias}' timed out after 120s (command: {command[..Math.Min(20, command.Length)]}...)"));
}

file sealed class PlexHostSsh(string stdout) : ISshProvider
{
    public Task<SshResult> RunAsync(string hostAlias, string command, CancellationToken ct = default) =>
        Task.FromResult(new SshResult(0, stdout, ""));
}

/// <summary>Two Docker hosts, each with a database container called app-db and a dump job
/// of its own. The job on host2 is dead: its folder is empty.</summary>
file sealed class DeadDumpJobSsh : ISshProvider
{
    public Task<SshResult> RunAsync(string hostAlias, string command, CancellationToken ct = default)
    {
        var newest = DateTimeOffset.UtcNow.AddHours(-3);
        return Task.FromResult(new SshResult(0,
            command.Contains("docker") ? """{"Name":"/app-db","State":{"Status":"running"},"Config":{"Image":"postgres:16"}}"""
            : hostAlias == "host1" ? $"app-db_{newest:yyyyMMdd}.sql.gz\t50000\t{newest.ToUnixTimeSeconds()}\n"
            : "", ""));
    }
}

// reports-env collection: with no reporting configured the audit persists to the
// DEFAULT folder, so these tests must redirect it (env var) away from the real
// per-user documents folder — and env vars are process-wide.
[Collection("reports-env")]
public class AuditRunnerTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("rg-audit-test");
    private readonly string? _originalReportsDir = Environment.GetEnvironmentVariable(ReportPublisher.ReportsDirEnvVar);

    public AuditRunnerTests() => Environment.SetEnvironmentVariable(
        ReportPublisher.ReportsDirEnvVar, Path.Combine(_dir.FullName, "default-reports"));

    public void Dispose()
    {
        Environment.SetEnvironmentVariable(ReportPublisher.ReportsDirEnvVar, _originalReportsDir);
        _dir.Delete(recursive: true);
    }

    internal static Task<(int Exit, string StdOut, string StdErr)> RunAsync(
        RestoreGuardConfig config, string configDir, ISshProvider? ssh = null, bool json = true) =>
        CaptureAsync(() => AuditRunner.RunAsync(config, configDir, ssh ?? new HalfDeadLabSsh(), json));

    internal static async Task<(int Exit, string StdOut, string StdErr)> CaptureAsync(Func<Task<int>> run)
    {
        var stdout = new StringWriter();
        var stderr = new StringWriter();
        var (origOut, origErr) = (Console.Out, Console.Error);
        try
        {
            Console.SetOut(stdout);
            Console.SetError(stderr);
            var exit = await run();
            return (exit, stdout.ToString(), stderr.ToString());
        }
        finally
        {
            Console.SetOut(origOut);
            Console.SetError(origErr);
        }
    }

    [Fact]
    public async Task FailedProbe_IsPartOfTheConsoleVerdict()
    {
        var (exit, stdout, _) = await RunAsync(new RestoreGuardConfig(SmartHosts: ["goodhost", "deadhost"]), _dir.FullName, json: false);
        Assert.Equal(1, exit);
        Assert.Contains("[YELLO] Overall: Green, but 1 of 2 probes failed, so this is not the whole picture", stdout);
    }

    [Fact]
    public async Task PartialFailure_ProgressOnStderr_CleanJsonOnStdout_ExitCode1()
    {
        var config = new RestoreGuardConfig([], null, null, 26, null, null, null, null, null, null) with
        {
            DockerHosts = [new DockerHostConfig("goodhost"), new DockerHostConfig("deadhost")],
        };

        var (exit, stdout, progress) = await RunAsync(config, _dir.FullName);

        // A failed probe makes the run partial: exit 1, not a green lie.
        Assert.Equal(1, exit);

        // stdout is EXACTLY the JSON document — parseable, marked partial, naming the dead host.
        using var report = JsonDocument.Parse(stdout);
        Assert.True(report.RootElement.GetProperty("partial").GetBoolean());
        var errors = report.RootElement.GetProperty("providerErrors").EnumerateArray().Select(e => e.GetString()).ToList();
        Assert.Contains(errors, e => e!.Contains("deadhost") && e.Contains("timed out"));

        // The report says what it looked at and which sections nobody configured.
        var coverage = report.RootElement.GetProperty("coverage");
        Assert.Equal(
            ["dockerHosts goodhost True", "dockerHosts deadhost False"],
            coverage.GetProperty("probes").EnumerateArray().Select(p =>
                $"{p.GetProperty("section").GetString()} {p.GetProperty("target").GetString()} {p.GetProperty("ok").GetBoolean()}"));
        var notConfigured = coverage.GetProperty("notConfigured").EnumerateArray().Select(s => s.GetString()).ToList();
        Assert.Contains("pveNodes", notConfigured);
        Assert.DoesNotContain("dockerHosts", notConfigured);

        // stderr narrates every probe: the header, the success, the failure.
        Assert.Contains("auditing: 2 probe(s)", progress);
        Assert.Contains("ok    [dockerHosts] goodhost", progress);
        Assert.Contains("FAIL  [dockerHosts] deadhost", progress);
        Assert.Contains("discovery done", progress);

        // Even with no reporting section, the report was persisted (default folder).
        Assert.Contains("report ok    folder", progress);
        Assert.True(File.Exists(Path.Combine(_dir.FullName, "default-reports", "latest.json")));
    }

    [Fact]
    public async Task DeadDumpJob_IsNotHiddenByASameNamedDatabaseOnAnotherHost()
    {
        var config = new RestoreGuardConfig(
            [new DockerHostConfig("host1"), new DockerHostConfig("host2")],
            [
                new LogicalDbBackupConfig("host1", "/dumps", ["host1"], RequireProdNaming: false),
                new LogicalDbBackupConfig("host2", "/dumps", ["HOST2"], RequireProdNaming: false),
            ]);

        var (exit, stdout, _) = await RunAsync(config, _dir.FullName, new DeadDumpJobSsh());

        Assert.Equal(1, exit);
        using var report = JsonDocument.Parse(stdout);
        var finding = Assert.Single(report.RootElement.GetProperty("findings").EnumerateArray());
        Assert.Equal("db-backup/uncovered", finding.GetProperty("ruleId").GetString());
        Assert.Equal("host2", finding.GetProperty("host").GetString());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task NothingToAudit_IsRefusedNeverGreen(bool json)
    {
        var reportingOnly = new RestoreGuardConfig(
            Reporting: new ReportingConfig(new FolderSinkConfig(Path.Combine(_dir.FullName, "reports"))));

        var (exit, stdout, progress) = await RunAsync(reportingOnly, _dir.FullName, json: json);

        Assert.Equal(2, exit);
        Assert.Empty(stdout);
        Assert.Contains("Nothing to audit", progress);
        Assert.False(Directory.Exists(Path.Combine(_dir.FullName, "reports"))); // nothing published either
    }

    [Fact]
    public async Task TextReport_NamesTheSectionsThatAreNotConfigured()
    {
        var (_, stdout, _) = await RunAsync(
            new RestoreGuardConfig([new DockerHostConfig("goodhost")]), _dir.FullName, json: false);

        Assert.Contains("Not checked (no config section): logicalDbBackups, pveNodes, trueNas,", stdout);
    }

    [Fact]
    public async Task DashboardHostThatCannotBeRead_IsAProviderError()
    {
        // The k3s node answers, so the check itself has nothing to report.
        var config = new RestoreGuardConfig(DashboardDrift: new DashboardDriftCliConfig("goodhost", ["deadhost"]));

        var (exit, stdout, _) = await RunAsync(config, _dir.FullName);

        Assert.Equal(1, exit);
        using var report = JsonDocument.Parse(stdout);
        Assert.Contains("docker ps failed on deadhost",
            Assert.Single(report.RootElement.GetProperty("providerErrors").EnumerateArray()).GetString());
    }

    [Fact]
    public async Task KubernetesProviderFailure_IsPartialAndTrackedByClusterAlias()
    {
        var config = new RestoreGuardConfig([], null, null, 26, null, null, null, null, null, null,
            KubernetesClusters: [new KubernetesClusterConfig("cluster-a", "deadhost")]);

        var (exit, stdout, progress) = await RunAsync(config, _dir.FullName);

        Assert.Equal(1, exit);
        using var report = JsonDocument.Parse(stdout);
        Assert.True(report.RootElement.GetProperty("partial").GetBoolean());
        Assert.Contains(report.RootElement.GetProperty("providerErrors").EnumerateArray().Select(e => e.GetString()),
            e => e!.Contains("deadhost"));
        Assert.Contains("auditing: 8 probe(s)", progress);
        Assert.Contains("FAIL  [kubernetesClusters] deadhost", progress);
    }

    [Fact]
    public async Task Plex_ProbeFeedsInventoryArtifactsAndItsCheck()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var ssh = new PlexHostSsh($"""
            process running
            db {now} 4096
            file {now - 3600} 2048 com.plexapp.plugins.library.db-2026-12-18
            file {now - 3600} 32768 com.plexapp.plugins.library.db-2026-12-18-shm
            """);
        var config = new RestoreGuardConfig([], null, null, 26, null, null, null, null, null, null,
            Plex: new PlexConfig("plexhost"));

        var (exit, stdout, progress) = await RunAsync(config, _dir.FullName, ssh);

        Assert.Equal(0, exit); // YELLOW only
        using var report = JsonDocument.Parse(stdout);
        Assert.Equal(1, report.RootElement.GetProperty("counts").GetProperty("backupArtifacts").GetInt32());
        var finding = Assert.Single(report.RootElement.GetProperty("findings").EnumerateArray());
        Assert.Equal("plex-db/hot-copy-risk", finding.GetProperty("ruleId").GetString());
        Assert.Contains("ok    [plex] plexhost", progress);
    }

    [Fact]
    public async Task PlexProviderFailure_IsPartialNeverGreen()
    {
        var config = new RestoreGuardConfig([], null, null, 26, null, null, null, null, null, null,
            Plex: new PlexConfig("deadhost"));

        var (exit, stdout, progress) = await RunAsync(config, _dir.FullName);

        Assert.Equal(1, exit);
        using var report = JsonDocument.Parse(stdout);
        Assert.True(report.RootElement.GetProperty("partial").GetBoolean());
        Assert.Contains("FAIL  [plex] deadhost", progress);
    }

    [Fact]
    public async Task ConfiguredFolderSink_ReceivesTheExactStdoutReport()
    {
        var reports = Path.Combine(_dir.FullName, "configured-reports");
        var config = new RestoreGuardConfig([new DockerHostConfig("goodhost")], null, null, 26,
            null, null, null, null, null, null,
            Reporting: new ReportingConfig(new FolderSinkConfig(reports, Id: "spool")));

        var (exit, stdout, progress) = await RunAsync(config, _dir.FullName);

        Assert.Equal(0, exit);
        Assert.Contains($"report ok    folder {reports}", progress);

        using var stored = JsonDocument.Parse(File.ReadAllText(Path.Combine(reports, "latest.json")));
        using var std = JsonDocument.Parse(stdout);
        // Stored copy is stamped with its own target; stdout has none...
        Assert.Equal("spool", stored.RootElement.GetProperty("target").GetString());
        Assert.Equal(JsonValueKind.Null, std.RootElement.GetProperty("target").ValueKind);
        // ...but the content hash is identical (target/hash are excluded from the hash).
        Assert.Equal(std.RootElement.GetProperty("hash").GetString(),
            stored.RootElement.GetProperty("hash").GetString());

        Assert.False(Directory.Exists(Path.Combine(_dir.FullName, "default-reports")));
    }

    [Fact]
    public async Task SinkFailure_IsLoudAndFailsTheExitCode()
    {
        // A FILE where the reports folder should be: CreateDirectory will throw.
        var blocked = Path.Combine(_dir.FullName, "not-a-folder");
        File.WriteAllText(blocked, "occupied");
        var config = new RestoreGuardConfig([new DockerHostConfig("goodhost")], null, null, 26,
            null, null, null, null, null, null,
            Reporting: new ReportingConfig(new FolderSinkConfig(blocked)));

        var (exit, stdout, progress) = await RunAsync(config, _dir.FullName);

        // The report still reached stdout intact...
        using var report = JsonDocument.Parse(stdout);
        Assert.False(report.RootElement.GetProperty("partial").GetBoolean());
        // ...but an undelivered report is a failed audit night: exit 1 + a FAIL line.
        Assert.Equal(1, exit);
        Assert.Contains($"report FAIL  folder {blocked}", progress);
    }
}
