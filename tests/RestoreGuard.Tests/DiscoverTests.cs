using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using RestoreGuard.Cli;
using RestoreGuard.Core.Model;
using RestoreGuard.Providers;
using RestoreGuard.Providers.Discovery;
using RestoreGuard.Providers.Docker;
using RestoreGuard.Providers.Pve;

namespace RestoreGuard.Tests;

/// <summary>A small lab, as the discover scripts print it ('|' stands for a tab): a Docker
/// host in a Proxmox container, its hypervisor, and a NAS with a dataset called "diary"
/// that the owner put off limits.</summary>
internal sealed class SmallLab : ISshProvider
{
    private readonly long _night = DateTimeOffset.UtcNow.AddHours(-9).ToUnixTimeSeconds();
    private readonly long _longAgo = DateTimeOffset.UtcNow.AddDays(-200).ToUnixTimeSeconds();

    public List<(string Host, string Command)> Calls { get; } = [];
    public HashSet<string> Down { get; } = [];

    public Task<SshResult> RunAsync(string hostAlias, string command, CancellationToken ct = default)
    {
        lock (Calls)
            Calls.Add((hostAlias, command));
        var machine = hostAlias[(hostAlias.LastIndexOf('@') + 1)..];
        return Task.FromResult(Down.Contains(machine)
            ? new SshResult(255, "", "Warning: added to the list of known hosts.\nroot@x: Permission denied (publickey).\n")
            : new SshResult(0, Answer(machine, command).Replace('|', '\t'), ""));
    }

