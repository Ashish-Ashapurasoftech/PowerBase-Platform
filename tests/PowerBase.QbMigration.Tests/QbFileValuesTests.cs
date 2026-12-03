using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using PowerBase.Application.QbMigration;
using PowerBase.Application.Records;
using PowerBase.Domain.Entities;
using PowerBase.Infrastructure.QbMigration;

namespace PowerBase.QbMigration.Tests;

public class QbFileValuesTests
{
    private static JsonElement Qb(string json) => JsonDocument.Parse(json).RootElement.Clone();

    private const string ThreeVersions = """
        {"url": "/files/bt1/7/12/3", "versions": [
          {"versionNumber": 3, "fileName": "c.pdf", "uploaded": "2024-03-01T10:00:00Z", "creator": {"name": "Ann Lee", "email": "ann@x.com", "id": "1", "userName": "ann"}},
          {"versionNumber": 1, "fileName": "a.pdf", "uploaded": "2024-01-01T10:00:00Z", "creator": {"name": "Bob", "email": "bob@x.com"}},
          {"versionNumber": 2, "fileName": "b.docx", "uploaded": "2024-02-01T10:00:00.000Z", "creator": {"email": "cy@x.com"}}
        ]}
        """;

    private static List<QbUploadedFileVersion> Uploaded(IReadOnlyList<QbFileVersion> versions) =>
        versions.Select(v => new QbUploadedFileVersion(v, v.FileName, $"https://blob/{v.Number}.bin", 100 + v.Number, QbFileValues.ContentType(v.FileName))).ToList();

    [Fact]
    public void Versions_ReadsQuickBaseValue_OldestFirst()
    {
        var versions = QbFileValues.Versions(Qb(ThreeVersions));
        versions.Select(v => v.Number).Should().Equal(1, 2, 3);
        versions[0].Should().Be(new QbFileVersion(1, "a.pdf", new DateTime(2024, 1, 1, 10, 0, 0, DateTimeKind.Utc), "Bob"));
        versions[1].Creator.Should().Be("cy@x.com");
        versions[2].Creator.Should().Be("Ann Lee");
        versions[2].UploadedUtc!.Value.Kind.Should().Be(DateTimeKind.Utc);
    }

    [Theory]
    [InlineData("""{"url": "", "versions": []}""")]
    [InlineData("""{"url": ""}""")]
    [InlineData("\"\"")]
    [InlineData("null")]
    public void Versions_NoFile_IsEmpty(string json) => QbFileValues.Versions(Qb(json)).Should().BeEmpty();

    [Fact]
    public void Versions_FileNameWithFolder_KeepsOnlyTheName() =>
        QbFileValues.Versions(Qb("""{"versions":[{"versionNumber":1,"fileName":"../x/evil.txt"}]}"""))[0].FileName.Should().Be("evil.txt");

    [Fact]
    public void Build_MapsVersionsToCurrentAndRevisions_InPowerBaseShape()
    {
        var versions = QbFileValues.Versions(Qb(ThreeVersions));
        var json = QbFileValues.Build(Uploaded(versions), v => $"rev{v.Number}");
        var root = JsonNode.Parse(json)!.AsObject();

        root["name"]!.GetValue<string>().Should().Be("c.pdf");
        root["path"]!.GetValue<string>().Should().Be("https://blob/3.bin");
        root["size"]!.GetValue<long>().Should().Be(103);
        root["type"]!.GetValue<string>().Should().Be("application/pdf");
        root["uploadedOn"]!.GetValue<DateTime>().Should().Be(new DateTime(2024, 3, 1, 10, 0, 0, DateTimeKind.Utc));
        root["uploadedBy"]!.GetValue<string>().Should().Be("Ann Lee");
        root["revisionId"]!.GetValue<string>().Should().Be("rev3");
        root["revisionNumber"]!.GetValue<int>().Should().Be(3);
        root["revisionSequence"]!.GetValue<int>().Should().Be(3);

        var revisions = root["revisions"]!.AsArray().Select(r => r!.AsObject()).ToList();
        revisions.Select(r => r["name"]!.GetValue<string>()).Should().Equal("a.pdf", "b.docx");
        revisions.Select(r => r["revisionNumber"]!.GetValue<int>()).Should().Equal(1, 2);
        revisions[0]["replacedOn"]!.GetValue<DateTime>().Should().Be(new DateTime(2024, 2, 1, 10, 0, 0, DateTimeKind.Utc));
        revisions[1]["replacedOn"]!.GetValue<DateTime>().Should().Be(new DateTime(2024, 3, 1, 10, 0, 0, DateTimeKind.Utc));
        revisions[1]["type"]!.GetValue<string>().Should().Be("application/vnd.openxmlformats-officedocument.wordprocessingml.document");
        revisions.Should().OnlyContain(r => r["revisions"] == null && r["revisionSequence"] == null);
    }

