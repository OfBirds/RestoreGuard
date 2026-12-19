using RestoreGuard.Checks;
using RestoreGuard.Core;
using RestoreGuard.Core.Model;
using RestoreGuard.Providers;
using RestoreGuard.Providers.Docker;
using RestoreGuard.Providers.Plex;

namespace RestoreGuard.Tests;

file sealed class RecordingPlexSsh(SshResult result) : ISshProvider
{
    public List<(string Host, string Command)> Calls { get; } = [];

    public Task<SshResult> RunAsync(string hostAlias, string command, CancellationToken ct = default)
    {
        Calls.Add((hostAlias, command));
        return Task.FromResult(result);
    }
}

public class PlexTests
{
    // plex-probe.txt was captured live at this instant (2026-12-18).
    private static readonly DateTimeOffset Captured = DateTimeOffset.FromUnixTimeSeconds(1797617560);
    private static readonly PlexConfig Config = new("plex");
    private static readonly PlexOptions Options =
        new("plex", Config.DatabasePath, Config.EffectiveBackupDir, TimeSpan.FromDays(3.5));

    private static List<Finding> Run(PlexState state, PlexOptions? options = null) =>
        new PlexCheck(state, options ?? Options).Evaluate(LabInventory.Empty with { CapturedAt = Captured }).ToList();

    private static PlexBackupFile Backup(string day, double ageHours, long size = 50_604_032) =>
        new($"com.plexapp.plugins.library.db-{day}", Captured.AddHours(-ageHours), size);

    private static PlexState Healthy(params PlexBackupFile[] backups) =>
        new(true, Captured.AddMinutes(-5), 51_050_496, backups, []);

    [Fact]
    public void GoldenFile_LiveInstallHasFourNativeBackupsAndIsGreen()
    {
        var state = PlexProvider.Parse(Fixtures.Read("plex-probe.txt"));

        Assert.True(state.Running);
        Assert.Equal(51_050_496, state.DbSizeBytes);
        Assert.True(state.BackupDirReadable);
        // Only dated main-library copies count: the blobs DB backups and the LIVE
        // database's own -wal/-shm (undated) sit in the same folder and must not.
        Assert.Equal(
            ["com.plexapp.plugins.library.db-2026-12-09", "com.plexapp.plugins.library.db-2026-12-12",
             "com.plexapp.plugins.library.db-2026-12-15", "com.plexapp.plugins.library.db-2026-12-18"],
            state.Backups.Select(b => b.Name));
        Assert.Empty(state.WalSuspects);
        Assert.Empty(Run(state));
    }

    [Fact]
    public void GoldenFile_HostWithoutPlexIsStoppedMissingAndNeverBackedUp()
    {
        // Captured on a lab host with no Plex at all — the same probe, sent as the
        // SSH command line, still says "stopped" (pgrep -f would match itself there).
        var state = PlexProvider.Parse(Fixtures.Read("plex-probe-absent.txt"));

        Assert.False(state.Running);
        Assert.Null(state.DbSizeBytes);
        Assert.False(state.BackupDirReadable);

        var findings = Run(state);
        Assert.Equal(
            ["plex-backup/never-ran", "plex-db/missing", "plex/not-running"],
            findings.Select(f => f.RuleId).Order(StringComparer.Ordinal));
        Assert.Contains("not listable", Assert.Single(findings, f => f.RuleId == "plex-backup/never-ran").Evidence);
        Assert.Equal(Severity.Yellow, Assert.Single(findings, f => f.RuleId == "plex/not-running").Severity);
    }

    [Fact]
    public void NoNativeBackupsInAReadableDirIsNeverRanRed()
    {
        var finding = Assert.Single(Run(Healthy()));

        Assert.Equal("plex-backup/never-ran", finding.RuleId);
        Assert.Equal(Severity.Red, finding.Severity);
        Assert.Contains(Config.EffectiveBackupDir, finding.Evidence);
        Assert.Equal("plex", finding.Host);
    }

    [Fact]
    public void NewestBackupOlderThanTheLimitIsStaleRed()
    {
        var finding = Assert.Single(Run(Healthy(Backup("2026-12-11", 7 * 24), Backup("2026-12-14", 4 * 24))));

        Assert.Equal("plex-backup/stale", finding.RuleId);
        Assert.Equal(Severity.Red, finding.Severity);
        Assert.Contains("com.plexapp.plugins.library.db-2026-12-14", finding.Evidence);
        Assert.Contains("4.0 days old (limit 3.5)", finding.Evidence);

        // The configured limit is printed as configured, not rounded (0.25 once read "0.3").
        var tight = Assert.Single(Run(Healthy(Backup("2026-12-18", 14)), Options with { MaxBackupAge = TimeSpan.FromDays(0.25) }));
        Assert.Contains("0.6 days old (limit 0.25)", tight.Evidence);
    }

    [Fact]
    public void ZeroByteNewestBackupIsEmptyRedEvenWithGoodOlderOnes()
    {
        var finding = Assert.Single(Run(Healthy(Backup("2026-12-15", 3 * 24), Backup("2026-12-18", 14, size: 0))));

        Assert.Equal("plex-backup/empty", finding.RuleId);
        Assert.Equal(Severity.Red, finding.Severity);
    }

