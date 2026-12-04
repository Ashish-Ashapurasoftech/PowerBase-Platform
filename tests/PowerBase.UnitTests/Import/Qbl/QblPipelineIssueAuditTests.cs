using System.Text;
using PowerBase.Application.Import.Qbl;
using PowerBase.Application.Import.Services;
using Xunit;
using Xunit.Abstractions;

namespace PowerBase.UnitTests.Import.Qbl;

/// <summary>Writes every issue the converter reports for the real pipeline-only export (bound to the app snapshot) to
/// %TEMP%\pipeline_issue_audit.tsv, so all gaps can be reviewed at once. Skipped when the files are not on this machine.</summary>
public class QblPipelineIssueAuditTests(ITestOutputHelper output)
{
    [Fact]
    public void RealFile_DumpEveryIssue()
    {
        if (!File.Exists(QblPipelineOnlyRealFilesTests.SNAPSHOT) || !File.Exists(QblPipelineOnlyRealFilesTests.PIPELINE_FILE)) return;
        var content = File.ReadAllText(QblPipelineOnlyRealFilesTests.PIPELINE_FILE);
        var binding = QblPipelineOnlyBinder.Bind(content, QblPipelineOnlyRealFilesTests.SnapshotApps());
        var pipelines = QblPipelineConverter.ConvertAll(QblSerializer.Deserialize(binding.Content), binding.Content, skipStepsWithUnmatchedTable: true);
        var (kept, _) = PipelineOnlyImportService.SplitByApp(pipelines, binding.Apps.Select(a => a.AppRef).ToList());
        var sb = new StringBuilder();
        foreach (var p in kept)
            foreach (var i in p.Issues)
                sb.Append(p.Name.Replace('\t', ' ')).Append('\t').Append(i.StepId).Append('\t').Append(i.Code).Append('\t').Append(i.Message.Replace('\n', ' ')).AppendLine();
        File.WriteAllText(Path.Combine(Path.GetTempPath(), "pipeline_issue_audit.tsv"), sb.ToString());
        output.WriteLine($"pipelines={kept.Count} issues={kept.Sum(p => p.Issues.Count)}");
    }
}