    [Fact]
    public void Build_OneVersion_HasNoRevisions()
    {
        var v = new QbFileVersion(1, "x.png", null, null);
        var root = JsonNode.Parse(QbFileValues.Build(Uploaded([v]), _ => "r"))!.AsObject();
        root.ContainsKey("revisions").Should().BeFalse();
        root.ContainsKey("uploadedOn").Should().BeFalse();
        root.ContainsKey("uploadedBy").Should().BeFalse();
        root["revisionSequence"]!.GetValue<int>().Should().Be(1);
    }

    [Fact]
    public void Build_IsReadByPowerBaseLikeItsOwnValue()
    {
        var json = QbFileValues.Build(Uploaded(QbFileValues.Versions(Qb(ThreeVersions))), v => $"rev{v.Number}");
        // PowerBase's own contract sees every version, and its next upload appends a revision after ours.
        FileReservationContract.AllPaths(json).Should().Equal("https://blob/3.bin", "https://blob/1.bin", "https://blob/2.bin");
        var next = FileReservationContract.PreserveReservation(json, """{"name":"d.pdf","path":"https://blob/4.bin","size":5,"type":"application/pdf"}""",
            "Someone", new DateTime(2024, 4, 1, 0, 0, 0, DateTimeKind.Utc), revisionLimit: 100)!.ToString()!;
        var root = JsonNode.Parse(next)!.AsObject();
        root["revisionNumber"]!.GetValue<int>().Should().Be(4);
        root["revisions"]!.AsArray().Select(r => r!["name"]!.GetValue<string>()).Should().Equal("a.pdf", "b.docx", "c.pdf");
    }

    [Fact]
    public void Keep_TakesTheNewestVersionsUpToTheLimit()
    {
        var versions = QbFileValues.Versions(Qb(ThreeVersions));
        QbFileValues.Keep(versions, 2).Select(v => v.Number).Should().Equal(2, 3);
        QbFileValues.Keep(versions, 3).Should().BeSameAs(versions);
        QbFileValues.Keep(versions, 1).Single().Number.Should().Be(3);
    }

    [Theory]
    [InlineData(null, 3)]
    [InlineData("", 3)]
    [InlineData("""{"revisionLimit": 5}""", 5)]
    [InlineData("""{"RevisionLimit": 0}""", 1)]
    [InlineData("""{"revisionLimit": 500}""", 100)]
    [InlineData("""{"keepAllRevisions": true, "revisionLimit": 2}""", 100)]
    [InlineData("not json", 3)]
    public void RevisionLimit_ReadsFieldSettingsLikePowerBase(string? settings, int expected) =>
        QbFileValues.RevisionLimit(settings).Should().Be(expected);

    [Fact]
    public void Decide_EmptyField_Copies()
    {
        var versions = QbFileValues.Versions(Qb(ThreeVersions));
        QbFileValues.Decide(null, versions).Should().Be(QbFileDecision.Copy);
        QbFileValues.Decide("  ", versions).Should().Be(QbFileDecision.Copy);
    }

    [Fact]
    public void Decide_SameVersionsAlreadyWritten_Skips()
    {
        var versions = QbFileValues.Versions(Qb(ThreeVersions));
        var written = QbFileValues.Build(Uploaded(versions), v => $"rev{v.Number}");
        QbFileValues.Decide(written, versions).Should().Be(QbFileDecision.AlreadyCopied);
        QbFileValues.Decide($"[{written}]", versions).Should().Be(QbFileDecision.AlreadyCopied);
    }

    [Fact]
    public void Decide_NewVersionInQuickBase_IsAConflict()
    {
        var versions = QbFileValues.Versions(Qb(ThreeVersions));
        var written = QbFileValues.Build(Uploaded(versions.Take(2).ToList()), v => $"rev{v.Number}");
        QbFileValues.Decide(written, versions).Should().Be(QbFileDecision.Conflict);
    }