    private string Answer(string machine, string command)
    {
        bool Runs(string script) => command.StartsWith(Scripts.Command(script), StringComparison.Ordinal);
        return (machine, Runs(Scripts.Basics) ? "basics" : Runs(Scripts.Folders) ? "folders" : Runs(Scripts.Local) ? "local"
                : Runs(Scripts.Zfs) ? "zfs" : Runs(Scripts.Proxmox) ? "proxmox" : Runs(Scripts.Guests) ? "guests"
                : Runs(Scripts.TrueNas) ? "truenas" : Runs(Scripts.TrueNasShares) ? "shares"
                : command == DockerProvider.InspectCommand("docker") ? "docker"
                : Runs(Scripts.Kubernetes("pct exec 140 -- /usr/local/bin/k3s kubectl")) ? "k8s" : command) switch
        {
            ("docker1", "basics") => """
                Welcome to docker1!
                name|docker1
                os|Debian GNU/Linux 12 (bookworm)
                address|10.0.0.11
                uid|0
                container
                docker|docker
                mount|ext4|/dev/mapper/root|/
                mount|ext4|/dev/sdb1|/srv/my\040files
                mount|tmpfs|tmpfs|/run
                mount|nfs4|nas:/mnt/tank/media|/media
                mount|nfs4|nas:/mnt/tank|/tank
                mount|cifs|//nas/Diary|/family
                """,
            ("docker1", "docker") => """
                {"Name":"/app-db","State":{"Status":"running"},"Config":{"Image":"postgres:16","Labels":null},"Mounts":[]}
                {"Name":"/metrics","State":{"Status":"running"},"Config":{"Image":"influxdb:2","Labels":{}},"Mounts":[]}
                """,
            ("docker1", "folders") => $"""
                files|/var/backups/db|ext4|14|{_night}|0|app-db_20260102.sql.gz|app-db
                files|/var/backups/photos|ext4|3|{_night}|0|photos.tar.gz|
                files|/media/old-backup|nfs4|1|{_longAgo}|0|x.zip|
                files|/tank/diary/backup|nfs4|1|{_night}|0|x.zip|
                restic|/srv/restic|ext4|0123456789abcdef
                sqlite|/var/backups/vault|ext4|2
                other|/family/2019/backup
                """,
            ("docker1", "local") => """
                job|/etc/cron.d/backup|0 2 * * *|restic|/usr/local/bin/backup.sh
                snapper|root
                kopia
                disk|NAME="sda" TYPE="disk" TRAN="sata" MODEL="Some SSD" SIZE="1T"
                """,

            ("pve1", "basics") => """
                name|pve1
                os|Debian GNU/Linux 13 (trixie)
                uid|0
                tool|pvesh
                tool|zfs
                tool|smartctl
                mount|zfs|rpool/ROOT/pve-1|/
                """,
            ("pve1", "proxmox") => """
                node|pve1
                guests|[{"type":"lxc","vmid":101,"name":"docker1","node":"pve1","status":"running"},{"type":"lxc","vmid":110,"name":"pbs","node":"pve1","status":"running"},{"type":"qemu","vmid":120,"name":"haos","node":"pve1","status":"running"},{"type":"lxc","vmid":140,"name":"k3s","node":"pve1","status":"running"},{"type":"qemu","vmid":150,"name":"mystery","node":"pve1","status":"running"},{"type":"qemu","vmid":160,"name":"old","node":"pve1","status":"stopped"}]
                storages|[{"storage":"local","type":"dir","content":"iso,backup","enabled":1,"shared":0},{"storage":"pbs","type":"pbs","content":"backup","enabled":1,"shared":1},{"storage":"fast","type":"zfspool","content":"images","enabled":1,"shared":0}]
                jobs|[{"schedule":"02:00","storage":"pbs","all":1,"exclude":"150","enabled":1},{"schedule":"04:00","storage":"local","vmid":"150","enabled":0}]
                from|pbs|10.0.0.5 main
                from|local|
                """,
            ("pve1", "guests") => """
                guest|101|1|address 10.0.0.11 runs docker
                guest|110|1|address 10.0.0.5 datastore main laptop,
                guest|120|1|os haos address 10.0.0.20
                guest|140|1|address 10.0.0.40 k3s /usr/local/bin/k3s
                guest|150|0|
                """.Replace(' ', '\u001f').Replace("address\u001f", "address ").Replace("runs\u001f", "runs ").Replace("os\u001fhaos", "os haos")
                    .Replace("datastore\u001fmain\u001f", "datastore main ").Replace("k3s\u001f/", "k3s /"),
            ("pve1", "k8s") => """
                Namespace||kube-system|uid-1||||
                Node||k3s|uid-2||||
                PersistentVolumeClaim|shop|data|uid-3|Bound|10Gi||
                CronJob|shop|db-backup|uid-4|||0 3 * * *|postgres:16
                velero|velero
                homepage
                """,
            ("pve1", "folders") => $"files|/var/lib/vz/dump|zfs|9|{_night}|0|vzdump-lxc-101-2026_01_02-02_00_00.tar.zst|\n",
            ("pve1", "local") => """
                rclone|cloud:
                log|/var/log/offsite.log
                disk|NAME="sda" TYPE="disk" TRAN="sata" MODEL="Some SSD" SIZE="1T"
                disk|NAME="sdb" TYPE="disk" TRAN="sata" MODEL="QEMU HARDDISK" SIZE="1T"
                """,
            ("pve1", "zfs") => $"""
                dataset|fast/data|5000000|filesystem|/fast/data
                dataset|fast/vm-150-disk-0|5000000|volume|-
                dataset|fast|100|filesystem|/fast
                snapshots|fast/data|30|{_night}
                """,

            ("nas", "basics") => """
                name|nas
                uid|950
                tool|midclt
                mount|zfs|tank/diary|/mnt/tank/diary
                """,
            ("nas", "truenas") => """
                datasets|[{"id":"tank"},{"id":"tank/media"},{"id":"tank/scratch"},{"id":"tank/diary"},{"id":"tank/diary/2026"},{"id":"tank/copies/pc"}]
                snapshots|[{"dataset":"tank/media","recursive":true,"exclude":[],"enabled":true},{"dataset":"tank/scratch","recursive":true,"exclude":[],"enabled":false}]
                cloudsync|[{"description":"media","path":"/mnt/tank/media","direction":"PUSH","enabled":false},{"description":"family","path":"/mnt/tank/diary","direction":"PUSH","enabled":true},{"description":"old","path":"/mnt/tank/old","direction":"PULL","enabled":false}]
                replication|[{"name":"from pc","source_datasets":["pc"],"target_dataset":"tank/copies","direction":"PULL","transport":"SSH","enabled":true}]
                rsync|[]
                cron|[{"description":"copy tank/diary to usb","enabled":true},{"description":"","enabled":true}]
                """,
            ("nas", "shares") => """[{"name":"media","path":"/mnt/tank/media"},{"name":"Diary","path":"/mnt/tank/diary"}]""",

            _ => throw new InvalidOperationException($"{machine} got a command this lab does not know: {command}"),
        };
    }
}

[Collection("reports-env")] // captures the console
public class DiscoverTests : IDisposable
{
    private const string OnlyExclusions = """{ "trueNas": { "alias": "nas", "excludeDatasets": ["tank/diary"] } }""";

    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("rg-discover-test");

    public void Dispose() => _dir.Delete(recursive: true);

    private async Task<(int Exit, string StdOut, string StdErr)> RunAsync(SmallLab lab, string? config, bool json, params string[] hosts)
    {
        var path = Path.Combine(_dir.FullName, "restoreguard.json");
        if (config is not null)
            File.WriteAllText(path, config);
        return await AuditRunnerTests.CaptureAsync(() => Discover.RunAsync(new ParsedArgs("discover", path, json, Hosts: hosts), lab));
    }

    private static IEnumerable<string> Items(JsonNode report, string? covered = null) => report["items"]!.AsArray()
        .Where(i => covered is null || (string)i!["covered"]! == covered)
        .Select(i => $"{i!["host"]} {i["kind"]} {i["name"]}{(i["suggest"] is null ? "" : " +")}");

    private static string Detail(JsonNode report, string kind, string name) =>
        (string)report["items"]!.AsArray().Single(i => (string)i!["kind"]! == kind && (string)i["name"]! == name)!["detail"]!;

