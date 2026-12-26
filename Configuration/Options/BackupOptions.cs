namespace Navislamia.Configuration.Options;

/// <summary>The backups of the databases made by the game server (section <c>Backup</c>), read live.</summary>
public class BackupOptions
{
    /// <summary>
    /// Hours between two automatic backups; 0 turns them off, <c>/backup</c> and <c>--backup</c> still work. Counted from
    /// the newest archive of the folder, so a restart does not make one more.
    /// </summary>
    public double IntervalHours { get; set; } = 6;

    /// <summary>Archives older than this are removed once a new backup has succeeded; 0 or less keeps them all.</summary>
    public int RetentionDays { get; set; } = 14;

    /// <summary>Where the archives go, relative to the game server's folder unless it is absolute.</summary>
    public string Directory { get; set; } = "backups";

    /// <summary>
    /// The folder of <c>pg_dump</c> and <c>pg_restore</c>. Empty looks in the PATH, then takes the newest PostgreSQL
    /// installed on Windows. They must be at least as recent as the server.
    /// </summary>
    public string PostgresBin { get; set; } = "";

    /// <summary>The accounts' database, on the same PostgreSQL; empty leaves it out.</summary>
    public string AuthCatalog { get; set; } = "auth";
}
