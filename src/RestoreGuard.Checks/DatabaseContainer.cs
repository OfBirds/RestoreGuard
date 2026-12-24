using System.Text.RegularExpressions;
using RestoreGuard.Core.Model;

namespace RestoreGuard.Checks;

/// <summary>
/// Tells which containers are databases that need a dump, and which tool dumps them.
/// The image name decides. When it says nothing (an image the owner built), the data
/// folder does: every image built on an official one keeps its volume there.
/// </summary>
public static partial class DatabaseContainer
{
    /// <summary>Tools that carry a database's name and hold no data.</summary>
    [GeneratedRegex("exporter|mongo-express|postgrest|postgres-meta|(postgres|mysql|mariadb|mongo|mongodb)-(cron-)?backup", RegexOptions.IgnoreCase)]
    private static partial Regex Tool();

    [GeneratedRegex("mongo", RegexOptions.IgnoreCase)]
    private static partial Regex Mongo();

    [GeneratedRegex("mysql|mariadb|(^|/)percona(-server|-xtradb-cluster)?(:|@|$)", RegexOptions.IgnoreCase)]
    private static partial Regex MySql();

    [GeneratedRegex("postgres|postgis|timescale|pgvect|documentdb", RegexOptions.IgnoreCase)]
    private static partial Regex Postgres();

    [GeneratedRegex("documentdb|ferretdb", RegexOptions.IgnoreCase)]
    private static partial Regex DocumentDb();

    public static bool IsDatabase(Service container) => Engine(container) is not null;

    /// <summary>The dump method that validly captures this container's engine, or null when
    /// no supported one exists (a mismatch whatever the job runs).</summary>
    public static string? DumpMethod(Service container) =>
        Engine(container) switch
        {
            // pg-wire lies about it; mongodump via FerretDB is the real path
            "pg_dumpall" when DocumentDb().IsMatch(container.Image ?? "") => null,
            var method => method,
        };

    private static string? Engine(Service container)
    {
        var image = container.Image ?? "";
        bool Keeps(string folder) => container.LiveMounts.Any(m =>
            m.Destination == folder || m.Destination.StartsWith(folder + "/", StringComparison.Ordinal));

        return Tool().IsMatch(image) ? null
            : Mongo().IsMatch(image) ? "mongodump"
            : MySql().IsMatch(image) ? "mysqldump"
            : Postgres().IsMatch(image) || Keeps("/var/lib/postgresql") ? "pg_dumpall"
            : Keeps("/var/lib/mysql") ? "mysqldump"
            : Keeps("/data/configdb") ? "mongodump" // other apps use a /data/db too
            : null;
    }
}