    [Fact]
    public async Task FirstRun_SuggestsEntries_ThatThenCoverWhatWasFound()
    {
        var lab = new SmallLab();
        var (exit, stdout, stderr) = await RunAsync(lab, OnlyExclusions, json: true, "root@docker1", "pve1", "nas");
        Assert.Equal(0, exit);
        Assert.Contains("Looking at 3 machine(s)", stderr);
        var report = JsonNode.Parse(stdout)!;
        Assert.Equal(
            ["schemaVersion", "generatedAt", "ok", "configErrors", "hosts", "items", "excluded"], report.AsObject().Select(p => p.Key));

        // '+' marks an item with a suggested entry.
        Assert.Equal(
            [
                "root@docker1 docker-host docker1 +",
                "root@docker1 database app-db",
                "root@docker1 database metrics",
                "root@docker1 dump-folder /var/backups/db +",
                "root@docker1 archive-folder /var/backups/photos +",
                "root@docker1 archive-folder /media/old-backup",
                "root@docker1 sqlite-folder /var/backups/vault +",
                "root@docker1 restic-repository /srv/restic",
                "root@docker1 kopia-repository docker1 +",
                "root@docker1 snapper-config root +",
                "pve1 pve-node pve1 +",
                "pve1 backup-storage pbs",
                "pve1 vzdump-job 02:00 to pbs",
                "pve1 guest 101 docker1",
                "pve1 guest 110 pbs",
                "pve1 guest 120 haos",
                "pve1 guest 140 k3s",
                "pve1 guest 150 mystery",
                "pve1 pbs-datastore main +",
                "pve1 host-backup laptop",
                "pve1 home-assistant VM 120 +",
                "pve1 dataset fast/data +",
                "pve1 offsite-log /var/log/offsite.log +",
                "pve1 disks pve1 +",
                "nas dataset tank",
                "nas dataset tank/scratch",
                "nas replication-task from pc",
                "pve1 kubernetes-cluster k3s +",
                "pve1 volume-claim shop/data",
                "pve1 homepage homepage",
            ],
            Items(report, "no"));
        Assert.Equal(
            [
                "root@docker1 scheduled-job /etc/cron.d/backup",
                "pve1 backup-storage local",
                "pve1 guest 160 old",
                "pve1 rclone-remote cloud:",
                "nas scheduled-job a cron job without a description",
                "pve1 scheduled-job shop/db-backup",
                "pve1 machine mystery",
            ],
            Items(report, "unknown"));
        Assert.Equal(
            ["nas truenas nas", "nas dataset tank/media", "nas dataset tank/copies/pc", "nas cloud-sync-task media"], Items(report, "yes"));

        // Put every suggestion into the config: each of those things must be covered then.
        var config = JsonNode.Parse(OnlyExclusions)!.AsObject();
        foreach (var item in report["items"]!.AsArray().Where(i => i!["suggest"] is not null))
        {
            var (section, entry) = ((string)item!["section"]!, item["suggest"]!.DeepClone());
            if (section is "pbsMaintenance")
                config[section] = entry;
            else
                (config[section] ??= new JsonArray()).AsArray().Add(entry);
        }
        var second = JsonNode.Parse((await RunAsync(lab, config.ToJsonString(), json: true)).StdOut)!;
        Assert.Empty(second["configErrors"]!.AsArray());
        Assert.Equal(
            [
                "root@docker1 database metrics", // no check exists
                "root@docker1 archive-folder /media/old-backup", // too old: the owner has to say
                "root@docker1 restic-repository /srv/restic", // needs a password file
                "nas dataset tank",
                "nas dataset tank/scratch",
                "nas replication-task from pc",
                "pve1 homepage homepage", // no machine where kubectl works directly
            ],
            Items(second, "no"));
        Assert.DoesNotContain(Items(second), i => i.EndsWith('+'));
    }

    [Fact]
    public async Task ExcludedDataset_IsNeitherSearchedNorNamed()
    {
        foreach (var json in new[] { true, false })
        {
            var lab = new SmallLab();
            var (_, stdout, stderr) = await RunAsync(lab, OnlyExclusions, json, "docker1", "pve1", "nas");
            Assert.DoesNotMatch("(?i)diary|/family", stdout + stderr);
            Assert.Contains(json ? "\"excluded\": 3" : "3 item(s) left out", stdout);

            // The share itself and the mount of its parent stay unsearched. Other mounts are searched.
            var search = Assert.Single(lab.Calls, c => c.Host == "docker1" && c.Command.StartsWith(Scripts.Command(Scripts.Folders)));
            Assert.EndsWith(" '/\n/srv/my files' '/media'", search.Command);
            Assert.DoesNotContain(lab.Calls, c => c.Host == "nas" && c.Command.StartsWith(Scripts.Command(Scripts.Folders)));
        }
    }

