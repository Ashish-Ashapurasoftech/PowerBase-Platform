using FluentAssertions;
using NSubstitute;
using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.FieldReferences;
using PowerBase.Application.Forms;
using PowerBase.Application.Forms.Commands.DuplicateForm;
using PowerBase.Domain.Constants;
using PowerBase.Domain.Entities;
using Xunit;

namespace PowerBase.UnitTests.Forms;

/// <summary>Feedback 6 Dec: copying a form must copy its rules, pointed at the copy's own layout.</summary>
public class DuplicateFormRulesTests
{
    private static readonly Guid OldSection = Guid.NewGuid(), NewSection = Guid.NewGuid();
    private static readonly Guid OldBlock = Guid.NewGuid(), NewBlock = Guid.NewGuid();
    private static readonly Guid OldElement = Guid.NewGuid(), NewElement = Guid.NewGuid();
    private static readonly Guid OldPage = Guid.NewGuid(), NewPage = Guid.NewGuid();

    private static FormCopyIdMap Map()
    {
        var map = new FormCopyIdMap();
        map.Sections[OldSection] = NewSection; map.SectionIds[11] = NewSection;
        map.Blocks[OldBlock] = NewBlock; map.BlockIds[22] = NewBlock;
        map.Elements[OldElement] = NewElement; map.ElementIds[33] = NewElement;
        map.Pages[OldPage] = NewPage;
        return map;
    }

    // ── FormCopyIdMap.Remap ───────────────────────────────────────────────

    [Fact]
    public void Remap_points_every_layout_target_at_the_copy_and_drops_the_old_numeric_ids()
    {
        var original = new FormRuleAction
        {
            ActionType = "Show", TargetType = "Section",
            TargetSectionId = 11, TargetSectionPublicId = OldSection,
            TargetBlockId = 22, TargetBlockPublicId = OldBlock,
            TargetElementId = 33, TargetElementPublicId = OldElement,
            TargetPagePublicId = OldPage,
        };

        var copy = Map().Remap(original);

        copy.TargetSectionPublicId.Should().Be(NewSection);
        copy.TargetBlockPublicId.Should().Be(NewBlock);
        copy.TargetElementPublicId.Should().Be(NewElement);
        copy.TargetPagePublicId.Should().Be(NewPage);
        copy.TargetSectionId.Should().BeNull("the numeric id is resolved from the new GUID on insert");
        copy.TargetBlockId.Should().BeNull();
        copy.TargetElementId.Should().BeNull();
        original.TargetSectionPublicId.Should().Be(OldSection, "the original rule is left untouched");
    }

    [Fact]
    public void Remap_uses_the_numeric_id_when_an_older_rule_has_no_guid()
    {
        var copy = Map().Remap(new FormRuleAction { ActionType = "Hide", TargetType = "Field", TargetElementId = 33 });

        copy.TargetElementPublicId.Should().Be(NewElement);
        copy.TargetElementId.Should().BeNull();
    }

    [Fact]
    public void Remap_keeps_a_target_that_is_no_longer_on_the_original_form_as_it_was()
    {
        var gone = Guid.NewGuid();
        var copy = Map().Remap(new FormRuleAction { ActionType = "Show", TargetType = "Section", TargetSectionPublicId = gone, TargetSectionId = 11 });

        copy.TargetSectionPublicId.Should().Be(gone, "the GUID decides; it doesn't fall back to the numeric id");
        copy.TargetSectionId.Should().Be(11);
    }

    [Fact]
    public void Remap_keeps_fields_values_and_messages_as_they_are()
    {
        var original = new FormRuleAction
        {
            ActionType = "ChangeValue", TargetType = "Field", TargetFieldId = 7, TargetElementPublicId = OldElement,
            ActionValue = "Done", RunOnceOnActivation = true, IsExpressionValue = true, ValueSource = "Field", SourceFieldId = 9,
            MessageType = "Modal", MessageSeverity = "Error", DisplayOrder = 3,
        };

        var copy = Map().Remap(original);

        copy.Should().BeEquivalentTo(original, o => o
            .Excluding(a => a.TargetElementPublicId).Excluding(a => a.TargetElementId));
        copy.TargetElementPublicId.Should().Be(NewElement);
    }

