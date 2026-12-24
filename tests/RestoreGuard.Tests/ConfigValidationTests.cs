using RestoreGuard.Cli;
using RestoreGuard.Providers.Docker;
using RestoreGuard.Providers.FileBackups;
using RestoreGuard.Providers.Plex;
using RestoreGuard.Providers.Pve;

namespace RestoreGuard.Tests;

public class ConfigValidationTests
{
    private static RestoreGuardConfig Minimal() =>
        new([], null, null, 26, null, null, null, null, null, null);

    [Fact]
    public void EmptyConfigIsValid() => Assert.Empty(Minimal().Validate());

    [Fact]
    public void EmptyHostsAreCaughtWithFieldNames()
    {
        // The exact broken config the v0.1.0 wizard could write: y to dumps, empty host.
        var config = Minimal() with
        {
            DockerHosts = [new DockerHostConfig("")],
            LogicalDbBackups = [new LogicalDbBackupConfig("", "/var/backups/db-prod", [""])],
            PveNodes = [new PveNodeConfig("", "")],
        };

        var errors = config.Validate();

        Assert.Contains("dockerHosts[0].alias is empty.", errors);
        Assert.Contains("logicalDbBackups[0].host is empty.", errors);
        Assert.Contains("pveNodes[0].alias is empty.", errors);
        Assert.Contains("pveNodes[0].node is empty.", errors);
    }

    [Fact]
    public void SettingsThatWouldCheckNothing_AreErrors()
    {
        var errors = (Minimal() with
        {
            DockerHosts = [new DockerHostConfig("docker1")],
            LogicalDbBackups =
            [
                new LogicalDbBackupConfig("nas", "/dumps", ["DOCKER1", "nas"]), // any case is the same host
                new LogicalDbBackupConfig("nas", "/dumps", []),
            ],
            DashboardDrift = new DashboardDriftCliConfig("k3s1", []),
        }).Validate();

        Assert.Equal(3, errors.Count);
        Assert.StartsWith("logicalDbBackups[0].coversHosts: 'nas' is not an alias in dockerHosts", errors[0]);
        Assert.StartsWith("logicalDbBackups[1].coversHosts is empty", errors[1]);
        Assert.StartsWith("dashboardDrift.dashboardHostAliases is empty", errors[2]);
    }

    [Fact]
    public void NamesThatWouldHideOneBackupBehindAnother_AreErrors()
    {
        var errors = (Minimal() with
        {
            FileBackups =
            [
                new FileBackupSource("volumes", "dir", "lab1", Path: "/backups"),
                new FileBackupSource("volumes", "dir", "lab2", Path: "/backups"),
                new FileBackupSource("Volumes", "dir", "lab3", Path: "/backups"), // reads the same in a report
            ],
            ZfsReplications = [new("tank", "lab1", "tank/a"), new("tank", "lab2", "tank/a")],
            OffsiteJobs = [new("offsite", "lab1", "/var/log/a.log"), new("offsite", "lab2", "/var/log/a.log")],
        }).Validate();

        Assert.Equal(
            [
                "fileBackups[1].name 'volumes' is used twice: a dead backup could hide behind the other one.",
                "fileBackups[2].name 'Volumes' is used twice: a dead backup could hide behind the other one.",
                "zfsReplications[1].name 'tank' is used twice: a dead backup could hide behind the other one.",
                "offsiteJobs[1].name 'offsite' is used twice: a dead backup could hide behind the other one.",
            ], errors);
    }

    [Theory]
    [InlineData("/mnt/tank/private")]
    [InlineData("tank/private/")]
    [InlineData("tank//private")]
    [InlineData(" tank/private")]
    [InlineData("")]
    public void AnExclusionThatCanNeverMatch_IsAnError(string dataset)
    {
        var error = Assert.Single((Minimal() with { TrueNas = new TrueNasCliConfig("nas", ["tank/ok", dataset]) }).Validate());

        Assert.StartsWith("trueNas.excludeDatasets[1] must be a dataset as TrueNAS shows it", error);
    }

    [Fact]
    public void SnapshotAge_NegativeIsAnError_AndTheOldZeroStillLoads()
    {
        Assert.Contains("pbsMaxSnapshotAgeHours must be positive.", (Minimal() with { PbsMaxSnapshotAgeHours = -1 }).Validate());
        // 0.1.16 and older wrote 0 when the reporting menu rewrote a config without the setting.
        Assert.Empty((Minimal() with { PbsMaxSnapshotAgeHours = 0 }).Validate());
    }

    [Fact]
    public void FileBackupKindRequirementsAreChecked()
    {
        var config = Minimal() with
        {
            FileBackups =
            [
                new FileBackupSource("r", "restic", "lab98"),          // missing repo+passwordFile
                new FileBackupSource("b", "borg", "lab55"),            // missing repo+passwordFile
                new FileBackupSource("d", "dir", "lab118"),            // missing path
                new FileBackupSource("h", "haos", "lab99"),            // missing vmid
                new FileBackupSource("s", "snapper", "lab55"),         // missing snapperConfig
                new FileBackupSource("x", "carrier-pigeon", "lab99"),  // unknown kind
            ],
        };

        var errors = config.Validate();

        Assert.Equal(6, errors.Count);
        Assert.Contains(errors, e => e.Contains("snapperConfig"));
        Assert.Contains(errors, e => e.Contains("restic"));
        Assert.Contains(errors, e => e.Contains("borg"));
        Assert.Contains(errors, e => e.Contains("needs path"));
        Assert.Contains(errors, e => e.Contains("needs vmid"));
        Assert.Contains(errors, e => e.Contains("carrier-pigeon"));
    }