    [Fact]
    public async Task ConsoleOutput_SaysWhatIsMissing_AndHowToAddIt()
    {
        var (exit, stdout, _) = await RunAsync(new SmallLab(), OnlyExclusions, json: false, "docker1", "pve1", "nas");
        Assert.Equal(0, exit);
        Assert.Contains("docker1 (docker1, Debian GNU/Linux 12 (bookworm))", stdout);
        Assert.Contains("NOT COVERED", stdout);
        Assert.Contains("pve1  5 guest: 101 docker1, 110 pbs, 120 haos, 140 k3s, 150 mystery. The entry for its node covers it.", stdout);
        Assert.Contains("CAN'T TELL", stdout);
        Assert.Contains("Covered: 1 truenas, 2 dataset, 1 cloud-sync-task.", stdout);

        // One block to copy, which is valid as it stands.
        var additions = stdout[(stdout.IndexOf("restoreguard doctor", StringComparison.Ordinal))..];
        Assert.Empty(JsonSerializer.Deserialize<RestoreGuardConfig>(additions[additions.IndexOf('{')..], InteractiveMode.WizardJson)!.Validate());
    }

    [Fact]
    public async Task MachineThatCannotBeReached_IsAProblem_AndTheOthersAreStillListed()
    {
        var lab = new SmallLab { Down = { "pve1" } };
        var (exit, stdout, stderr) = await RunAsync(lab, null, json: true, "docker1", "pve1");
        Assert.Equal(1, exit);
        Assert.Contains("pve1: failed", stderr);
        var report = JsonNode.Parse(stdout)!;
        Assert.False((bool)report["ok"]!);
        Assert.Equal(["cannot look at it: root@x: Permission denied (publickey)."], report["hosts"]![1]!["problems"]!.AsArray().Select(p => (string)p!));
        Assert.Contains("docker1 docker-host docker1 +", Items(report, "no"));
    }

    [Fact]
    public async Task OneMachineUnderSeveralNames_IsLookedAtOnce_AsRootWhenItCan()
    {
        const string config = """{ "dockerHosts": [{ "alias": "me@docker1" }], "smartHosts": ["root@docker1"] }""";
        var lab = new SmallLab();
        var report = JsonNode.Parse((await RunAsync(lab, config, json: true)).StdOut)!;
        Assert.Equal("root@docker1", (string)Assert.Single(report["hosts"]!.AsArray())!["host"]!);
        Assert.All(lab.Calls, c => Assert.Equal("root@docker1", c.Host));
        Assert.Contains("root@docker1 docker-host docker1", Items(report, "yes"));
        // Entries refer to a Docker host by the alias the config has for it.
        var dumps = report["items"]!.AsArray().Single(i => (string)i!["kind"]! == "dump-folder")!["suggest"]!;
        Assert.Equal("me@docker1", (string)Assert.Single(dumps["coversHosts"]!.AsArray())!);
    }

    [Theory]
    [InlineData("{ \"dockerHost\": [] }", "dockerHost")] // a typo in the config
    [InlineData("{}", "No machine to look at")]
    public async Task UnusableConfig_OrNothingToLookAt_Exits2(string config, string message)
    {
        var lab = new SmallLab();
        var (exit, stdout, _) = await RunAsync(lab, config, json: true);
        Assert.Equal(2, exit);
        Assert.Contains(message, (string)Assert.Single(JsonNode.Parse(stdout)!["configErrors"]!.AsArray())!);
        Assert.Empty(lab.Calls);
        Assert.Contains(message, (await RunAsync(lab, config, json: false)).StdErr);
    }

    [Fact]
    public async Task ConfigThatWasNamed_MustExist()
    {
        var args = new ParsedArgs("discover", Path.Combine(_dir.FullName, "typo.json"), Json: true, Hosts: ["docker1"], ConfigGiven: true);
        var (exit, stdout, _) = await AuditRunnerTests.CaptureAsync(() => Discover.RunAsync(args, new SmallLab()));
        Assert.Equal(2, exit);
        Assert.Contains("typo.json", (string)Assert.Single(JsonNode.Parse(stdout)!["configErrors"]!.AsArray())!);
    }

    [Fact]
    public void Arguments_AreHostsInAnyPlace()
    {
        var parsed = CliArgs.Parse(["discover", "root@10.0.0.1", "--json", "nas", "-c", "lab.json"]);
        Assert.Null(parsed.Error);
        Assert.Equal(("discover", "lab.json", true, true), (parsed.Command, parsed.ConfigPath, parsed.Json, parsed.ConfigGiven));
        Assert.Equal(["root@10.0.0.1", "nas"], parsed.Hosts);

        Assert.False(CliArgs.Parse(["discover"]).ConfigGiven);
        Assert.Contains("-x", CliArgs.Parse(["discover", "-x"]).Error);
        Assert.Contains("nas", CliArgs.Parse(["audit", "nas"]).Error);
    }

    [Fact]
    public void TextFromAMachine_CannotSteerTheTerminal_OrShowAPassword() =>
        Assert.Equal("a[2Jb rest:https://me:<password hidden, see the config>@host/", Discover.Safe("a\u001b[2J\u202eb rest:https://me:secret@host/"));
}