    [Fact]
    public void WalNextToABackupIsHotCopyRiskYellow()
    {
        var state = Healthy(Backup("2026-12-18", 14)) with
        {
            WalSuspects = ["com.plexapp.plugins.library.db-2026-12-18-wal"],
        };

        var finding = Assert.Single(Run(state));

        Assert.Equal("plex-db/hot-copy-risk", finding.RuleId);
        Assert.Equal(Severity.Yellow, finding.Severity);
        Assert.Contains("com.plexapp.plugins.library.db-2026-12-18-wal", finding.Evidence);
        Assert.Contains("sqliteBackupDirs", finding.SuggestedAction);
    }

    [Fact]
    public void StoppedServerIsYellowUnlessRunningIsNotRequired()
    {
        var stopped = Healthy(Backup("2026-12-18", 14)) with { Running = false };

        Assert.Equal("plex/not-running", Assert.Single(Run(stopped)).RuleId);
        Assert.Empty(Run(stopped, Options with { RequireRunning = false }));
    }

    [Fact]
    public void Parse_KeepsBackupWalFilesAsSuspectsButNotTheLiveDatabaseWal()
    {
        var state = PlexProvider.Parse("""
            process running
            db 1797617414 51050496
            file 1797566647 50604032 com.plexapp.plugins.library.db-2026-12-18
            file 1797566650 32768 com.plexapp.plugins.library.db-2026-12-18-shm
            file 1797566650 4120 com.plexapp.plugins.library.blobs.db-2026-12-18-wal
            file 1797617531 50609000 com.plexapp.plugins.library.db-wal
            """);

        Assert.Single(state.Backups);
        Assert.Equal(
            ["com.plexapp.plugins.library.db-2026-12-18-shm", "com.plexapp.plugins.library.blobs.db-2026-12-18-wal"],
            state.WalSuspects);
    }

    [Theory]
    [InlineData("")]
    [InlineData("process running")]
    [InlineData("db missing\nbackupdir unreadable")]
    public void Parse_OutputWithoutProcessAndDbLinesIsAProviderErrorNotGreen(string output) =>
        Assert.Throws<ProviderException>(() => PlexProvider.Parse(output));

    [Fact]
    public void Parse_GarbledStatLineIsAProviderError()
    {
        var error = Assert.Throws<ProviderException>(() => PlexProvider.Parse("process running\ndb soon 12"));
        Assert.Contains("db soon 12", error.Message);
    }

    [Fact]
    public async Task Provider_OneQuotedReadOnlyRoundTrip()
    {
        var ssh = new RecordingPlexSsh(new SshResult(0, Fixtures.Read("plex-probe.txt"), ""));
        var config = new PlexConfig("myplexhost", "/srv/o'brien/Plex Media Server/");

        var state = await new PlexProvider(ssh).GetAsync(config);

        Assert.Equal(4, state.Backups.Count);
        var (host, command) = Assert.Single(ssh.Calls);
        Assert.Equal("myplexhost", host);
        // A quote in the path can't break out of the shell word; the trailing slash is normalized.
        Assert.Contains(@"cd '/srv/o'\''brien/Plex Media Server/Plug-in Support/Databases'", command);
        Assert.Contains(@"stat -c 'db %Y %s' '/srv/o'\''brien/Plex Media Server/Plug-in Support/Databases/com.plexapp.plugins.library.db'", command);
        // Read-only: nothing that writes, moves, or deletes.
        Assert.DoesNotContain(">", command.Replace("2>/dev/null", ""));
        Assert.DoesNotContain("pgrep -f", command);
    }

    [Fact]
    public async Task Provider_FailedSshIsAProviderError()
    {
        var ssh = new RecordingPlexSsh(new SshResult(255, "", "ssh: connect to host myplexhost port 22: Connection refused"));

        var error = await Assert.ThrowsAsync<ProviderException>(() => new PlexProvider(ssh).GetAsync(new PlexConfig("myplexhost")));

        Assert.Contains("Connection refused", error.Message);
    }

    [Fact]
    public void Config_BackupDirDefaultsToTheDatabasesFolder()
    {
        Assert.Equal(
            "/var/lib/plexmediaserver/Library/Application Support/Plex Media Server/Plug-in Support/Databases",
            Config.EffectiveBackupDir);
        Assert.Equal("/mnt/plex-backups", (Config with { BackupDir = "/mnt/plex-backups/" }).EffectiveBackupDir);
    }

    [Fact]
    public void NativeBackupsBecomeFileBackupArtifacts_NotLogicalDb()
    {
        // LogicalDb artifacts drive the dump-coverage check's host matching — a Plex
        // backup there would cross-talk with it. FileBackup is deliberate.
        var artifacts = PlexProvider.ToArtifacts(PlexProvider.Parse(Fixtures.Read("plex-probe.txt")), Config);

        Assert.Equal(4, artifacts.Count);
        Assert.All(artifacts, a =>
        {
            Assert.Equal(BackupTier.FileBackup, a.Tier);
            Assert.Equal("plex-native", a.Method);
            Assert.Equal("plex library db", a.TargetService);
            Assert.Equal("plex", a.StoredOn);
        });
        Assert.Equal($"{Config.EffectiveBackupDir}/com.plexapp.plugins.library.db-2026-12-18", artifacts[^1].Location);
    }
}