    [Fact]
    public void ValidRealShapedConfigPasses()
    {
        var config = Minimal() with
        {
            DockerHosts = [new DockerHostConfig("root@192.168.1.10")],
            LogicalDbBackups = [new LogicalDbBackupConfig("root@192.168.1.10", "/var/backups/db-prod", ["root@192.168.1.10"])],
            PveNodes = [new PveNodeConfig("root@192.168.1.5", "pve", ["pbs-store"])],
            FileBackups = [new FileBackupSource("repo", "restic", "root@192.168.1.10", Repo: "/mnt/r", PasswordFile: "/root/.p")],
        };

        Assert.Empty(config.Validate());
    }

    [Fact]
    public void ObjectStorageValidationCoversCredentialsBucketAndBounds()
    {
        var config = Minimal() with
        {
            ObjectStorageBuckets =
            [
                new("", "not-a-url", "Bad_Bucket", Region: "", CheckObjectLock: false,
                    ObjectLockRequired: true, MinRetentionDays: 0,
                    CheckNewestObject: true, MaxNewestObjectAgeHours: 0,
                    MaxListKeys: 0, MaxListRequests: 0),
                new("offsite", "https://user:secret@s3.example.com", "valid-bucket", Region: "us-east-1"),
                new("path", "https://s3.example.com/bucket", "valid-bucket", Region: "us-east-1"),
            ],
        };

        var errors = config.Validate();

        Assert.Contains(errors, e => e.Contains("objectStorageBuckets[0].name is empty"));
        Assert.Contains(errors, e => e.Contains("objectStorageBuckets[0].bucket"));
        Assert.Contains(errors, e => e.Contains("objectStorageBuckets[0].endpoint"));
        Assert.Contains(errors, e => e.Contains("objectStorageBuckets[0].region is empty"));
        Assert.Contains(errors, e => e.Contains("objectStorageBuckets[0] needs accessKey"));
        Assert.Contains(errors, e => e.Contains("objectStorageBuckets[0] needs secretKey"));
        Assert.Contains(errors, e => e.Contains("objectStorageBuckets[0].objectLockRequired"));
        Assert.Contains(errors, e => e.Contains("objectStorageBuckets[0].minRetentionDays requires checkObjectLock"));
        Assert.Contains(errors, e => e.Contains("objectStorageBuckets[0].minRetentionDays must be positive"));
        Assert.Contains(errors, e => e.Contains("objectStorageBuckets[0].maxNewestObjectAgeHours"));
        Assert.Contains(errors, e => e.Contains("objectStorageBuckets[0].maxListKeys"));
        Assert.Contains(errors, e => e.Contains("objectStorageBuckets[0].maxListRequests"));
        Assert.Contains(errors, e => e.Contains("objectStorageBuckets[1].endpoint must not contain credentials"));
        Assert.Contains(errors, e => e.Contains("objectStorageBuckets[2].endpoint must be an origin URL"));
    }

    [Fact]
    public void ValidObjectStorageConfigPasses()
    {
        var config = Minimal() with
        {
            ObjectStorageBuckets = [new(
                "offsite", "https://s3.example.com", "valid-bucket", Prefix: "backup/",
                AccessKeyFile: "s3-access", SecretKeyFile: "s3-secret",
                CheckObjectLock: true, MinRetentionDays: 30,
                CheckNewestObject: true, MaxNewestObjectAgeHours: 26)],
        };

        Assert.Empty(config.Validate());
    }

    [Fact]
    public void PlexValidationNamesTheBrokenField()
    {
        var errors = (Minimal() with
        {
            Plex = new PlexConfig(" ", "var/lib/plex", BackupDir: "", MaxBackupAgeDays: 0),
        }).Validate();

        Assert.Contains("plex.alias is empty.", errors);
        Assert.Contains("plex.dataDir must be an absolute path.", errors);
        // "" is a half-edit, not a request for the default: say so instead of falling back.
        Assert.Contains("plex.backupDir is empty.", errors);
        Assert.Contains("plex.maxBackupAgeDays must be positive.", errors);
        Assert.Contains("plex.dataDir is empty.", (Minimal() with { Plex = new PlexConfig("plex", "") }).Validate());
    }

    [Fact]
    public void PlexJson_AliasAloneTakesThePackageDefaults()
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, """{ "plex": { "alias": "myplexhost", "backupDir": null } }""");

            var config = RestoreGuardConfig.Load(path);

            Assert.Empty(config.Validate());
            Assert.Equal(new PlexConfig("myplexhost", PlexConfig.DefaultDataDir, null, 3.5, true), config.Plex);
        }
        finally
        {
            File.Delete(path);
        }
    }

    [Fact]
    public void ObjectStorageOnlyJson_NormalizesOmittedDockerHosts()
    {
        var path = Path.GetTempFileName();
        try
        {
            File.WriteAllText(path, """
                { "objectStorageBuckets": [{
                  "name": "offsite", "endpoint": "https://s3.example.com", "bucket": "valid-bucket",
                  "accessKeyFile": "s3-access", "secretKeyFile": "s3-secret"
                }] }
                """);

            Assert.Empty(RestoreGuardConfig.Load(path).Validate());
        }
        finally
        {
            File.Delete(path);
        }
    }
}