/// <summary>The comparison itself, on facts made by hand.</summary>
public class DiscoverCoverageTests
{
    private static readonly DateTimeOffset Now = new(2026, 1, 2, 12, 0, 0, TimeSpan.Zero);

    private static DiscoverCoverage Compare(RestoreGuardConfig config, params HostFacts[] hosts) => new DiscoverCoverage(
        config, config.SshDestinations().Concat(hosts.Select(h => h.Host)).Distinct().ToDictionary(h => h), hosts, Exclusions.None, Now).Compare();

    private static HostFacts Host(string name) => new(name, name) { Reached = true, Docker = "docker" };

    private static InspectedContainer Postgres(string name, string status = "running") =>
        new(name, status, "postgres:16", new Dictionary<string, string>(), []);

    private static BackupFolder Dumps(string path, string fileSystem, params string[] databases) =>
        new(path, fileSystem, 7, Now.AddHours(-10), $"{path.GetHashCode()}_20260102.sql.gz", false, databases);

    private static ProxmoxFacts Node(string node, IEnumerable<PveGuest> guests, params BackupStorage[] storages) =>
        new(node, [.. guests], storages, [new("02:00", storages[0].Name, new HashSet<int> { 101 })]);

    private static PveGuest Guest(int id, string node, string status = "running") => new(id, $"guest{id}", node, ServiceKind.Lxc, status);

    [Fact]
    public void SameNamedDatabases_AreNotMixedUp()
    {
        var host1 = Host("host1");
        host1.Containers = [Postgres("app-db")];
        host1.Folders.Add(Dumps("/backups/db", "ext4", "app-db"));
        var host2 = Host("host2");
        host2.Containers = [Postgres("app-db")];

        var found = Compare(new(), host1, host2);
        var folder = Assert.Single(found.Items, i => i.Kind == "dump-folder");
        Assert.Equal("""["host1"]""", folder.Suggest!["coversHosts"]!.ToJsonString());
        Assert.DoesNotContain("No dump", Assert.Single(found.Items, i => i is { Kind: "database", Host: "host1" }).Detail);
        Assert.Contains("No dump named after it was found.", Assert.Single(found.Items, i => i is { Kind: "database", Host: "host2" }).Detail);
    }

    [Fact]
    public void DumpsOnAShareThatBothMachinesMount_AreNotGuessedAt()
    {
        HostFacts[] hosts = [Host("host1"), Host("host2")];
        foreach (var host in hosts)
        {
            host.Containers = [Postgres("app-db")];
            host.Folders.Add(Dumps("/nas/backups", "nfs4", "app-db"));
        }
        var folder = Assert.Single(Compare(new(), hosts).Items, i => i.Kind.EndsWith("-folder"));
        Assert.Equal("archive-folder", folder.Kind);
        Assert.Contains("Several machines run app-db: ask the owner which one is dumped here.", folder.Detail);
    }

    [Fact]
    public void DatabaseTheAuditSkips_IsNotCalledCovered()
    {
        var host = Host("host1");
        host.Containers = [Postgres("app-prod"), Postgres("app-staging"), Postgres("other"), Postgres("gone-prod", "exited")];
        string Covered(bool requireProdNaming)
        {
            var config = new RestoreGuardConfig(DockerHosts: [new("host1")],
                LogicalDbBackups: [new("host1", "/backups/db", ["host1"], RequireProdNaming: requireProdNaming)]);
            return string.Join(' ', Compare(config, host).Items.Where(i => i.Kind == "database").Select(i => i.Covered));
        }
        Assert.Equal("yes no yes unknown", Covered(requireProdNaming: true));
        Assert.Equal("yes yes yes unknown", Covered(requireProdNaming: false));
        Assert.Equal("no no no unknown", string.Join(' ', Compare(new(), host).Items.Where(i => i.Kind == "database").Select(i => i.Covered)));
    }

    [Fact]
    public void SuggestedDumpJob_LeavesNothingOutByName()
    {
        var host = Host("host1");
        host.Containers = [Postgres("app-prod"), Postgres("app-staging")];
        host.Folders.Add(Dumps("/backups/db", "ext4", "app-prod"));
        var folder = Assert.Single(Compare(new(), host).Items, i => i.Kind == "dump-folder");
        Assert.False((bool)folder.Suggest!["requireProdNaming"]!);
        Assert.Contains("only if the owner says", folder.Detail);
    }

    [Theory]
    [InlineData("10.0.0.5 main", "10.0.0.5 main", 0)] // one backup server for both nodes: one entry reads it
    [InlineData("10.0.0.5 main", "10.0.0.6 main", 1)] // two servers, both called "pbs"
    [InlineData("10.0.0.5 main", "10.0.0.5 main node2", 1)] // a namespace each
    public void SharedStorage_IsReadByOneNodesEntry(string from1, string from2, int storagesOfNode2)
    {
        var (node1, node2) = (Host("node1"), Host("node2"));
        node1.Proxmox = Node("node1", [Guest(101, "node1")], new BackupStorage("pbs", "pbs", true, from1));
        node2.Proxmox = Node("node2", [Guest(101, "node2")], new BackupStorage("pbs", "pbs", true, from2));
        var found = Compare(new(), node1, node2).Items;
        var entries = found.Where(i => i.Kind == "pve-node").Select(i => i.Suggest!["backupStorages"]!.AsArray().Count);
        Assert.Equal([1, storagesOfNode2], entries);
        Assert.Equal(1 + storagesOfNode2, found.Count(i => i.Kind == "backup-storage"));
        Assert.Equal(2, found.Count(i => i.Kind == "vzdump-job")); // no cluster, so these are two jobs
    }

