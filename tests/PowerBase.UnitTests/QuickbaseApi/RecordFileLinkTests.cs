using FluentAssertions;
using PowerBase.API.QuickbaseApi.Xml;
using Xunit;

namespace PowerBase.UnitTests.QuickbaseApi;

/// <summary>The API's own attachment link — {api}/up/{Dbid()}/a/r{rid}/e{fid}/v{version}?usertoken=… — for programs that download
/// the file (on the frontend site an HttpClient only gets the page).</summary>
public class RecordFileLinkTests
{
    private const string Table = "7c6bc968-29ec-f111-91f2-0022487beb11";

    [Fact]
    public void ReadsTheLinkParts() =>
        RecordFileLinkController.Parse(Table, "r1", "e26", "v0").Should().Be((Guid.Parse(Table), 1L, 26L, 0));

    [Theory]
    [InlineData("R15", "E7", "V3", 15, 7, 3)]
    [InlineData("r2", "e14", "v1", 2, 14, 1)]
    public void AnyLetterCase(string rid, string fid, string version, long r, long f, int v) =>
        RecordFileLinkController.Parse(Table, rid, fid, version).Should().Be((Guid.Parse(Table), r, f, v));

    [Theory]
    [InlineData("bwjam8hna", "r1", "e26", "v0")]   // a Quickbase table id: links use Dbid()
    [InlineData(Table, "1", "e26", "v0")]
    [InlineData(Table, "r0", "e26", "v0")]
    [InlineData(Table, "r1", "26", "v0")]
    [InlineData(Table, "r1", "e26", "latest")]
    [InlineData(Table, "r-1", "e26", "v0")]
    [InlineData(Table, "r", "e26", "v0")]
    public void NotALink_IsNull(string table, string rid, string fid, string version) =>
        RecordFileLinkController.Parse(table, rid, fid, version).Should().BeNull();
}
