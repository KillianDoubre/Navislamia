namespace Navislamia.Configuration.Options;

/// <summary>Database upkeep (section <c>Maintenance</c>, docs/database-maintenance.md).</summary>
public class MaintenanceOptions
{
    /// <summary>
    /// How long a row marked deleted is kept before the startup purge removes it for good (days). Negative disables the
    /// purge; 0 removes every deleted row at the next start. 30 by default: a deleted character can still be restored
    /// by hand for a month.
    /// </summary>
    public int PurgeDeletedAfterDays { get; set; } = 30;
}