    [Fact]
    public void ClusterNode_IsCoveredByAnotherNodesEntry()
    {
        PveGuest[] guests = [Guest(101, "node1"), Guest(102, "node2"), Guest(103, "node2", "stopped")];
        var storage = new BackupStorage("pbs", "pbs", true, "10.0.0.5 main");
        var (node1, node2) = (Host("node1"), Host("node2"));
        node1.Proxmox = Node("node1", guests, storage);
        node2.Proxmox = Node("node2", guests, storage);
        var config = new RestoreGuardConfig(PveNodes: [new("node1", "node1", ["pbs"])]);

        var found = Compare(config, node1, node2).Items;
        Assert.All(found.Where(i => i.Name != "103 guest103"), i => Assert.Equal("yes", i.Covered));
        Assert.Equal("unknown", Assert.Single(found, i => i.Name == "103 guest103").Covered); // the audit skips stopped guests
        Assert.Single(found, i => i.Kind == "vzdump-job");

        // Seen alone, node2 knows it is in a cluster but not whose entry covers it.
        Assert.Equal("unknown", Assert.Single(Compare(config, node2).Items, i => i.Kind == "pve-node").Covered);
    }

    [Fact]
    public void WhatAnotherMachineMayCover_IsUnknownUntilThatOneWasSeen()
    {
        var host = Host("host1");
        host.Folders.Add(Dumps("/nas/backups", "nfs4"));
        host.Folders.Add(Dumps("/var/backups", "ext4"));
        var config = new RestoreGuardConfig(FileBackups: [new("copies", "dir", "host2", Path: "/mnt/backups")]);
        Assert.Equal(["/var/backups no", "/nas/backups unknown"], Compare(config, host).Items.Select(i => $"{i.Name} {i.Covered}"));
        Assert.Equal(["/var/backups no", "/nas/backups no"], Compare(config, host, Host("host2")).Items.Select(i => $"{i.Name} {i.Covered}"));
    }

    [Fact]
    public void Names_AreNumberedWhenTaken_AndSingleSectionsHoldOne()
    {
        var host = Host("host1");
        host.Folders.Add(Dumps("/srv/a/backups", "ext4"));
        host.Folders.Add(Dumps("/srv/b/a/backups", "ext4"));
        var found = Compare(new(), host);
        Assert.Equal(["host1-a-backups", "host1-a-backups-2"], found.Items.Select(i => (string)i.Suggest!["name"]!).Order());
        Assert.Equal(2, found.Additions["fileBackups"]!.AsArray().Count);

        HostFacts[] two = [Host("nas1"), Host("nas2")];
        foreach (var nas in two)
            nas.TrueNas = new TrueNasFacts([], []);
        var items = Compare(new(), two).Items;
        Assert.NotNull(items[0].Suggest);
        Assert.Null(items[1].Suggest);
        Assert.EndsWith("it holds only one trueNas.", items[1].Detail);
    }

    [Fact]
    public void ClusterWithoutVelero_GetsAnEntryThatSaysSo()
    {
        var host = Host("host1");
        host.Clusters.Add(new ClusterFacts("kubectl", "uid", ["node1"], [new("shop/data", "10Gi")], null, Homepage: true, []));
        // An entry the config would refuse is not suggested, and the reason is said.
        Assert.Contains("no container would be checked", Assert.Single(Compare(new(), host).Items, i => i is { Kind: "homepage", Suggest: null }).Detail);

        host.Containers = [Postgres("app-db")];
        var found = Compare(new(), host);
        var entry = Assert.Single(found.Items, i => i.Kind == "kubernetes-cluster").Suggest!.AsObject();
        Assert.True(entry.ContainsKey("veleroNamespace") && entry["veleroNamespace"] is null); // left out it means "velero"
        Assert.Equal("host1", (string)Assert.Single(found.Items, i => i.Kind == "homepage").Suggest!["k3sMasterAlias"]!);

        var config = new RestoreGuardConfig(KubernetesClusters: [new("c", "host1", "kubectl", VeleroNamespace: null)]);
        Assert.Equal("no", Assert.Single(Compare(config, host).Items, i => i.Kind == "volume-claim").Covered);
    }
}

/// <summary>The scripts themselves.</summary>
public class DiscoverScriptTests : IDisposable
{
    private readonly DirectoryInfo _dir = Directory.CreateTempSubdirectory("rg-script-test");

