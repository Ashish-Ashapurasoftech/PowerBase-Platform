namespace PowerBase.Infrastructure.Migrations;

/// <summary>
/// What a database is missing compared with a migrations folder. Built by <see cref="MigrationRunner.GetStatusAsync"/>.
/// </summary>
/// <param name="TrackingTableExists">False when <c>dbo._migrations</c> does not exist (a database no runner has touched).</param>
/// <param name="Total">Number of scripts in the folder.</param>
/// <param name="Pending">Scripts in the folder that are not recorded as applied, in the order the runner would apply them.</param>
/// <param name="AppliedNotInFolder">Scripts recorded as applied that this folder does not contain (applied from another branch).</param>
public sealed record MigrationStatus(
    bool TrackingTableExists,
    int Total,
    IReadOnlyList<string> Pending,
    IReadOnlyList<string> AppliedNotInFolder)
{
    public bool IsCurrent => Pending.Count == 0;

    public static MigrationStatus Compute(
        IEnumerable<string> folderScriptNames,
        IReadOnlySet<string> appliedScriptNames,
        bool trackingTableExists)
    {
        // Same ordering as MigrationRunner.RunAsync, so "Pending" lists scripts in the order they would run.
        var folder = folderScriptNames.OrderBy(n => n).ToList();
        var folderSet = new HashSet<string>(folder, StringComparer.OrdinalIgnoreCase);

        var pending = folder.Where(n => !appliedScriptNames.Contains(n)).ToList();
        var extra = appliedScriptNames.Where(n => !folderSet.Contains(n)).OrderBy(n => n).ToList();

        return new MigrationStatus(trackingTableExists, folder.Count, pending, extra);
    }
}
