using System.Text;
using System.Text.Json;
using FluentAssertions;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.Pipelines;
using Xunit;

namespace PowerBase.UnitTests.Pipelines;

public class UploadFileStepContractTests
{
    [Theory]
    [InlineData("https://files.example.com/report.pdf")]
    [InlineData("{\"file_transfer_handle\":\"https://files.example.com/report.pdf\"}")]
    [InlineData("{\"file\":{\"Path\":\"https://files.example.com/report.pdf\"}}")]
    public void ResolveDownloadUri_AcceptsPublicUrlsAndTransferHandles(string value)
    {
        UploadFileStepContract.ResolveDownloadSource(value)
            .Should().Be("https://files.example.com/report.pdf");
    }

    [Fact]
    public void ResolveDownloadUri_RejectsUnsupportedSources()
    {
        var action = () => UploadFileStepContract.ResolveDownloadSource("C:\\temp\\report.pdf");
        action.Should().Throw<InvalidOperationException>();
    }

    [Fact]
    public void ResolveDownloadSource_ReadsRelativePathFromStoredAttachment()
    {
        const string handle = "{\"name\":\"report.pdf\",\"path\":\"/files/report.pdf\",\"size\":123}";

        UploadFileStepContract.ResolveDownloadSource(handle).Should().Be("/files/report.pdf");
    }

    [Fact]
    public void NormalizeFileSourceToken_UsesRawAttachmentForBrowserUrlReference()
    {
        UploadFileStepContract.NormalizeFileSourceToken(
                "{{(steps.ref_lookup.fid_7 | from_json).path}}")
            .Should().Be("{{steps.ref_lookup.fid_7}}");
    }

    [Fact]
    public void NormalizeFileName_EnforcesQuickbase225CharacterLimit()
    {
        UploadFileStepContract.NormalizeFileName(new string('a', 225)).Should().HaveLength(225);

        var action = () => UploadFileStepContract.NormalizeFileName(new string('a', 226));
        action.Should().Throw<InvalidOperationException>().WithMessage("*225 characters*");
    }

    [Fact]
    public async Task ReadWithLimitAsync_RejectsFilesOverQuickbaseLimit()
    {
        using var content = new ByteArrayContent(Encoding.UTF8.GetBytes("file"));
        content.Headers.ContentLength = UploadFileStepContract.MaxFileSizeBytes + 1;
        var action = () => UploadFileStepContract.ReadWithLimitAsync(content, CancellationToken.None);
        await action.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*71 MB*");
    }

    [Fact]
    public void ResolveRecordPublicId_ReadsPipelineRecordOutputs()
    {
        var id = Guid.NewGuid();
        UploadFileStepContract.ResolveRecordPublicId(new { CreatedRecordPublicId = id })
            .Should().Be(id);
        UploadFileStepContract.ResolveRecordPublicId(new { item = new { RecordPublicId = id } })
            .Should().Be(id);
    }

    [Fact]
    public void SerializeAttachmentValue_MatchesAddRecordFileShape()
    {
        var value = UploadFileStepContract.SerializeAttachmentValue(new StoredFile
        {
            Name = "report.pdf",
            Path = "/files/report.pdf",
            Size = 123,
            ContentType = "application/pdf"
        });

        using var document = JsonDocument.Parse(value);
        var attachment = document.RootElement;
        attachment.GetProperty("name").GetString().Should().Be("report.pdf");
        attachment.GetProperty("path").GetString().Should().Be("/files/report.pdf");
        attachment.GetProperty("size").GetInt64().Should().Be(123);
        attachment.GetProperty("type").GetString().Should().Be("application/pdf");
        attachment.TryGetProperty("Path", out _).Should().BeFalse();
        attachment.TryGetProperty("ContentType", out _).Should().BeFalse();
    }
}