    public void Dispose() => _dir.Delete(recursive: true);

    private static IEnumerable<string> All() => typeof(Scripts).GetFields()
        .Select(f => (string)f.GetRawConstantValue()!).Append(Scripts.Kubernetes("kubectl"));

    /// <summary>Tools that can also change something are held to a list of what they may do here.</summary>
    [Fact]
    public void Scripts_OnlyRead()
    {
        HashSet<string> allowed =
        [
            "pvesh get", "zfs list", "midclt call", "pct list", "pct exec", "qm list", "qm guest", "rclone listremotes",
            "kubectl config", "kubectl --kubeconfig=/etc/kubernetes/admin.conf\"", "kubectl \"$@\"", "k get", "k -n",
            "systemctl list-timers", "systemctl show", "systemctl is-active",
        ];
        Assert.Equal(9, All().Count());
        Assert.All(All(), script =>
        {
            // No '>' but to throw output away. Not even in a comparison, so that this stays easy to check.
            Assert.DoesNotMatch(@">(?!/dev/null|&1)", script);
            Assert.DoesNotMatch(@"(^|[\s;|&(])(rm|mv|cp|dd|ln|tee|touch|mkdir|rmdir|chmod|chown|truncate|install|kill|pkill|curl|wget|nc|eval|sudo|reboot|mount|umount|sed\s+-i)\s", script);
            Assert.DoesNotMatch(@"-(exec|execdir|delete|fprint\w*|ok)\s|system\(|\bgetline\b", script); // find's and awk's ways out
            var commands = Regex.Replace(script, @"(?m)^\s*(words=|for x in ).*$", ""); // lists of names
            Assert.All(Regex.Matches(commands, @"(?<![\w./-])(pvesh|zfs|midclt|pct|qm|rclone|kubectl|k|systemctl) [\w""$-][^\s;]*"), m => Assert.Contains(m.Value, allowed));
            Assert.All(Regex.Matches(script, @"(?<=\bask \w+ |midclt call )[a-z][a-z.]+"), m => Assert.EndsWith(".query", m.Value));
        });
    }

    private static async Task<SshResult> InShell(string command)
    {
        using var process = Process.Start(new ProcessStartInfo("sh", ["-c", command]) { RedirectStandardOutput = true, RedirectStandardError = true })!;
        var (stdout, stderr) = (process.StandardOutput.ReadToEndAsync(), process.StandardError.ReadToEndAsync());
        await process.WaitForExitAsync();
        return new SshResult(process.ExitCode, await stdout, await stderr);
    }

    private sealed class SearchHere(string root) : ISshProvider
    {
        public async Task<SshResult> RunAsync(string hostAlias, string command, CancellationToken ct = default) =>
            command == Scripts.Command(Scripts.Basics) ? new(0, "name\there\n", "")
            : command.StartsWith(Scripts.Command(Scripts.Folders), StringComparison.Ordinal) ? await InShell(Scripts.Command(Scripts.Folders, root, ""))
            : new(0, "", "");
    }

