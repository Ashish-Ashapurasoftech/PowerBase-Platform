using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using FluentAssertions;
using PowerBase.Application.Compute;
using PowerBase.Domain.Entities;
using PowerBase.Infrastructure.Compute;
using PowerBase.Infrastructure.Repositories;
using Xunit;

namespace PowerBase.UnitTests.Compute;

/// <summary>
/// Saving a field sends back to "not built" only the stored fields that really read it (directly or through a chain), not every formula of
/// its table. Seen on UAT: one formula save on Sessions re-queued 159 fields and their rebuilds changed 0 values.
/// </summary>
public class InvalidateFormulaReadsTests
{
    private const long Session = 41, Payment = 42;

    private static AppField F(long table, int fid, string type, string name, string? settings = null) =>
        new() { Id = table * 1000 + fid, AppTableId = table, Fid = fid, TypeCode = type, Name = name, Settings = settings };

    private static string Formula(string expression) => JsonSerializer.Serialize(new { Expression = expression, ResultType = "Text" });

    private static readonly AppField Start = F(Session, 6, "Text", "Start");
    private static readonly AppField Code = F(Session, 7, "Text", "Code");
    private static readonly AppField Reference = F(Payment, 5, "Reference", "Related Session", JsonSerializer.Serialize(new { ParentTableId = Session }));
    private static readonly AppField A = F(Session, 20, "Formula", "A", Formula("[Start] & \"x\""));
    private static readonly AppField B = F(Session, 21, "Formula", "B", Formula("[Code] & \"y\""));
    private static readonly AppField C = F(Session, 22, "Formula", "C", Formula("[A] & \"!\""));
    private static readonly AppField Bad = F(Session, 23, "Formula", "Bad", Formula("[No Such Field] & \"z\""));
    private static readonly AppField LookupOfA = F(Payment, 30, "Lookup", "Session - A",
        JsonSerializer.Serialize(new { SourceTableId = Session, ReferenceFid = 5, SourceFid = 20, SourceTypeCode = "Text" }));

    private static readonly List<AppField> All = [Start, Code, Reference, A, B, C, Bad, LookupOfA];
    private static readonly List<AppField> Stored = [A, B, C, Bad, LookupOfA];

    private static IReadOnlyList<long> StaleAfterChanging(AppField changed, bool withReads = true) =>
        MaterializedFieldStateRepository.StaleClosure(Stored, new HashSet<FieldKey> { new(changed.AppTableId, changed.Fid!.Value) },
            new HashSet<long> { changed.Id }, withReads ? MaterializedFieldStateRepository.FormulaReadsFrom(All) : null);

    [Fact]
    public void StaleClosure_ChangeOneInput_OnlyItsReadersAndTheirChainsAreStale()
    {
        StaleAfterChanging(Start).Should().BeEquivalentTo([A.Id, C.Id, LookupOfA.Id, Bad.Id]);
    }

    [Fact]
    public void StaleClosure_ChangeOtherInput_DoesNotTouchUnrelatedFormulas()
    {
        StaleAfterChanging(Code).Should().BeEquivalentTo([B.Id, Bad.Id]);
    }

    [Fact]
    public void StaleClosure_FormulaThatDoesNotCompile_StillTreatedAsReadingItsWholeTable()
    {
        StaleAfterChanging(Code).Should().Contain(Bad.Id);
    }

    [Fact]
    public void StaleClosure_ChangedFormulaItself_IsStaleWithItsReaders()
    {
        StaleAfterChanging(A).Should().BeEquivalentTo([A.Id, C.Id, LookupOfA.Id, Bad.Id]);
    }

    [Fact]
    public void StaleClosure_NoFormulaReads_FallsBackToWholeTable()
    {
        StaleAfterChanging(Code, withReads: false).Should().BeEquivalentTo([A.Id, B.Id, C.Id, Bad.Id, LookupOfA.Id]);
    }

    [Theory]
    [InlineData("{\"expression\":\"[A]\",\"resultType\":\"Text\"}", "{ \"resultType\": \"Text\", \"expression\": \"[A]\" }", true)]
    [InlineData("{\"expression\":\"[A]\"}", "{\"expression\":\"[A]\"}", true)]
    [InlineData("{\"expression\":\"[A]\"}", "{\"expression\":\"[B]\"}", false)]
    [InlineData(null, "{\"expression\":\"[A]\"}", false)]
    [InlineData(null, null, true)]
    public void SameSettings_IgnoresKeyOrderAndWhiteSpaceOnly(string? before, string? after, bool same)
    {
        AppFieldRepository.SameSettings(before, after).Should().Be(same);
    }
}
