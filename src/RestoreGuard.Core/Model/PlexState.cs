namespace RestoreGuard.Core.Model;

/// <summary>One of Plex's own scheduled database backups
/// (<c>com.plexapp.plugins.library.db-YYYY-MM-DD</c>): file name, mtime, size.</summary>
public sealed record PlexBackupFile(string Name, DateTimeOffset Timestamp, long SizeBytes);

/// <summary>
/// What one Plex Media Server install looked like at discovery: whether the server
/// process runs, the live library database (null size/time = not found at the
/// configured path), Plex's native backups, and any <c>-wal</c>/<c>-shm</c> files
/// next to a backup — those only exist while a database is open, so they mean the
/// backup was copied or opened live. BackupDirReadable is false when the backup
/// directory is missing or not listable for the SSH user.
/// </summary>
public sealed record PlexState(
    bool Running,
    DateTimeOffset? DbTimestamp,
    long? DbSizeBytes,
    IReadOnlyList<PlexBackupFile> Backups,
    IReadOnlyList<string> WalSuspects,
    bool BackupDirReadable = true);