    private void File(string path, string content = "x")
    {
        var full = Path.Combine(_dir.FullName, path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        System.IO.File.WriteAllText(full, content);
    }

    [Fact]
    public async Task FolderSearch_InARealShell()
    {
        if (!OperatingSystem.IsLinux())
            return;
        File("app/backups/db/app-db_20260101.sql.gz");
        File("app/backups/db/app-db_20260102.sql.gz");
        File("app/backups/db/it's_20260102.sql.gz");
        File("My Dumps/2026-01-01/data.tar.gz");
        File("My Dumps/2026-01-02/data.tar.gz");
        File("restic/config");
        File("restic/keys/0123456789abcdef0123");
        File("restic/snapshots/a");
        File("borg/config", $"[repository]\nversion = 1\nid = {new string('a', 64)}\n");
        File("sqlite-backup/app.db");
        File("old-backup/readme.txt");
        File("web/node_modules/backup/a.zip"); // not the owner's
        File(".cache/backup/a.zip");
        File("vm-100-disk-0/backup/a.zip"); // a guest's disk

        var root = _dir.FullName;
        var facts = await new DiscoveryProvider(new SearchHere(root)).LookAsync("here", "here", null, [], Exclusions.None);
        Assert.Empty(facts.Problems);
        Assert.Empty(facts.Notes);
        Assert.Equal(
            [$"{root}/My Dumps 2 dated ", $"{root}/app/backups/db 3  app-db,it's"],
            facts.Folders.Select(f => $"{f.Path} {f.Files} {(f.Dated ? "dated" : "")} {string.Join(',', f.Databases.Order())}").Order(StringComparer.Ordinal));
        Assert.All(facts.Folders, f => Assert.InRange(f.Newest, DateTimeOffset.UtcNow.AddMinutes(-5), DateTimeOffset.UtcNow));
        Assert.Equal([$"borg {root}/borg aaaaaaaaaaaaaaaa", $"restic {root}/restic 0123456789abcdef"],
            facts.Repositories.Select(r => $"{r.Kind} {r.Path} {r.Id}").Order());
        Assert.Equal([$"{root}/sqlite-backup"], facts.SqliteFolders.Select(f => f.Path));
        Assert.Contains($"{root}/old-backup", facts.OtherFolders);
        Assert.DoesNotContain(facts.OtherFolders, f => f.Contains("node_modules") || f.Contains(".cache") || f.Contains("disk-0"));
    }

    [Fact]
    public async Task ScriptsRun_InARealShell()
    {
        if (!OperatingSystem.IsLinux())
            return;
        // -n only parses. The first two can run anywhere.
        foreach (var command in All().Select(s => $"sh -n -c {Shell.Quote(s.ReplaceLineEndings("\n"))}")
                     .Append(Scripts.Command(Scripts.Basics)).Append(Scripts.Command(Scripts.Local)))
        {
            var result = await InShell(command);
            Assert.Equal((0, ""), (result.ExitCode, result.StdErr));
        }
        Assert.StartsWith("name\t", (await InShell(Scripts.Command(Scripts.Basics))).StdOut);
    }

    /// <summary>A daemon that is down must not look like a host without containers: that was a green audit.</summary>
    [Theory]
    [InlineData("exit 1", 1, "")]
    [InlineData("[ $1 = ps ] || echo inspected", 0, "")]
    [InlineData("[ $1 = ps ] && echo abc || echo \"$1 $4\"", 0, "inspect abc\n")]
    public async Task DockerCommand_TellsADeadDaemonFromAnEmptyHost(string docker, int exitCode, string output)
    {
        if (!OperatingSystem.IsLinux())
            return;
        var program = Path.Combine(_dir.FullName, "docker");
        System.IO.File.WriteAllText(program, $"#!/bin/sh\n{docker}\n");
        System.IO.File.SetUnixFileMode(program, UnixFileMode.UserRead | UnixFileMode.UserExecute);
        var result = await InShell(DockerProvider.InspectCommand(program));
        Assert.Equal((exitCode, output), (result.ExitCode, result.StdOut));
    }

    [Fact]
    public async Task EveryLoginOfAMachine_ResolvesToTheSameText()
    {
        var ssh = new SshProvider();
        var machine = await ssh.ResolveAsync("127.0.0.1");
        Assert.StartsWith("127.0.0.1 22", machine);
        Assert.Equal(machine, await ssh.ResolveAsync("someone@127.0.0.1"));
        Assert.Equal("-oProxyCommand=x", await ssh.ResolveAsync("-oProxyCommand=x")); // never given to ssh
    }
}

public class DiscoveryExclusionTests
{
    private static readonly Dictionary<string, string> Shares = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Media"] = "/mnt/tank/media", ["All"] = "/mnt/tank", ["Diary"] = "/mnt/tank/diary",
    };

    [Theory]
    [InlineData("nfs4", "nas:/mnt/tank/media", "")]
    [InlineData("nfs4", "nas:/mnt/tank/diary", "/x")]
    [InlineData("nfs4", "nas:/mnt/tank/diary/2026", "/x")]
    [InlineData("nfs4", "nas:/mnt/tank/diary2", "")]
    [InlineData("nfs4", "nas:/mnt/tank", "/x/diary")] // its parent
    [InlineData("nfs", "[fe80::1]:/mnt/tank/diary", "/x")]
    [InlineData("nfs4", "other:/export/data", "")] // no TrueNAS shares outside /mnt
    [InlineData("nfs4", "odd", "/x")] // when in doubt, hide it
    [InlineData("cifs", "//nas/media", "")]
    [InlineData("cifs", "//nas/DIARY", "/x")]
    [InlineData("cifs", "//nas/all/diary/2026", "/x")]
    [InlineData("cifs", "//nas/all", "/x/diary")]
    [InlineData("zfs", "tank/diary", "/x")]
    [InlineData("ext4", "/dev/sda1", "")]
    [InlineData("virtiofs", "share", "/x")]
    [InlineData("fuse.rclone", "cloud:", "/x")]
    public void Mounts_HideWhatTheOwnerExcluded(string type, string source, string hidden) =>
        Assert.Equal(hidden, string.Join(' ', new Exclusions(["tank/diary"], Shares).HiddenBehind(new Mount(type, source, "/x"))));

    [Fact]
    public void WithoutTheNasShareList_NoSmbMountIsTrusted()
    {
        var media = new Mount("cifs", "//nas/media", "/x");
        Assert.Equal(["/x"], new Exclusions(["tank/diary"]).HiddenBehind(media));
        Assert.Empty(Exclusions.None.HiddenBehind(media)); // nothing is excluded
    }

    [Theory]
    [InlineData("/mnt/tank/diary/2026", true)]
    [InlineData("copies tank/diary nightly", true)]
    [InlineData("tank/diary-old", false)]
    [InlineData("thetank/diary", false)]
    public void Mentions_WholeNamesOnly(string text, bool named) => Assert.Equal(named, new Exclusions(["tank/diary"]).Mentioned(text));
}
