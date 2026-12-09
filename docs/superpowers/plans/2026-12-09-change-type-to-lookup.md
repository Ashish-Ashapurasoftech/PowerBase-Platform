# Change Type → Lookup Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** A regular field (stored or formula) on a child table can change type to a Lookup of the same type, choosing the reference field and a same-type parent field on the Change Type page; the field keeps its id/fid.

**Architecture:** A new conversion kind `ToLookup` in the existing Change Type module, built like `ToReportLink` (request carries the target; column dropped; settings from the request). New logic lives in new files (`LookupTargetSources`, `LookupTargetBuilder`, `GetLookupTargetOptionsQueryHandler`); existing Change Type files only get wiring. Shared relationship/lookup helpers are called, never edited.

**Tech Stack:** .NET 8 (xUnit, FluentAssertions, NSubstitute), Angular (Jasmine/Karma).

**Spec:** `docs/superpowers/specs/2026-12-09-change-type-to-lookup-design.md`

## Global Constraints

- Backend `C:\PowerBase Dev`, frontend `C:\PB-Frontend\PB-Frontend`, branch `prashantrai` in both.
- Build/test backend: `dotnet test tests/PowerBase.UnitTests -c Release -p:BundledNETCoreAppPackageVersion=8.0.17 --artifacts-path C:\Users\lenovo\AppData\Local\Temp\claude\d152d8902bddf294\f341b518-d2af-4708-adef-03f6427fba89\scratchpad\art` (add `--filter` per task).
- Frontend: `npx ng test --watch=false --include=<spec>`; type check `npx tsc --noEmit -p tsconfig.app.json`.
- Do NOT edit shared code: `LookupChain`, `LookupSourceCompatibility`, `LookupSourceRules`, `ReferenceLinkState`, `RelationshipFieldFactory`, `FieldValueTypes`, `SummaryLookupSources`, `AddLookupFieldsCommandHandler`, `UpdateLookupSourceCommandHandler`, `GetLookupSourceOptionsQueryHandler`, the formula engine. If an edit seems unavoidable, STOP and report.
- **No git commit/push** (user rule). Replace every "Commit" step with "leave uncommitted". Never touch `appsettings*.json`.
- Same type only: value field compatible by `LookupSourceCompatibility.IsCompatible(FieldValueTypes.Of(field), resultType)`; the lookup takes the source's types from `LookupChain.ResolveForNewLookupAsync`.
- Encrypted sources/fields allowed (same as Add Lookup).
- Target type code is `"Lookup"`; kind name `ToLookup`; data loss `Destructive`.
- Popup copy (exact): `Changing this field to a lookup replaces its values with each record's {ValueField} from the {Parent} table, and the field can no longer be edited. Its current values can't be brought back.` Extra line when usage lists forms/rules/imports/flows: `Forms, rules, imports and flows that fill in this field will no longer change it.`

## Review Focus

1. Request target pointing at a relationship where this table is the **parent**, or an **unlinked** reference, or another table's relationship → 400, nothing changes (Task 3 tests).
2. Value field of another type (Text field → Numeric parent field) sent by a hand-made request → 400 (Task 3 test).
3. A field that is a relationship key / unique-locked / a reference / a Summary or Report Link → "Lookup" never allowed (Task 1 tests).
4. A field that lookups in grandchild tables already read → chain over `LookupChain.MaxLength` blocked; within the cap allowed and their stored type refreshed (Task 3 tests).
5. Existing targets for ordinary fields unchanged when no relationship exists (Task 1 regression test: target list identical to before for a Text field with no relationships).

---

### Task 1: Matrix, constraints and target list