    // ── DuplicateFormCommandHandler ──────────────────────────────────────

    private readonly IFormRepository _formRepo = Substitute.For<IFormRepository>();
    private readonly IFormRuleRepository _ruleRepo = Substitute.For<IFormRuleRepository>();
    private readonly IQueryContext _queryContext = Substitute.For<IQueryContext>();
    private readonly IAuditRepository _auditRepo = Substitute.For<IAuditRepository>();
    private readonly IFieldReferenceIndexer _indexer = Substitute.For<IFieldReferenceIndexer>();

    private static readonly Guid SourcePublicId = Guid.NewGuid(), CopyPublicId = Guid.NewGuid();

    private DuplicateFormCommandHandler Sut(FormCopyIdMap map, params FormRule[] rules)
    {
        _queryContext.UserId.Returns(5);
        _formRepo.GetByPublicIdAsync(SourcePublicId, Arg.Any<CancellationToken>())
            .Returns(new Form { Id = 1, PublicId = SourcePublicId, AppTableId = 10, Name = "Live: Main Form" });
        _formRepo.GetByPublicIdAsync(CopyPublicId, Arg.Any<CancellationToken>())
            .Returns(new Form { Id = 2, PublicId = CopyPublicId, AppTableId = 10, Name = "Live: Main Form (copy)" });
        _formRepo.DuplicateAsync(SourcePublicId, "Live: Main Form (copy)", 5, Arg.Any<CancellationToken>())
            .Returns((2L, CopyPublicId, map));
        _ruleRepo.ListByFormAsync(1, Arg.Any<CancellationToken>()).Returns(rules);
        var next = 100L;
        _ruleRepo.CopyToFormAsync(Arg.Any<FormRule>(), Arg.Any<long>(), Arg.Any<FormCopyIdMap>(), Arg.Any<long>(), Arg.Any<CancellationToken>())
            .Returns(_ => (next++, Guid.NewGuid()));
        return new DuplicateFormCommandHandler(_formRepo, _ruleRepo, _queryContext, _auditRepo, _indexer);
    }

    [Fact]
    public async Task Copying_a_form_copies_each_of_its_rules_in_order_onto_the_copy()
    {
        var map = Map();
        var first = new FormRule { Id = 1, Name = "Show Group Session Details", IsActive = true };
        var second = new FormRule { Id = 2, Name = "Abort save outside hours", IsActive = false };

        var result = await Sut(map, first, second).HandleAsync(new DuplicateFormCommand(SourcePublicId));

        result.Name.Should().Be("Live: Main Form (copy)");
        Received.InOrder(() =>
        {
            _ruleRepo.CopyToFormAsync(first, 2, map, 5, Arg.Any<CancellationToken>());
            _ruleRepo.CopyToFormAsync(second, 2, map, 5, Arg.Any<CancellationToken>());
        });
        await _auditRepo.Received(2).LogActivityAsync(AuditActions.Created, AuditEntityTypes.FormRule, Arg.Any<string>(),
            Arg.Any<string?>(), Arg.Any<long?>(), Arg.Any<string?>(), Arg.Any<string?>(), Arg.Any<CancellationToken>(), 10, Arg.Any<long?>());
        await _indexer.Received(2).ReindexFormRuleAsync(Arg.Any<Guid>(), Arg.Any<CancellationToken>());
        await _indexer.Received(1).ReindexFormAsync(CopyPublicId, Arg.Any<CancellationToken>());
    }

    [Fact]
    public async Task Copying_a_form_without_rules_copies_no_rules()
    {
        await Sut(Map()).HandleAsync(new DuplicateFormCommand(SourcePublicId));

        await _ruleRepo.DidNotReceiveWithAnyArgs().CopyToFormAsync(default!, default, default!, default, default);
        await _indexer.Received(1).ReindexFormAsync(CopyPublicId, Arg.Any<CancellationToken>());
    }
}
