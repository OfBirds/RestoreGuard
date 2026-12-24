using RestoreGuard.Providers.Docker;
using RestoreGuard.Providers.Pve;

namespace RestoreGuard.Providers.Discovery;

public sealed record Mount(string Type, string Source, string Target);

/// <summary>A folder of backup files. Dated: they lie in subfolders named by date.
/// Databases: the names in front of _yyyyMMdd.sql.gz, which are containers' names.</summary>
public sealed record BackupFolder(string Path, string FileSystem, int Files, DateTimeOffset Newest,
    string NewestName, bool Dated, IReadOnlyList<string> Databases);

/// <summary>Kind is restic or borg. The id is the same from wherever the repository is seen.</summary>
public sealed record Repository(string Kind, string Path, string FileSystem, string Id);

public sealed record SqliteFolder(string Path, string FileSystem);

/// <summary>Does: the backup tools its command line names. Runs: the programs in it.</summary>
public sealed record ScheduledJob(string Name, string When, string Does, string Runs);

/// <summary>Snapshots: how many it has. On TrueNAS 1 = a snapshot or replication task writes them.</summary>
public sealed record Dataset(string Name, int Snapshots, DateTimeOffset? Newest);

/// <summary>From: the server and what it offers. Nodes that are no cluster can call two
/// different storages the same. Empty when Proxmox only knows a folder.</summary>
public sealed record BackupStorage(string Name, string Type, bool Shared, string From = "");

public sealed record VzdumpJob(string When, string Storage, IReadOnlySet<int> Guests);

public sealed record PbsDatastore(string Name, IReadOnlyList<string> HostBackups);

/// <summary>What was found inside a running guest. Reached is false when nothing could look.</summary>
public sealed record GuestInside(int Vmid, bool Reached, IReadOnlyList<string> Addresses,
    IReadOnlyList<string> Runs, string? K3s, bool HomeAssistant, IReadOnlyList<PbsDatastore> Datastores);

/// <summary>Guests are the whole Proxmox cluster's, the rest is this node's.</summary>
public sealed record ProxmoxFacts(string Node, IReadOnlyList<PveGuest> Guests, IReadOnlyList<BackupStorage> Storages,
    IReadOnlyList<VzdumpJob> Jobs);

public sealed record VolumeClaim(string Name, string Size);

public sealed record ClusterFacts(string Kubectl, string Uid, IReadOnlyList<string> Nodes, IReadOnlyList<VolumeClaim> Claims,
    string? VeleroNamespace, bool Homepage, IReadOnlyList<ScheduledJob> CronJobs);

/// <summary>Kind is cloud-sync (to the cloud), cloud-pull, replication, rsync or cron.</summary>
public sealed record NasTask(string Kind, string Name, string Detail);

public sealed record TrueNasFacts(IReadOnlyList<Dataset> Datasets, IReadOnlyList<NasTask> Tasks);

/// <summary>Everything `restoreguard discover` found on one machine.</summary>
/// <param name="host">The SSH destination that was used.</param>
/// <param name="machine">Which machine that is: the same for every way to reach it.</param>
public sealed class HostFacts(string host, string machine)
{
    public string Host { get; } = host;
    public string Machine { get; } = machine;

    public bool Reached { get; set; }
    public string Name { get; set; } = host;
    public string? Os { get; set; }
    public string? Address { get; set; }
    public bool Container { get; set; }
    public string? Docker { get; set; }
    public string? Kubectl { get; set; }
    public bool Plex { get; set; }
    public bool Kopia { get; set; }
    public HashSet<string> Tools { get; } = [];
    public List<Mount> Mounts { get; } = [];

    /// <summary>Folders on this machine behind which something excluded lies.</summary>
    public IReadOnlyList<string> Hidden { get; set; } = [];

    public IReadOnlyList<InspectedContainer> Containers { get; set; } = [];
    public List<BackupFolder> Folders { get; } = [];
    public List<Repository> Repositories { get; } = [];
    public List<SqliteFolder> SqliteFolders { get; } = [];

    /// <summary>Folders named like a backup in which nothing was recognized.</summary>
    public List<string> OtherFolders { get; } = [];

    public List<ScheduledJob> Jobs { get; } = [];
    public List<string> DatabaseServices { get; } = [];
    public List<string> SnapperConfigs { get; } = [];
    public List<string> BorgLocations { get; } = [];
    public List<string> RcloneRemotes { get; } = [];
    public List<string> SyncLogs { get; } = [];

    /// <summary>The physical ones.</summary>
    public List<string> Disks { get; } = [];

    public List<Dataset> Datasets { get; } = [];
    public ProxmoxFacts? Proxmox { get; set; }
    public List<GuestInside> Guests { get; } = [];
    public List<ClusterFacts> Clusters { get; } = [];
    public TrueNasFacts? TrueNas { get; set; }

    /// <summary>What could not be read: a hole in the picture.</summary>
    public List<string> Problems { get; } = [];

    /// <summary>What was left out on purpose, or cannot be seen with this login.</summary>
    public List<string> Notes { get; } = [];
}