**Files:**
- Modify: `src/PowerBase.Application/Fields/TypeConversion/ConversionCheck.cs` (enum + constraints record)
- Modify: `src/PowerBase.Application/Fields/TypeConversion/FieldTypeConversionMatrix.cs`
- Create: `src/PowerBase.Application/Fields/TypeConversion/LookupTargetSources.cs`
- Modify: `src/PowerBase.Application/Fields/TypeConversion/FieldTypeChangeAnalyzer.cs` (`GetConstraintsAsync` only)
- Test: `tests/PowerBase.UnitTests/Fields/TypeConversion/LookupTargetMatrixTests.cs`, `LookupTargetSourcesTests.cs`

**Interfaces:**
- Produces: `ConversionKind.ToLookup`; `FieldTypeConversionMatrix.LookupTypeCode = "Lookup"` (in `AllSupportedTypes`, last);
  `FieldConversionConstraints` gains `bool CanBecomeLookup = false, string? LookupBlockedReason = null` (appended, defaults keep every existing call site unchanged);
  `public static class LookupTargetSources` with
  `Task<IReadOnlyList<LookupReferenceOption>> ListAsync(AppTable table, AppField field, IRelationshipRepository rels, IAppTableRepository tables, IAppFieldRepository fields, CancellationToken ct)` (reuses `Relationships.Queries.LookupReferenceOption` / `LookupValueFieldOption` records) and
  `Task<FieldConversionConstraints> ApplyAsync(FieldConversionConstraints c, AppTable table, AppField field, IRelationshipRepository rels, IAppTableRepository tables, IAppFieldRepository fields, CancellationToken ct)`.

- [ ] **Step 1: Write failing matrix tests** (`LookupTargetMatrixTests`):
  - `Text_ToLookup_AllowedWhenCanBecomeLookup` → `Check("Text","Lookup", new(CanBecomeLookup: true))` is allowed, Kind `ToLookup`, Loss `Destructive`.
  - `Formula_Text_ToLookup_Allowed` (same, source `Formula_Text`).
  - `ToLookup_BlockedWithoutSources` → `Check("Text","Lookup")` blocked; reason = `LookupTargetSources.NoRelationshipMessage` when `LookupBlockedReason` is null, else that reason.
  - `ToLookup_Blocked_ForKey` (`IsRelationshipKey: true, CanBecomeLookup: true`) reason `"This field is a relationship key; it can't become a lookup."`; `ToLookup_Blocked_ForUniqueLocked` reason `UniqueBlockedMessage` text.
  - `ToLookup_Blocked_ForRoles`: Role Reference / UnlinkedReference → `"A relationship's reference field can't become a lookup."`; Role Summary / ReportLink → `"A summary or report link field can't become a lookup."`; Role Lookup → `"The field already has this type."`.
  - `ToLookup_Blocked_ForSystemAndMultiSelect` (existing messages).
  - `TargetList_ForPlainTextWithoutRelationships_Unchanged`: `GetFieldTypeChangeTargetsQueryHandler.BuildTargets("Text", FieldConversionConstraints.None, catalog)` has no `"Lookup"` entry and equals the list built before this change (assert the codes list literally).
- [ ] **Step 2: Run** `--filter LookupTargetMatrixTests` → fails to compile (`ToLookup` missing).
- [ ] **Step 3: Implement.** Enum value with a summary line; constraints params; in `Check`, handle `targetTypeCode == LookupTypeCode` right after the system/Multi-select checks and **before** the role routing, in the order of the tests above (role → unsupported source → key → unique-locked → `!CanBecomeLookup` → allowed). `BuildTargets` needs no change (blocked targets already hidden for non-reference roles; for references "Lookup" shows greyed with its reason, as Quickbase lists it).
- [ ] **Step 4: Run** → pass. Run the whole `Fields.TypeConversion` namespace → only failures are tests asserting `AllSupportedTypes` count/order; update those expectations to include `"Lookup"` last and nothing else.
- [ ] **Step 5: Write failing tests for `LookupTargetSources`** (`LookupTargetSourcesTests`, NSubstitute repos like `ReportLinkTargetTests`):
  - `ListsLinkedChildRelationships_WithSameTypeValueFields`: child table with relationship (ChildTableId = table) whose reference is linked; parent fields Text(6), TextMultiLine(7), Number(8), deleted Text(9), ReportLink(10) → for a Text field, ValueFields fids `[6,7]`.
  - `NumericField_GetsNumericSourcesOnly` → `[8]`.
  - `SkipsParentSideRelationships` and `SkipsUnlinkedReference` (reference field TypeCode not `Reference`) → empty.
  - `ApplyAsync_SetsCanBecomeLookup` true when any ValueFields; false with `LookupBlockedReason = NoRelationshipMessage` ("This table isn't the child of a linked relationship, so there is nothing to look up.") when no relationship; `NoSameTypeFieldMessage` ("No field of the same type on a parent table to look up.") when relationships exist but no compatible field.
  - `ApplyAsync_LeavesRoleFieldsAlone`: Role ≠ None → constraints returned unchanged (no repo calls needed).
