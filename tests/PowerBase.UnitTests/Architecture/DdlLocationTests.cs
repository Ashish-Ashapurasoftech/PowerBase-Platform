using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using FluentAssertions;
using Xunit;

namespace PowerBase.UnitTests.Architecture;

/// <summary>
/// CLAUDE.md: all DDL for the data schema goes through SchemaEngineService. A field row and its column created by two separate
/// pieces of code is how the UAT ghost field of 10 Dec 2026 happened, so new DDL anywhere else fails this test. The other files
/// listed held DDL before the rule was enforced; they are allowed as they are and should move into SchemaEngineService when touched.
/// </summary>
public partial class DdlLocationTests
{
    private static readonly string[] AllowedFiles =
    [
        "src/PowerBase.Infrastructure/Services/SchemaEngineService.cs",
        "src/PowerBase.Infrastructure/Migrations/MigrationRunner.cs",
        // Before 2026-12-11 (existing, not new):
        "src/PowerBase.Infrastructure/Compute/MaterializeBuilder.cs",
        "src/PowerBase.Infrastructure/Compute/MaterializedColumnWriter.cs",
        "src/PowerBase.Infrastructure/Services/DatabaseDecryptionService.cs",
        "src/PowerBase.Infrastructure/Services/ExemptFieldEncryptionCleanupService.cs",
        "src/PowerBase.Infrastructure/Services/FieldColumnConversionService.cs",
        "src/PowerBase.Migrator/ExemptFieldEncryptionMigrator.cs",
    ];

    // ALTER/CREATE/DROP TABLE on a real table; temp tables (#t) and comment lines do not count.
    [GeneratedRegex(@"\b(ALTER|CREATE|DROP)\s+TABLE\s+(?!#)", RegexOptions.CultureInvariant)]
    private static partial Regex TableDdl();

    [Fact]
    public void TableDdl_OnlyInTheAllowedFiles()
    {
        var root = RepoRoot();
        var offenders = Directory.EnumerateFiles(Path.Combine(root, "src"), "*.cs", SearchOption.AllDirectories)
            .Where(p => !p.Contains($"{Path.DirectorySeparatorChar}obj{Path.DirectorySeparatorChar}") && !p.Contains($"{Path.DirectorySeparatorChar}bin{Path.DirectorySeparatorChar}"))
            .Select(p => (Path: Path.GetRelativePath(root, p).Replace(Path.DirectorySeparatorChar, '/'), Lines: File.ReadAllLines(p)))
            .Where(f => !AllowedFiles.Contains(f.Path, StringComparer.OrdinalIgnoreCase))
            .SelectMany(f => f.Lines.Select((line, i) => (f.Path, Line: i + 1, Text: line.Trim())))
            .Where(l => !l.Text.StartsWith("//") && !l.Text.StartsWith('*') && TableDdl().IsMatch(l.Text))
            .Select(l => $"{l.Path}:{l.Line}: {l.Text}")
            .ToList();

        offenders.Should().BeEmpty("table DDL belongs in SchemaEngineService (CLAUDE.md, Schema engine rules)");
    }

    private static string RepoRoot([CallerFilePath] string here = "")
    {
        var dir = new DirectoryInfo(Path.GetDirectoryName(here)!);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "src", "PowerBase.Infrastructure")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("Repository root not found from " + here);
    }
}
