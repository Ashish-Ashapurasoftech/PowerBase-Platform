using FluentAssertions;
using PowerBase.Application.Records;
using Xunit;

namespace PowerBase.UnitTests.Records;

/// <summary>The version an attachment link (…/a/r{rid}/e{fid}/v{n}) opens: v0 the current file, vN revision N.</summary>
public class RecordFileVersionsTests
{
    private const string WithRevisions = """
        {"name":"c.pdf","path":"p/c","revisionNumber":3,
         "revisions":[{"name":"a.pdf","path":"p/a","revisionNumber":1},{"name":"b.pdf","path":"p/b","revisionNumber":2}]}
        """;

    [Theory]
    [InlineData(0, "p/c")]
    [InlineData(-1, "p/c")]
    [InlineData(1, "p/a")]
    [InlineData(2, "p/b")]
    [InlineData(3, "p/c")]
    public void Pick_ReturnsTheRequestedVersion(int version, string path) =>
        RecordFileVersions.Pick(RecordFileVersions.Parse(WithRevisions), version)!.Path.Should().Be(path);

    [Fact]
    public void Pick_UnknownVersion_IsNull() =>
        RecordFileVersions.Pick(RecordFileVersions.Parse(WithRevisions), 9).Should().BeNull();

    [Fact]
    public void Pick_NoFile_IsNull()
    {
        RecordFileVersions.Pick(RecordFileVersions.Parse(null), 0).Should().BeNull();
        RecordFileVersions.Pick(RecordFileVersions.Parse(""), 0).Should().BeNull();
    }

    [Fact]
    public void FileWithoutRevisionNumbers_IsVersionOne() =>
        RecordFileVersions.Parse("""{"name":"x.txt","path":"p/x"}""").Single().Number.Should().Be(1);
}