- [ ] **Step 6: Implement `LookupTargetSources`.** Option building mirrors `GetLookupSourceOptionsQueryHandler` (read it): child relationships via `ListByChildTableAsync`, `ReferenceLinkState.IsLinked`, `LookupSourceCompatibility.CanBeSource`, result type via `FieldValueTypes.OfLookupSource`, compatibility via `IsCompatible(FieldValueTypes.Of(field), resultType)`; exclude sources where `LookupSourceRules.ChainReachesAsync(source, field.Id, …)`. Call `ApplyAsync` at the end of `FieldTypeChangeAnalyzer.GetConstraintsAsync` (one line), only when `constraints.Role == RelationshipRole.None && !field.IsSystem`.
- [ ] **Step 7: Run** both test classes + `FieldTypeChangeTargetsTests` → pass. Leave uncommitted.

### Task 2: Options endpoint

**Files:**
- Create: `src/PowerBase.Application/Fields/TypeConversion/GetLookupTargetOptionsQueryHandler.cs`
- Modify: `src/PowerBase.API/Controllers/FieldTypeConversionController.cs`, `src/PowerBase.API/Program.cs` (one `AddScoped` line next to line 366)
- Test: `tests/PowerBase.UnitTests/Fields/TypeConversion/GetLookupTargetOptionsTests.cs`

**Interfaces:**
- Consumes: `LookupTargetSources.ListAsync` (Task 1), `FieldTypeChangePlanner.LoadFieldAsync(tablePublicId, fieldPublicId, ct)`.
- Produces: `public sealed record LookupTargetOptionsDto(string FieldValueTypeCode, IReadOnlyList<LookupReferenceOption> References)`; `GetLookupTargetOptionsQueryHandler.HandleAsync(Guid tablePublicId, Guid fieldPublicId, CancellationToken ct)`; route `GET tables/{tableId:guid}/fields/{publicId:guid}/change-type/lookup-target-options`, permission `FieldsUpdate` (same attributes as `Targets`).

- [ ] **Step 1: Failing tests:** `ReturnsReferencesFromLookupTargetSources` (one relationship, ValueFields `[6]`, `FieldValueTypeCode == "Text"`); `RoleField_ReturnsEmpty` (a Reference field → no references).
- [ ] **Step 2: Run** → fails. **Step 3: Implement** handler + controller action + DI line. **Step 4: Run** → pass; `dotnet build src/PowerBase.API -c Release -p:BundledNETCoreAppPackageVersion=8.0.17 --artifacts-path <scratch>\art` succeeds. Leave uncommitted.

### Task 3: Apply and preview (backend)

**Files:**
- Create: `src/PowerBase.Application/Fields/TypeConversion/LookupTargetBuilder.cs`
- Modify: `ChangeFieldTypeCommandHandler.cs` (command record, settings branch, kind switch, flags), `PreviewFieldTypeChangeQueryHandler.cs` (query record + warning), `FieldTypeChangeAnalyzer.cs` (encryption skip + 5.5 blockers), `FieldTypeChangePlanner.cs` only if needed to pass the target; API `FieldTypeConversionRequests.cs` + controller (pass `LookupTarget` on both preview and change).
- Test: `tests/PowerBase.UnitTests/Fields/TypeConversion/LookupTargetApplyTests.cs`