    [Fact]
    public void Decide_DifferentNameOrDateOrMissingFile_IsAConflict()
    {
        var versions = QbFileValues.Versions(Qb(ThreeVersions));
        string With(Action<JsonObject> change)
        {
            var root = JsonNode.Parse(QbFileValues.Build(Uploaded(versions), v => $"rev{v.Number}"))!.AsObject();
            change(root);
            return root.ToJsonString();
        }
        QbFileValues.Decide(With(r => r["name"] = "other.pdf"), versions).Should().Be(QbFileDecision.Conflict);
        QbFileValues.Decide(With(r => r["uploadedOn"] = new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc)), versions).Should().Be(QbFileDecision.Conflict);
        QbFileValues.Decide(With(r => r["size"] = 0), versions).Should().Be(QbFileDecision.Conflict);
        QbFileValues.Decide(With(r => r.Remove("path")), versions).Should().Be(QbFileDecision.Conflict);
        QbFileValues.Decide(With(r => r["revisions"]![0]!["name"] = "z.pdf"), versions).Should().Be(QbFileDecision.Conflict);
        QbFileValues.Decide("not json", versions).Should().Be(QbFileDecision.Conflict);
    }

    [Fact]
    public void Decide_UploadTimeWithinASecond_StillTheSame()
    {
        var versions = QbFileValues.Versions(Qb("""{"versions":[{"versionNumber":1,"fileName":"a.txt","uploaded":"2024-01-01T10:00:00.400Z"}]}"""));
        var written = QbFileValues.Build(Uploaded(versions), _ => "r");
        var stored = JsonNode.Parse(written)!.AsObject();
        stored["uploadedOn"] = "2024-01-01T10:00:00Z";
        QbFileValues.Decide(stored.ToJsonString(), versions).Should().Be(QbFileDecision.AlreadyCopied);
    }

    [Theory]
    [InlineData("Scan.PDF", "application/pdf")]
    [InlineData("photo.JPEG", "image/jpeg")]
    [InlineData("noext", "application/octet-stream")]
    [InlineData("data.xyz", "application/octet-stream")]
    public void ContentType_ByExtension(string name, string type) => QbFileValues.ContentType(name).Should().Be(type);

    [Fact]
    public void RevisionId_IsStableAndDistinctPerVersion()
    {
        QbmFileMigrator.RevisionId(5, 12, 7, 1).Should().Be(QbmFileMigrator.RevisionId(5, 12, 7, 1)).And.HaveLength(32);
        QbmFileMigrator.RevisionId(5, 12, 7, 1).Should().NotBe(QbmFileMigrator.RevisionId(5, 12, 7, 2));
        QbmFileMigrator.RevisionId(5, 12, 7, 1).Should().NotBe(QbmFileMigrator.RevisionId(5, 13, 7, 1));
    }

    [Fact]
    public void StatusOf_ReportsTheHttpStatusOfQuickBaseAndPowerBaseFailures()
    {
        QbmFileMigrator.StatusOf(new HttpRequestException("x", null, System.Net.HttpStatusCode.BadGateway)).Should().Be(502);
        QbmFileMigrator.StatusOf(new QuickBaseRequestException(404, "x")).Should().Be(404);
        QbmFileMigrator.StatusOf(new HttpRequestException("connection reset")).Should().BeNull();
    }

    [Fact]
    public void DefaultMaxUploadBytes_StaysUnderKestrelsDefaultRequestLimit() =>
        QbmFileMigrator.DefaultMaxUploadBytes.Should().BeLessThan(30_000_000).And.BeGreaterThan(29_000_000);

    [Fact]
    public void DecodeFile_ReadsQuickBaseBase64()
    {
        QuickBaseHttpClient.DecodeFile(" aGVsbG8= \n").Should().Equal("hello"u8.ToArray());
        QuickBaseHttpClient.DecodeFile("\"aGk=\"").Should().Equal("hi"u8.ToArray());
        FluentActions.Invoking(() => QuickBaseHttpClient.DecodeFile("not base64!")).Should().Throw<QuickBaseRequestException>();
    }

    [Fact]
    public void Map_FileFieldWithPowerBaseFileField_IsCopiedByTheFilesCommand()
    {
        var qb = new List<QbField> { new(3, "Record ID#", "recordid", null, []), new(12, "Doc", "file", null, []), new(13, "Other", "file", null, []) };
        var pb = new List<AppField>
        {
            new() { Fid = 3, TypeCode = "Number", Name = "Record ID#", IsSystem = true },
            new() { Fid = 12, TypeCode = "File", Name = "Doc" },
        };
        var mappings = QbFieldMapper.Map(qb, pb);
        QbFieldMapper.FileFields(mappings).Select(m => m.Qb.Id).Should().Equal(12);
        mappings.Single(m => m.Qb.Id == 12).Reason.Should().Be(QbFieldMapper.FilesCommandReason);
        QbFieldMapper.IsLoadable(mappings).Should().BeTrue();
    }
}
