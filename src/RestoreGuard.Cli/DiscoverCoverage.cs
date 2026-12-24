using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using RestoreGuard.Checks;
using RestoreGuard.Core.Model;
using RestoreGuard.Providers;
using RestoreGuard.Providers.Discovery;
using RestoreGuard.Providers.Docker;
using RestoreGuard.Providers.FileBackups;
using RestoreGuard.Providers.Kubernetes;
using RestoreGuard.Providers.Offsite;
using RestoreGuard.Providers.Plex;
using RestoreGuard.Providers.Pve;
using RestoreGuard.Providers.Sqlite;
using RestoreGuard.Providers.Zfs;

namespace RestoreGuard.Cli;

/// <summary>One thing found on a machine.</summary>
/// <param name="Section">The config section that covers such a thing. Null when no check exists for it.</param>
/// <param name="Covered">"yes": an audit with this config judges it. "no": it does not.
/// "unknown": only the owner can tell.</param>
/// <param name="Suggest">An entry to add to the section. Null when it needs an answer from
/// the owner first, or when another item's entry already brings it in. Detail says which.</param>
public sealed record DiscoveredItem(
    string Kind, string Host, string Name, string Detail, string? Section, string Covered, JsonNode? Suggest);

/// <summary>
/// Compares what was found with the config, and suggests an entry for what is missing.
/// Pure: everything was read before. Every suggestion passed the config's own validation.
/// </summary>
/// <param name="machines">Every SSH destination in the config → the machine it leads to.</param>
internal sealed partial class DiscoverCoverage(
    RestoreGuardConfig config, IReadOnlyDictionary<string, string> machines, IReadOnlyList<HostFacts> hosts,
    Exclusions exclusions, DateTimeOffset now)
{
    private const string Yes = "yes", No = "no", Unknown = "unknown";

    /// <summary>A folder nothing was written to for this long gets no entry: it would be RED at once.</summary>
    private static readonly TimeSpan Stale = TimeSpan.FromDays(30);

    private JsonObject _config = JsonSerializer.SerializeToNode(config, InteractiveMode.WizardJson)!.AsObject();

    /// <summary>The databases whose dumps were found.</summary>
    private readonly HashSet<(HostFacts, string)> _dumped = [];

    /// <summary>Proxmox storages: the ones a suggested entry reads, and the ones listed already.</summary>
    private readonly HashSet<string> _read = [], _listed = [];

    public List<DiscoveredItem> Items { get; } = [];

    /// <summary>All suggestions as one piece of config.</summary>
    public JsonObject Additions { get; } = [];

    /// <summary>How many things were dropped because they name an excluded dataset.</summary>
    public int Excluded { get; private set; }

    public DiscoverCoverage Compare()
    {
        var reached = hosts.Where(h => h.Reached).ToList();
        var folders = FindFolders(reached);
        _dumped.UnionWith(folders.SelectMany(f => f.Dumps).Select(d => (d.Host, d.Database.Name)));
        foreach (var host in reached)
            Docker(host);
        Folders(reached, folders); // needs the dockerHosts entries
        Repositories(reached);
        foreach (var host in reached)
        {
            Proxmox(host);
            Guests(host);
            TrueNas(host);
            Zfs(host);
            Tools(host);
        }
        Clusters(reached);
        OtherMachines(reached);
        return this;
    }

    private void Docker(HostFacts host)
    {
        if (host.Containers.Count > 0)
            Add("docker-host", host, host.Name, $"{host.Containers.Count} containers.", "dockerHosts",
                Is(config.DockerHosts.Any(d => Same(d.Alias, host))), entry: _ => new DockerHostConfig(host.Host, host.Docker!));

        foreach (var container in Containers(host))
        {
            var image = container.Image ?? "";
            if (DatabaseContainer.IsDatabase(container))
                Database(host, container);
            else if (container.State != "running")
                continue;
            else if (OtherDatabase().IsMatch(image))
                Add("database", host, container.Name,
                    $"{image}. No check knows this engine: watch the folder its dumps land in with fileBackups (kind dir).", null, No);
            else if (BackupTool().IsMatch(image))
                Add("scheduled-job", host, container.Name, $"A container that runs {image}.", null, Unknown);
        }

        foreach (var plex in host.Containers.Where(c => PlexImage().IsMatch(c.Image)))
        {
            if (plex.Mounts.FirstOrDefault(m => m.Destination == "/config")?.Source is { } folder)
                Plex(host, $"{folder}/Library/Application Support/Plex Media Server");
        }
    }

    /// <summary>Covered means judged, so this follows <see cref="DbBackupCoverageCheck"/>.</summary>
    private void Database(HostFacts host, Service container)
    {
        var method = DatabaseContainer.DumpMethod(container);
        var detail = $"{container.Image}. {(method is null ? "No dump tool that RestoreGuard knows captures it." : $"Needs {method}.")}";
        if (container.State != "running")
        {
            Add("database", host, container.Name, $"{detail} It is not running, and the audit only judges running ones.", "logicalDbBackups", Unknown);
            return;
        }
        var jobs = (config.LogicalDbBackups ?? []).Where(j => j.CoversHosts.Any(h => Same(h, host))).ToList();
        if (jobs.Any(j => j.Method == method))
            jobs.RemoveAll(j => j.Method != method);
        var skipped = jobs.Count > 0 && Staging(container) && jobs.All(j => j.RequireProdNaming);
        Add("database", host, container.Name, detail
            + (_dumped.Contains((host, container.Name)) ? "" : " No dump named after it was found.")
            + (skipped ? " The audit skips it, because requireProdNaming leaves out what is named staging." : ""),
            "logicalDbBackups", Is(jobs.Count > 0 && !skipped),
            through: jobs.Count == 0 && _dumped.Contains((host, container.Name)) ? "the folder with its dumps" : null);
    }

    private static bool Staging(Service container) => container.Name.Contains("staging", StringComparison.OrdinalIgnoreCase);

    private void Plex(HostFacts host, string dataDir) =>
        Add("plex", host, dataDir, "A Plex server's data folder.", "plex",
            Is(config.Plex is { } plex && Same(plex.Alias, host) && plex.DataDir.TrimEnd('/') == dataDir),
            entry: _ => new PlexConfig(host.Host, dataDir));

    /// <summary>One backup folder: every machine that shows it, a local one first, and the
    /// running databases whose dumps lie in it. Unclear: names that several machines run.</summary>
    private sealed record FoundFolder(IReadOnlyList<(HostFacts Host, BackupFolder Folder)> Views,
        IReadOnlyList<(HostFacts Host, Service Database)> Dumps, IReadOnlyList<string> Unclear);

    private static IReadOnlyList<FoundFolder> FindFolders(IReadOnlyList<HostFacts> reached)
    {
        var databases = reached.SelectMany(h => Containers(h).Where(c => c.State == "running" && DatabaseContainer.IsDatabase(c))
            .Select(c => (Host: h, Database: c))).ToLookup(d => d.Database.Name);
        return [.. reached.SelectMany(h => h.Folders
                // Proxmox lists its own backup files, and pveNodes reads them there.
                .Where(f => !f.NewestName.StartsWith("vzdump-", StringComparison.Ordinal))
                .Select(f => (Host: h, Folder: f)))
            .GroupBy(x => (x.Folder.NewestName, x.Folder.Newest, x.Folder.Files))
            .Select(g => g.OrderBy(x => Exclusions.IsNetwork(x.Folder.FileSystem)).ToList())
            .Select(views =>
            {
                // A name can run on two machines. Then the dumps are of the one that has the folder.
                var owners = views[0].Folder.Databases.Select(name => (Name: name, On:
                    databases[name].Where(d => views.Any(v => v.Host == d.Host)).ToList() is { Count: 1 } here ? here : databases[name].ToList())).ToList();
                return new FoundFolder(views, [.. owners.Where(o => o.On.Count == 1).Select(o => o.On[0])],
                    [.. owners.Where(o => o.On.Count > 1).Select(o => o.Name)]);
            })];
    }

    /// <summary>Folders with backup files: dumps of databases that run here, or any other archives.</summary>
    private void Folders(IReadOnlyList<HostFacts> reached, IReadOnlyList<FoundFolder> found)
    {
        var folders = found.Select(f => (Found: f,
                Jobs: (config.LogicalDbBackups ?? []).Any(j => f.Views.Any(v => At(j.Host, j.Path, v))),
                Watched: (config.FileBackups ?? []).Any(b => b.Kind == "dir" && f.Views.Any(v => At(b.Alias, b.Path, v)))))
            // Dumps some job already covers first: what else holds the same databases is a copy.
            .OrderByDescending(x => x.Jobs).ThenBy(x => Exclusions.IsNetwork(x.Found.Views[0].Folder.FileSystem))
            .ThenByDescending(x => x.Found.Views[0].Folder.Newest);

        var seen = new HashSet<(HostFacts, string)>();
        foreach (var ((views, all, unclear), jobs, watched) in folders)
        {
            var (host, folder) = views[0];
            var covered = jobs || watched ? Yes : NoOrElsewhere(views.Select(v => v.Folder.FileSystem));
            var fresh = now - folder.Newest < Stale;
            var detail = $"{folder.Files} file(s), the newest {folder.NewestName} from {folder.Newest:yyyy-MM-dd HH:mm} UTC.{Late(folder.Newest)}"
                + (folder.Dated ? " The files lie in subfolders named by date, which fileBackups (kind dir) does not read." : "")
                + (unclear.Count > 0 ? $" Several machines run {string.Join(", ", unclear)}: ask the owner which one is dumped here." : "");

            var dumps = all.Where(d => DatabaseContainer.DumpMethod(d.Database) is not null).ToList();
            var isNew = dumps.Any(d => !seen.Contains((d.Host, d.Database.Name)));
            seen.UnionWith(dumps.Select(d => (d.Host, d.Database.Name)));

            if (jobs || !watched && isNew)
            {
                foreach (var tool in dumps.GroupBy(d => DatabaseContainer.DumpMethod(d.Database)!).DefaultIfEmpty())
                {
                    var on = tool?.Select(d => d.Host).Distinct().ToList() ?? [];
                    var staging = covered == No && on.Any(h => Containers(h).Any(c => c.State == "running" && DatabaseContainer.IsDatabase(c)
                        && Staging(c) && !_dumped.Contains((h, c.Name))));
                    Add("dump-folder", host, folder.Path, $"{detail} Dumps of {(tool is null ? "nothing that runs here" : string.Join(", ", tool.Select(d => d.Database.Name)))}."
                        + (staging ? " Set requireProdNaming to true only if the owner says that databases named staging need no dump." : ""),
                        "logicalDbBackups", covered, entry: tool is null || folder.Dated || !fresh ? null
                            : _ => new LogicalDbBackupConfig(host.Host, folder.Path, [.. on.Select(DockerAlias)], Method: tool.Key, RequireProdNaming: false));
                }
            }
            else
            {
                Add("archive-folder", host, folder.Path, detail + (dumps.Count > 0 ? $" Dumps of {string.Join(", ", dumps.Select(d => d.Database.Name))}." : ""),
                    "fileBackups", covered, name: $"{host.Name}-{ShortName(folder.Path)}",
                    entry: folder.Dated || !fresh ? null : n => new FileBackupSource(n, "dir", host.Host, Path: folder.Path));
            }
        }

        foreach (var (host, folder) in reached.SelectMany(h => h.SqliteFolders.Select(f => (h, f))))
            Add("sqlite-folder", host, folder.Path, "Holds copies of SQLite databases.", "sqliteBackupDirs",
                (config.SqliteBackupDirs ?? []).Any(s => Same(s.Alias, host) && Within(folder.Path, s.Path)) ? Yes : NoOrElsewhere([folder.FileSystem]),
                name: $"{host.Name}-{ShortName(folder.Path)}", entry: n => new SqliteBackupDirConfig(n, host.Host, folder.Path));

        foreach (var host in reached)
        {
            // A repository's own folder holds no archives either.
            var others = host.OtherFolders.Where(f => !host.Repositories.Any(r => Within(r.Path, f))).ToList();
            if (others.Count > 0)
                Add("backup-folder", host, string.Join(", ", others), "Named like a backup, but nothing in there was recognized.", null, Unknown);
        }
    }

    private void Repositories(IReadOnlyList<HostFacts> reached)
    {
        const string password = "Ask the owner for the path of its password file on that machine, then add it to fileBackups.";
        foreach (var views in reached.SelectMany(h => h.Repositories.Select(r => (Host: h, Repository: r)))
                     .GroupBy(x => x.Repository.Id.Length > 0 ? x.Repository.Id : $"{x.Host.Machine} {x.Repository.Path}")
                     .Select(g => g.OrderBy(x => Exclusions.IsNetwork(x.Repository.FileSystem)).ToList()))
        {
            var (host, repository) = views[0];
            // One that the config reaches by URL (sftp:, ssh://) may be this one.
            var byUrl = (config.FileBackups ?? []).Any(b => b.Kind == repository.Kind && b.Repo?.Contains(':') == true);
            Add($"{repository.Kind}-repository", host, repository.Path, password, "fileBackups",
                views.Any(v => Source(repository.Kind, v.Host, b => b.Repo?.TrimEnd('/') == v.Repository.Path)) ? Yes
                    : byUrl ? Unknown : NoOrElsewhere(views.Select(v => v.Repository.FileSystem)));
        }
        foreach (var host in reached)
        {
            foreach (var location in host.BorgLocations.Where(l => host.Repositories.All(r => r.Path != l.TrimEnd('/'))))
                Add("borg-repository", host, location, $"This machine has used it. If it still does: {password}", "fileBackups",
                    Source("borg", host, b => b.Repo == location) ? Yes : Unknown);
        }
    }

    private void Proxmox(HostFacts host)
    {
        if (host.Proxmox is not { } pve)
            return;
        var nodes = config.PveNodes ?? [];
        // Every node of a cluster knows all its guests, so any one of them brings this one in.
        bool SameCluster(HostFacts h) => h.Proxmox is { } other && other.Node != pve.Node && other.Guests.Any(g => g.Node == pve.Node);
        var covered = nodes.Any(n => Same(n.Alias, host) || hosts.Any(h => Same(n.Alias, h) && SameCluster(h))) ? Yes
            : pve.Guests.Any(g => g.Node != pve.Node) && nodes.Any(n => !Looked(n.Alias)) ? Unknown : No;

        static string Id(HostFacts h, BackupStorage s) => !s.Shared ? $"{h.Machine} {s.Name}" : s.From.Length > 0 ? s.From : s.Name;
        bool Used(BackupStorage s) => s.Type == "pbs" || hosts.Any(h => h.Proxmox is { } other
            && other.Storages.Any(o => Id(h, o) == Id(host, s) && other.Jobs.Any(j => j.Storage == o.Name)));
        bool Listed(BackupStorage s) => nodes.Where(n => n.BackupStorages is not null).Any(n =>
            hosts.FirstOrDefault(h => h.Proxmox is not null && Same(n.Alias, h)) is { } at
                ? at.Proxmox!.Storages.Any(o => Id(at, o) == Id(host, s) && n.BackupStorages!.Contains(o.Name))
                : s.Shared && n.BackupStorages!.Contains(s.Name));

        // A storage that several nodes share belongs in exactly one entry.
        var used = pve.Storages.Where(Used).ToLookup(s => Listed(s) || _read.Contains(Id(host, s)));
        Add("pve-node", host, pve.Node, $"{pve.Guests.Count(g => g.Node == pve.Node)} guests."
            + (covered == Yes || !used[true].Any() ? "" : $" Another node's entry already reads {string.Join(", ", used[true].Select(s => s.Name))}, which they share."),
            "pveNodes", covered, entry: _ => new PveNodeConfig(host.Host, pve.Node, [.. used[false].Select(s => s.Name)]));
        if (covered == No)
            _read.UnionWith(used[false].Select(s => Id(host, s)));

        foreach (var storage in pve.Storages.Where(s => _listed.Add(Id(host, s))))
            Add("backup-storage", host, storage.Name,
                Used(storage) ? $"{storage.Type}. It must be in the backupStorages of one pveNodes entry."
                    : $"{storage.Type}. No backup job writes to it.",
                "pveNodes", Listed(storage) ? Yes : Used(storage) ? No : Unknown);

        foreach (var job in pve.Jobs)
        {
            // A cluster's jobs show on every node.
            if (hosts.TakeWhile(h => h != host).Any(h => SameCluster(h) && h.Proxmox!.Jobs.Any(j =>
                    j.When == job.When && j.Storage == job.Storage && j.Guests.SetEquals(job.Guests))))
                continue;
            Add("vzdump-job", host, $"{job.When} to {job.Storage}", $"Guests {string.Join(", ", job.Guests.Order())}.", "pveNodes",
                Is(pve.Storages.Any(s => s.Name == job.Storage && Listed(s))), through: "the node that reads its storage");
        }

        foreach (var guest in pve.Guests.Where(g => g.Node == pve.Node))
        {
            var jobs = pve.Jobs.Where(j => j.Guests.Contains(guest.Vmid)).Select(j => $"{j.When} to {j.Storage}").ToList();
            var running = guest.Status == "running";
            Add("guest", host, $"{guest.Vmid} {guest.Name}",
                $"{(guest.Kind == ServiceKind.Vm ? "VM" : "Container")}, in {(jobs.Count > 0 ? $"backup job {string.Join(" and ", jobs)}" : "no backup job")}."
                + (running ? "" : $" It is {guest.Status}, and the audit only judges running ones."),
                "pveNodes", running ? covered : Unknown, through: "its node");
        }
    }

    /// <summary>What was found inside a Proxmox host's guests and has a section of its own.</summary>
    private void Guests(HostFacts host)
    {
        foreach (var guest in host.Guests)
        {
            if (guest.HomeAssistant)
                Add("home-assistant", host, $"VM {guest.Vmid}", "Home Assistant OS makes its own backups.", "fileBackups",
                    Is(Source("haos", host, b => b.Vmid == guest.Vmid)),
                    name: "home-assistant", entry: n => new FileBackupSource(n, "haos", host.Host, Vmid: guest.Vmid));

            foreach (var store in guest.Datastores)
            {
                var pbs = config.PbsMaintenance is { } pm && Same(pm.ExecAlias, host) && pm.ContainerId == guest.Vmid && pm.Datastore == store.Name ? pm : null;
                Add("pbs-datastore", host, store.Name, $"Proxmox Backup Server in container {guest.Vmid}.", "pbsMaintenance", Is(pbs is not null),
                    entry: _ => new PbsMaintenanceCliConfig(host.Host, guest.Vmid, store.Name, host.Proxmox?.Node ?? host.Name,
                        HostBackups: store.HostBackups.Count > 0 ? store.HostBackups : null));
                foreach (var id in store.HostBackups)
                    Add("host-backup", host, id, $"A machine that backs up straight to datastore {store.Name}. It must be in pbsMaintenance.hostBackups.",
                        "pbsMaintenance", Is(pbs?.HostBackups?.Contains(id) == true));
            }
        }
        if (host.Tools.Contains("proxmox-backup-manager"))
            Add("pbs-datastore", host, host.Name, "Proxmox Backup Server runs on the machine itself. pbsMaintenance only looks into one in a Proxmox container.", null, No);
    }

    private void TrueNas(HostFacts host)
    {
        if (host.TrueNas is not { } nas)
            return;
        var covered = Is(Same(config.TrueNas?.Alias, host));
        Add("truenas", host, host.Name, $"{nas.Datasets.Count} datasets.", "trueNas", covered, entry: _ => new TrueNasCliConfig(host.Host));
        foreach (var dataset in nas.Datasets)
        {
            // The check judges the snapshots that exist.
            if (dataset.Snapshots > 0)
                Add("dataset", host, dataset.Name, "A snapshot or replication task covers it.", "trueNas", covered, through: "the NAS");
            else
                Add("dataset", host, dataset.Name, "No snapshot task covers it, and no check reports that.", null, No);
        }
        foreach (var task in nas.Tasks)
        {
            if (task.Kind == "cloud-sync")
                Add("cloud-sync-task", host, task.Name, $"{task.Detail}.", "trueNas", covered, through: "the NAS");
            else if (task.Kind == "cron")
                Add("scheduled-job", host, task.Name, "A cron job on the NAS.", null, Unknown);
            else
                Add($"{task.Kind}-task", host, task.Name, $"{task.Detail}. No check looks at such a task.", null, No);
        }
    }

    private void Zfs(HostFacts host)
    {
        var replications = config.ZfsReplications ?? [];
        var ofTheSystem = 0;
        foreach (var dataset in host.Datasets)
        {
            var covered = replications.Any(z => Same(z.SourceAlias, host) && z.SourceDataset == dataset.Name
                                                || Same(z.TargetAlias, host) && z.TargetDataset == dataset.Name);
            if (!covered && SystemDataset().IsMatch(dataset.Name))
                ofTheSystem++;
            else
                Add("dataset", host, dataset.Name,
                    dataset.Newest is { } newest ? $"{dataset.Snapshots} snapshot(s), the newest from {newest:yyyy-MM-dd HH:mm} UTC.{Late(newest)}" : "It has no snapshots.",
                    "zfsReplications", Is(covered), name: $"{host.Name}-{dataset.Name}",
                    entry: now - dataset.Newest < Stale ? n => new ZfsReplicationConfig(n, host.Host, dataset.Name) : null);
        }
        if (ofTheSystem > 0)
            host.Notes.Add($"{ofTheSystem} ZFS datasets are not listed: guests' disks, container layers and the system's own.");
    }

    private void Tools(HostFacts host)
    {
        if (host.Kopia)
            Add("kopia-repository", host, host.Name, "This machine is connected to a kopia repository.", "fileBackups",
                Is(Source("kopia", host, _ => true)), name: $"{host.Name}-kopia", entry: n => new FileBackupSource(n, "kopia", host.Host));
        foreach (var snapper in host.SnapperConfigs)
            Add("snapper-config", host, snapper, "Snapshots made by snapper.", "fileBackups", Is(Source("snapper", host, b => b.SnapperConfig == snapper)),
                name: $"{host.Name}-snapper-{snapper}", entry: n => new FileBackupSource(n, "snapper", host.Host, SnapperConfig: snapper));

        var jobs = (config.OffsiteJobs ?? []).Select(o => (o.Alias, o.LogPath, o.RcloneRemote)).ToList();
        if (config.PbsOffsite is { } offsite)
            jobs.Add((offsite.Alias, offsite.LogPath, offsite.RcloneRemote));
        foreach (var log in host.SyncLogs)
            Add("offsite-log", host, log, "The log of a sync script.", "offsiteJobs", Is(jobs.Any(j => Same(j.Alias, host) && j.LogPath == log)),
                name: log.Split('/')[^1].Replace(".log", ""), entry: n => new OffsiteJobConfig(n, host.Host, log));
        foreach (var remote in host.RcloneRemotes)
            Add("rclone-remote", host, remote, "What is copied there, and by which job?", "offsiteJobs",
                jobs.Any(j => Same(j.Alias, host) && j.RcloneRemote?.StartsWith(remote, StringComparison.Ordinal) == true) ? Yes : Unknown);

        if (host.Disks.Count > 0)
            Add("disks", host, host.Name, $"{string.Join(", ", host.Disks)}.{(host.Tools.Contains("smartctl") ? "" : " smartctl is missing there: it comes with smartmontools.")}",
                "smartHosts", Is((config.SmartHosts ?? []).Any(s => Same(s, host))), entry: host.Tools.Contains("smartctl") ? _ => host.Host : null);
        if (host.Plex)
            Plex(host, PlexConfig.DefaultDataDir);
        foreach (var database in host.DatabaseServices)
            Add("database", host, database, "Runs as a system service, and logicalDbBackups only knows containers: watch the folder its dumps land in with fileBackups (kind dir).", null, No);
        foreach (var job in host.Jobs)
            Job(host, job);
    }

    private void Job(HostFacts host, ScheduledJob job) =>
        Add("scheduled-job", host, job.Name, string.Join(", ", new[] { job.When, job.Does.Length > 0 ? $"names {job.Does}" : "", job.Runs.Length > 0 ? $"runs {job.Runs}" : "" }.Where(p => p.Length > 0)) + ".", null, Unknown);

    private void Clusters(IReadOnlyList<HostFacts> reached)
    {
        var configured = config.KubernetesClusters ?? [];
        foreach (var views in reached.SelectMany(h => h.Clusters.Select(c => (Host: h, Cluster: c))).GroupBy(x => x.Cluster.Uid))
        {
            var (host, cluster) = views.First();
            var known = configured.FirstOrDefault(k => views.Any(v => Same(k.Alias, v.Host) && Shell.Command(k.Kubectl) == Shell.Command(v.Cluster.Kubectl)));
            // One of the config's clusters that could not be reached may be this one.
            var missing = configured.Any(k => reached.All(h => !Same(k.Alias, h) || h.Clusters.All(c => Shell.Command(c.Kubectl) != Shell.Command(k.Kubectl))));
            var covered = known is not null ? Yes : missing ? Unknown : No;
            var name = cluster.Nodes.FirstOrDefault() ?? host.Name;

            Add("kubernetes-cluster", host, name,
                $"{cluster.Nodes.Count} nodes, {cluster.Claims.Count} volume claims, {(cluster.VeleroNamespace is { } ns ? $"Velero in namespace {ns}" : "no Velero")}. Reached with '{cluster.Kubectl}'.",
                "kubernetesClusters", covered, name: name, entry: n => new KubernetesClusterConfig(n, host.Host, cluster.Kubectl, cluster.VeleroNamespace));
            foreach (var claim in cluster.Claims)
                Add("volume-claim", host, claim.Name, $"{claim.Size}.{(known is { VeleroNamespace: null } ? " The config switches this cluster's backup checks off (veleroNamespace)." : "")}",
                    "kubernetesClusters", known is { VeleroNamespace: null } ? No : covered, through: known is null ? "its cluster" : null);
            foreach (var job in cluster.CronJobs.Where(j => BackupTool().IsMatch(j.Name) || BackupTool().IsMatch(j.Runs)))
                Job(host, job);

            // The check calls kubectl by itself, so it needs a machine where that works.
            var direct = views.FirstOrDefault(v => v.Cluster.Kubectl is "kubectl" or "k3s kubectl").Host;
            if (cluster.Homepage)
                Add("homepage", host, "homepage", "The Homepage dashboard runs in this cluster."
                    + (direct is null ? " The check needs the SSH destination of a node where kubectl or k3s kubectl works, and none was looked at." : ""),
                    "dashboardDrift", Is(config.DashboardDrift is not null),
                    entry: direct is null ? null : _ => new DashboardDriftCliConfig(direct.Host, [.. _config["dockerHosts"]!.AsArray().Select(h => (string)h!["alias"]!)]));
        }
    }

    /// <summary>Machines that showed up and were not looked at themselves.</summary>
    private void OtherMachines(IReadOnlyList<HostFacts> reached)
    {
        var known = machines.Values.Concat(hosts.Select(h => h.Machine)).Select(m => m.Split(' ')[0])
            .Concat(hosts.Select(h => h.Address ?? "")).ToHashSet();
        foreach (var host in reached)
        {
            foreach (var guest in host.Guests.Where(g => !g.Addresses.Any(known.Contains) && (!g.Reached || g.Runs.Count > 0)))
                Add("machine", host, host.Proxmox?.Guests.FirstOrDefault(g => g.Vmid == guest.Vmid)?.Name ?? $"{guest.Vmid}",
                    guest.Reached
                        ? $"Guest {guest.Vmid} has {string.Join(", ", guest.Runs)}. Look at it too, for example: restoreguard discover root@{guest.Addresses.FirstOrDefault() ?? "<its address>"}"
                        : $"Guest {guest.Vmid} runs, but nothing could look inside. Unless it is one of the machines looked at, look at it over SSH, or ask the owner what it holds.",
                    null, Unknown);
            foreach (var node in (host.Proxmox?.Guests.Select(g => g.Node) ?? []).Concat(host.Clusters.SelectMany(c => c.Nodes)).Distinct()
                         .Where(n => hosts.All(h => h.Name.Split('.')[0] != n && h.Proxmox?.Guests.Any(g => g.Name == n) != true)))
                Add("machine", host, node, "A node of the same cluster that was not looked at.", null, Unknown);
        }
    }

    /// <param name="through">Whose entry covers this too, when it has none of its own.</param>
    private void Add(string kind, HostFacts host, string found, string detail, string? section, string covered,
        string name = "", Func<string, object>? entry = null, string? through = null)
    {
        if (covered == No && through is not null)
            detail += $" The entry for {through} covers it.";
        var text = $"{found}\n{detail}";
        if (exclusions.Mentioned(text) || host.Hidden.Any(h => Exclusions.Mentions(text, h)))
        {
            Excluded++;
            return;
        }
        JsonNode? suggest = null;
        if (covered == No && entry is not null && (suggest = Suggest(section!, name, entry, out var problem)) is null)
            detail += $" No entry is suggested, because the config would not accept it: {problem}";
        Items.Add(new DiscoveredItem(kind, host.Host, Discover.Safe(found), Discover.Safe(detail), section, covered, suggest));
    }

    /// <summary>Makes an entry and tries it in the config. A name that is taken gets a number.</summary>
    private JsonNode? Suggest(string section, string name, Func<string, object> entry, out string problem)
    {
        problem = "";
        name = NoLetterOrDigit().Replace(name.ToLowerInvariant(), "-").Trim('-');
        for (var n = 1; n < 10; n++)
        {
            var made = entry(n == 1 ? name : $"{name}-{n}");
            var node = JsonSerializer.SerializeToNode(made, InteractiveMode.WizardJson)!;
            if (made is KubernetesClusterConfig { VeleroNamespace: null })
                node["veleroNamespace"] = null; // left out it would mean "velero"

            var tried = _config.DeepClone().AsObject();
            if (!Put(tried, section, node))
            {
                problem = $"it holds only one {section}.";
                return null;
            }
            var errors = tried.Deserialize<RestoreGuardConfig>(InteractiveMode.WizardJson)!.Validate();
            if (errors.Count == 0)
            {
                _config = tried;
                Put(Additions, section, node);
                return node;
            }
            problem = errors[0];
        }
        return null;
    }

    private static bool Put(JsonObject target, string section, JsonNode entry)
    {
        if (section is "trueNas" or "pbsMaintenance" or "dashboardDrift" or "plex")
            return target.TryAdd(section, entry.DeepClone());
        if (target[section] is null)
            target[section] = new JsonArray();
        target[section]!.AsArray().Add(entry.DeepClone());
        return true;
    }

    private static string Is(bool covered) => covered ? Yes : No;

    /// <summary>For something no entry watches. When it lies on a network share, an entry for
    /// a machine that was not looked at may watch it there, under another path.</summary>
    private string NoOrElsewhere(IEnumerable<string> fileSystems)
    {
        var watching = (config.FileBackups ?? []).Select(b => b.Alias).Concat((config.LogicalDbBackups ?? []).Select(j => j.Host))
            .Concat((config.SqliteBackupDirs ?? []).Select(s => s.Alias));
        return fileSystems.All(Exclusions.IsNetwork) && !watching.All(Looked) ? Unknown : No;
    }

    private bool Looked(string alias) => hosts.Any(h => h.Reached && Same(alias, h));

    /// <summary>What to ask about something whose newest backup is not from today.</summary>
    private string Late(DateTimeOffset newest) =>
        now - newest > Stale ? $" Nothing new for {(now - newest).TotalDays:0} days: ask the owner whether anything should still write here."
        : now - newest > TimeSpan.FromHours(26) ? " That is over the default limit of 26 hours: ask the owner how often it should run."
        : "";

    /// <summary>The last part of a path, with the one before it when it says nothing ("backups").</summary>
    private static string ShortName(string path)
    {
        var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return string.Join('-', parts.TakeLast(parts[^1].TrimEnd('s') is "backup" or "dump" ? 2 : 1));
    }

    private bool Same(string? destination, HostFacts host) =>
        destination is not null && machines.GetValueOrDefault(destination) == host.Machine;

    private bool At(string? alias, string? path, (HostFacts Host, BackupFolder Folder) view) =>
        Same(alias, view.Host) && path?.TrimEnd('/') == view.Folder.Path;

    private bool Source(string kind, HostFacts host, Func<FileBackupSource, bool> same) =>
        (config.FileBackups ?? []).Any(b => b.Kind == kind && Same(b.Alias, host) && same(b));

    /// <summary>coversHosts must repeat the alias dockerHosts has.</summary>
    private string DockerAlias(HostFacts host) =>
        config.DockerHosts.FirstOrDefault(d => Same(d.Alias, host))?.Alias ?? host.Host;

    private static bool Within(string path, string folder) =>
        path == folder.TrimEnd('/') || path.StartsWith(folder.TrimEnd('/') + "/", StringComparison.Ordinal);

    private static IReadOnlyList<Service> Containers(HostFacts host) =>
        ServiceAssembler.Build(host.Host, host.Containers, new Dictionary<string, ComposeProjectConfig?>());

    [GeneratedRegex(@"[^\p{L}\p{N}]+")]
    private static partial Regex NoLetterOrDigit();

    [GeneratedRegex("influxdb|couchdb|clickhouse|surrealdb|neo4j|mssql|cassandra|scylla|cockroach|arangodb|rethinkdb", RegexOptions.IgnoreCase)]
    private static partial Regex OtherDatabase();

    [GeneratedRegex("backup|dump|restic|borg|kopia|duplicati|duplicity|snapshot", RegexOptions.IgnoreCase)]
    private static partial Regex BackupTool();

    [GeneratedRegex(@"(^|/)(plex|pms-docker)(:|@|$)", RegexOptions.IgnoreCase)]
    private static partial Regex PlexImage();

    /// <summary>Disks of guests, the system's own datasets, layers of Docker's ZFS driver.</summary>
    [GeneratedRegex(@"(^|/)((vm|subvol|base)-\d+-[^/]*|var-lib-vz|[0-9a-f]{64}(-init)?|ix-applications|\.[^/]*)$|(^|/)ROOT(/|$)")]
    private static partial Regex SystemDataset();
}