**Interfaces:**
- Produces: `public sealed record LookupTargetDto(Guid RelationshipPublicId, int SourceFid)`; `ChangeFieldTypeCommand` and `PreviewFieldTypeChangeQuery` gain trailing optional `LookupTargetDto? LookupTarget = null`; request classes gain `LookupTargetDto? LookupTarget`;
  `public sealed class LookupTargetBuilder` with `Task<(string SettingsJson, Relationship Relationship, AppTable Parent, AppField Source)> BuildAsync(AppTable table, AppField field, LookupTargetDto? target, CancellationToken ct)` (throws `ValidationException` keyed `"lookupTarget"`).

- [ ] **Step 1: Failing tests** (`LookupTargetApplyTests`, set up like `ReportLinkTargetTests`):
  - `Builder_RejectsMissingTarget` ("Choose the reference field and the field to look up."), `Builder_RejectsParentSideRelationship`, `Builder_RejectsUnlinkedRelationship` (`ReferenceLinkState.UnlinkedMessage`), `Builder_RejectsOtherTypeSource` (Text field, Number source → message names both types), `Builder_RejectsDeletedOrReportLinkSource`, `Builder_RejectsLoop` (source chain reaches the field).
  - `Builder_BuildsSettingsLikeAddLookup`: settings JSON deserialises to `LookupSettings { RelationshipId, ReferenceFid, SourceTableId, SourceFid, SourceTypeCode, ResultTypeCode }` equal to `ResolveForNewLookupAsync` output.
  - `Apply_StoredField_DropsColumn_SetsLookup`: `_columns.DropAsync` called once with metadata TypeCode `"Lookup"`, `IsUnique == false`, `IsRequired == false`, `DefaultValue == null`, settings = builder JSON; result `NewTypeCode == "Lookup"`.
  - `Apply_FormulaField_MetadataOnly`: `DropAsync` not called; metadata applied.
  - `Apply_WritesAudit` naming "to Lookup"; `Apply_RefreshesSearch_WhenSearchable`.
  - `Analyzer_SkipsEncryptionCheck_ForToLookup` (`GetEncryptionBlockerAsync` not called).
  - `Analyzer_BlocksReportLinkMatchingOnField` ("{n} report link(s) match on this field: change them before it becomes a lookup.") when a ReportLink field's settings use this field's fid as source or target field.
  - `Analyzer_BlocksChainOverCap`: lookups reading the field + source chain so total length > `LookupChain.MaxLength` → blocker; within cap → no blocker and `LookupUpdates` listed.
  - `Analyzer_BlocksUnreadableSummary`: a summary over the field whose new lookup would not be `SummaryLookupSources.IsReadable` → blocker.
  - `Preview_WithTarget_ReturnsWarning_NoAfterSamples` (exact popup copy with value field label and parent table name; Samples' `After` all null); `Preview_WithoutTarget_ForLookup_Blocks` ("Choose the reference field and the field to look up.").
- [ ] **Step 2: Run** `--filter LookupTargetApplyTests` → fails.
- [ ] **Step 3: Implement.**
  - `LookupTargetBuilder`: validation as `UpdateLookupSourceCommandHandler` does (read it) but for a non-lookup field; settings via `RelationshipFieldFactory.Serialize(new LookupSettings{...})`.
  - Handler: `lookupSettings = kind == ToLookup ? await builder.BuildAsync(...) : null`, used wherever `reportLinkSettings ?? …` is; `targetIsFormula` and `keepRequired` treat `ToLookup` like `ToReportLink`; kind switch: `ToLookup when !PhysicalNaming.IsComputedTypeCode(field.TypeCode) => DropAsync`, `ToLookup => ApplyMetadataOnlyAsync`; materialize flags as `RelationshipFieldFactory.CreateAsync` sets for a new lookup (read it; if it sets them through the factory only, leave the field's current values and note it in the report); after apply, `_refIndexer.ReindexRelationshipAsync(rel.PublicId)`.
  - Analyzer: add `ToLookup` to the encryption-skip list; 5.5 blockers only when the check kind is `ToLookup` (new private method; the chain depth below the field is computed with the same traversal as `CollectLookupUpdatesAsync`, tracking depth).
  - Preview: pass target; when kind is `ToLookup`, add the exact popup copy (plus the usage line when `Usage` has forms, rules, imports or flows) and leave `After` null.
- [ ] **Step 4: Run** the class, then the whole unit test project → only the known pre-existing failures (none in backend today). Leave uncommitted.

### Task 4: Frontend

**Files:**
- Modify: `src/app/core/api/models/field-type-conversion.ts`, `src/app/core/api/services/field-type-conversion.service.ts`, `src/app/pages/apps/table-settings/fields/change-field-type/change-field-type.component.{ts,html}`
- Test: `change-field-type.component.spec.ts`, service spec if one exists

**Interfaces:**
- Consumes: API from Tasks 2–3; FE `LookupReferenceOption` interface from `core/api/models/relationships.ts` (reuse).
- Produces: `LookupTarget { relationshipPublicId: string; sourceFid: number }`; `lookupTargetOptions(tableId, fieldId)`; `preview(..., lookupTarget?)` and `change(..., reportLinkTarget?, lookupTarget?)` send `lookupTarget` only when given.

- [ ] **Step 1: Failing specs:**
  - `lookup target shows as "Lookup - <current type name>"` (dropdown label for code `Lookup`).
  - `choosing Lookup loads options and shows Reference field + Value field pickers`; value list = selected reference's `valueFields`.
  - `Apply disabled until both pickers set` (mirrors `reportLinkReady`).
  - `preview re-runs with lookupTarget when a picker changes`.
  - `confirm dialog shows the server warning text` (from preview `warnings`).
  - `change sends lookupTarget and navigates to the field page`.
  - `no options → page shows "None available" reason` (blocked target reason).
- [ ] **Step 2: Run** `npx ng test --watch=false --include=src/app/pages/apps/table-settings/fields/change-field-type/change-field-type.component.spec.ts` → fails.
- [ ] **Step 3: Implement** following the Report Link target pattern in the same component (`isLookupTarget`, `lookupReady`, two `<select>`s styled like the Report Link ones).
- [ ] **Step 4: Run** the spec, `npx tsc --noEmit -p tsconfig.app.json`, then the full `npx ng test --watch=false` → only the known failures (pb-filter-node ×3, pipeline-filter-operator-matrix fixture, pb-table timeout). Leave uncommitted.

### Task 5: Docs, full suites, live check

**Files:**
- Modify: `docs/field-type-conversion.md` (new row "Any regular field → Lookup (`ToLookup`)" + Restrictions), `C:\PB-Frontend\QB_Change_Type_Findings.md` untouched.

- [ ] **Step 1:** Add the doc row (rules from spec §5) and a line under the Dec 2026 notes.
- [ ] **Step 2:** Full backend suite and full frontend suite; record counts.
- [ ] **Step 3: Live check (local, `ZZ Change Type Test`, user restarts API):** Employees text field → Lookup - Text via Department → Departments name; numeric field → Lookup - Numeric; formula field → lookup; blocked: key field, reference field, Departments field (parent side only), Text field choosing a Numeric source by hand-made request (400). Encrypted app: one field → lookup, grid via search, filter, summary over it. Then re-run existing scenarios: lookup → Text freeze, Reference Phase 2 unlink/relink round trip, Report Link target. Restore test data.
- [ ] **Step 4:** Report results to the user. Leave everything uncommitted.
