using System.Text.RegularExpressions;
using RestoreGuard.Providers.TrueNas;

namespace RestoreGuard.Providers.Discovery;

/// <summary>
/// trueNas.excludeDatasets, seen from any machine: the NAS itself, and every machine that
/// mounts one of its shares. What the owner put off limits is neither searched nor named.
/// </summary>
/// <param name="shares">SMB share name → its path on the NAS. Null when the NAS could not
/// be asked: then no SMB mount can be told from an excluded one.</param>
public sealed partial class Exclusions(IReadOnlyList<string> datasets, IReadOnlyDictionary<string, string>? shares = null)
{
    public static readonly Exclusions None = new([]);

    /// <summary>For a dataset or a /mnt path on the NAS: is it one of them, or inside one?</summary>
    public bool Hide(string path) => TrueNasProvider.IsExcluded(Dataset(path), datasets);

    /// <summary>Does the text name one of them?</summary>
    public bool Mentioned(string text) => datasets.Any(d => Mentions(text, d));

    public static bool Mentions(string text, string path) =>
        Regex.IsMatch(text, $@"(?<![\w.-]){Regex.Escape(path)}(?![\w-])");

    /// <summary>The local folders behind which this mount shows something excluded.</summary>
    public IEnumerable<string> HiddenBehind(Mount mount)
    {
        if (datasets.Count == 0)
            return [];
        if (Shown(mount) is not { } shown)
            return [mount.Target];
        return datasets.Where(d => TrueNasProvider.IsExcluded(shown, [d])).Select(_ => mount.Target)
            .Concat(datasets.Where(d => d.StartsWith(shown + "/", StringComparison.Ordinal))
                .Select(d => mount.Target.TrimEnd('/') + d[shown.Length..]));
    }

    /// <summary>What the mount shows, as a dataset or a folder in one. Empty when it cannot
    /// come from the NAS, null when that cannot be told.</summary>
    private string? Shown(Mount mount)
    {
        switch (mount.Type)
        {
            case "zfs":
                return mount.Source;
            case "nfs" or "nfs4" or "fuse.sshfs":
                // TrueNAS shares nothing outside /mnt, so any other path is another server's.
                return mount.Source.IndexOf(":/", StringComparison.Ordinal) is var at and >= 0
                    ? mount.Source[(at + 1)..].StartsWith("/mnt/", StringComparison.Ordinal) ? Dataset(mount.Source[(at + 1)..]) : ""
                    : null;
            case "cifs" or "smb3":
                if (shares is null || SmbSource().Match(mount.Source) is not { Success: true } smb)
                    return null;
                return shares.TryGetValue(smb.Groups["share"].Value, out var path) ? Dataset(path + smb.Groups["folder"].Value) : "";
            default:
                return IsNetwork(mount.Type) ? null : "";
        }
    }

    public static bool IsNetwork(string fileSystem) => NetworkFileSystem().IsMatch(fileSystem);

    private static string Dataset(string path) =>
        (path.StartsWith("/mnt/", StringComparison.Ordinal) ? path[5..] : path).TrimEnd('/');

    [GeneratedRegex(@"\A(nfs4?|cifs|smb3|9p|virtiofs|ceph|fuse\.(?!mergerfs|shfs|lxcfs).+)\z")]
    private static partial Regex NetworkFileSystem();

    [GeneratedRegex(@"\A//[^/]+/(?<share>[^/]+)(?<folder>/.*)?\z")]
    private static partial Regex SmbSource();
}
