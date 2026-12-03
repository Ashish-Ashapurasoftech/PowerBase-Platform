# Change Type: Quickbase Parity Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Let Change Type convert Lookup, Summary, Report Link and Reference fields, File Attachment to any type, and any type to Multi-select Text or Report Link, the way Quickbase does.

**Architecture:** Extend the existing isolated module `src/PowerBase.Application/Fields/TypeConversion`. Relationship fields get a *role* in `FieldConversionConstraints`; the pure `FieldTypeConversionMatrix` decides targets from it. Lookup/Summary/Report Link values are "frozen" by reusing the Formula → Scalar path: evaluate every live record through the existing relational projector, then `IFieldColumnConversionService.CreateFromValuesAsync`. Reference → formula hands over to the stashed calculated-reference feature.

**Tech Stack:** .NET 8 (xUnit, `tests/PowerBase.UnitTests`), Angular (vitest via `ng test`), SQL Server.

**Spec:** `docs/field-type-conversion-quickbase-parity-design.md` (read it first). Value rules: `docs/field-type-conversion.md`. Quickbase evidence: `C:\PB-Frontend\QB_Change_Type_Findings.md`.

## Global Constraints

- New behaviour lives in `Fields/TypeConversion` (backend) and `pages/apps/table-settings/fields/change-field-type` + `field-detail` (frontend). Only call existing shared services (record repository, `IRelationalProjector`, `ReferenceProxyRules`, `FieldValueTypes`, `ReportLinkSettingsValidator`); **do not edit them** without the user's OK.
- **No `git commit`/push without the user's explicit permission.** Where a task ends, list the changed files and stop; the user decides.
- Freezing is synchronous and all-or-nothing, like Formula → Scalar today (no background job).
- Multi-select separator: `;`. Choices cap: `SelectChoiceBuilder.MaxChoices` (500).
- Reference targets: **only the formula type that fits the key**: Text-like key → `Formula_Text`; Number/Currency/Record ID# → `Formula_Number`; Date/DateTime → `Formula_Date`, `Formula_DateTime`. Key = relationship `DisplayKeyFieldId` if set, else parent table key; `RecordId` counts as `Number`.
- Blocked sources stay blocked: MultiSelect, MultiUser, Address, ActionButton_*, ranges, system fields, Multi-select lookups/summaries, Combined Text summaries, lookups/summaries whose source field is encrypted.
- Build/test: `dotnet test tests/PowerBase.UnitTests --filter "FullyQualifiedName~TypeConversion" -p:BundledNETCoreAppPackageVersion=8.0.17` (add `--artifacts-path <scratch dir>` if Visual Studio locks `bin`). Frontend: `npx ng test --watch=false --include=src/app/pages/apps/table-settings/fields/**` from `C:\PB-Frontend\PB-Frontend`.

## Review Focus

1. **Converting the relationship's proxy lookup** → the proxy role passes to the next lookup (or is cleared); the reference picker keeps working. Test in Task 3.
2. **A lookup that other lookups read (a chain)** → downstream lookups keep showing values, now of a plain field, and their saved source type follows. Test in Task 3.
3. **Summary Count/Sum on a parent with no children** → frozen value is what users saw (Count `0`, Sum blank), not an error. Test in Task 3.
4. **Lookup whose source field in the parent is encrypted** → blocked with a clear reason before anything is written. Test in Task 2.
5. **Soft-deleted child records** → not frozen (they have no live value); the preview warns that a restored record comes back blank. Test in Task 3.

---

### Task 1: File Attachment → any type, and Multi-select Text as a target

**Files:**
- Modify: `src/PowerBase.Application/Fields/TypeConversion/FieldTypeConversionMatrix.cs`
- Modify: `src/PowerBase.Application/Fields/TypeConversion/FieldValueConverter.cs`
- Modify: `src/PowerBase.Application/Fields/TypeConversion/FieldTypeChangeSettings.cs:37` (choices for MultiSelect too)
- Modify: `src/PowerBase.Application/Fields/TypeConversion/FieldTypeChangeDryRun.cs:27` and `ChangeFieldTypeCommandHandler.cs:82` (dry run builds choices for MultiSelect)
- Modify: `docs/field-type-conversion.md` (File and Multi-select rules)
- Test: `tests/PowerBase.UnitTests/Fields/TypeConversion/FieldTypeConversionMatrixTests.cs`, `FieldValueConverterTests.cs`, `FieldTypeChangeSettingsTests.cs`

**Interfaces:**
- Produces: `FieldTypeConversionMatrix.TargetOnlyTypes` (`IReadOnlySet<string>` = `{"MultiSelect"}`); `FieldValueConverter.Convert(raw, source, "MultiSelect", ctx)` returns the JSON array string (`["Red","Green"]`) or null.

- [ ] **Step 1: Write the failing tests**

```csharp
[Fact] public void File_CanBecomeEveryOtherSupportedType()          // targets include Number, Date, Boolean, SingleSelect, MultiSelect, Formula_Text; exclude File
[Fact] public void MultiSelect_IsATargetButNotASource()              // Check("Text","MultiSelect").IsAllowed == true; Check("MultiSelect","Text").IsAllowed == false
                                                                     // BlockedReason == "Changing the type of a MultiSelect field isn't supported."
[Fact] public void ToMultiSelect_SplitsOnSemicolonTrimsAndDropsRepeats() // Convert("Red; Green;;red","Text","MultiSelect").Value == "[\"Red\",\"Green\"]"
[Fact] public void ToMultiSelect_CommaIsNotASeparator()              // "a, b" → "[\"a, b\"]"
[Fact] public void ToMultiSelect_FromNumber()                        // 5m from "Number" → "[\"5\"]"
[Fact] public void File_ToNumber_ReadsTheFileNameText()              // a File value whose name is "invoice 42.pdf" → 42m (Text → Number first-number rule)
[Fact] public void Build_MultiSelect_StoresChoices()                 // FieldTypeChangeSettings.Build(field,"MultiSelect",ScalarToScalar,["Red","Green"]) has Options ["Red","Green"]
```

- [ ] **Step 2: Run the tests; expect them to fail** (`MultiSelect` unsupported; File → Number blocked).

- [ ] **Step 3: Implement**
  - Matrix: add `"MultiSelect"` to the supported list and to `TargetOnlyTypes`; `Check` blocks a source in `TargetOnlyTypes` with the reason above. Remove the "A File Attachment field can only become a text field" rule (File → File stays blocked as same type). `LossFor(*, "MultiSelect")` = `None` (all text is kept as items).
  - Converter: `"MultiSelect" => ToMultiSelect(raw, source, context)`: `ToText(..., singleLine: true)`, split on `;`, trim, drop empty, distinct `OrdinalIgnoreCase` keeping first spelling, serialize with `StoreJsonOpts`; null when no items. For a `File` source, every target first reads `ToText(raw, "File", …)` and converts that text as `Text`.
  - Dry run + settings: treat `MultiSelect` like `SingleSelect` for choices, adding each split item to `SelectChoiceBuilder`.

- [ ] **Step 4: Run the tests; expect PASS** (whole `TypeConversion` filter, nothing else regresses).

- [ ] **Step 5: Stop for review** — list changed files; no commit without the user's OK.

---

### Task 2: Relationship roles in the matrix

**Files:**
- Modify: `src/PowerBase.Application/Fields/TypeConversion/ConversionCheck.cs` (enum values, constraints record)
- Modify: `src/PowerBase.Application/Fields/TypeConversion/FieldTypeConversionMatrix.cs`
- Modify: `src/PowerBase.Application/Fields/TypeConversion/FieldTypeChangeAnalyzer.cs:57-64` (`GetConstraintsAsync`)
- Create: `src/PowerBase.Application/Fields/TypeConversion/RelationshipFieldFacts.cs` (works out role, value type, key type)
- Test: `FieldTypeConversionMatrixTests.cs`, new `tests/PowerBase.UnitTests/Fields/TypeConversion/RelationshipFieldFactsTests.cs`

**Interfaces:**
- Produces:
  - `enum RelationshipRole { None, Lookup, Summary, ReportLink, Reference }`
  - `ConversionKind` gains `ComputedToScalar` (values frozen into a new column), `ComputedToFormula` (no values; empty expression), `ReferenceToFormula`.
  - `FieldConversionConstraints(bool IsSystemField = false, bool IsRelationshipKey = false, bool IsUniqueLocked = false, RelationshipRole Role = RelationshipRole.None, string? ValueTypeCode = null, string? ReferenceKeyTypeCode = null, string? RoleBlockedReason = null)`
  - `static class RelationshipFieldFacts { static Task<FieldConversionConstraints> ApplyAsync(FieldConversionConstraints baseline, AppTable table, AppField field, IReadOnlyList<AppField> tableFields, IRelationshipRepository rels, IAppTableRepository tables, IAppFieldRepository fields, CancellationToken ct) }`
  - `FieldTypeConversionMatrix.ReferenceFormulaTargets(string keyTypeCode) → IReadOnlyList<string>`

- [ ] **Step 1: Write the failing tests**

```csharp
// Matrix (pure)
[Fact] public void Lookup_ToText_IsComputedToScalar_NoLoss()        // Check("Lookup","Text", new(Role: Lookup, ValueTypeCode: "Text")) → Kind ComputedToScalar, Loss None
[Fact] public void Lookup_ToNumber_UsesTheLookupsValueType()        // ValueTypeCode "Text" → Loss Possible; ValueTypeCode "Currency" → Loss None
[Fact] public void Summary_ToFormula_IsComputedToFormula_Destructive()
[Fact] public void ReportLink_ToText_IsComputedToScalar()            // ValueTypeCode "Number"
[Fact] public void Role_BlockedReason_Wins()                        // RoleBlockedReason "x" → Blocked, reason "x"
[Fact] public void Reference_OffersOnlyItsKeysFormula()             // GetAllowedTargets("Reference", new(Role: Reference, ReferenceKeyTypeCode: "Number")) == [Formula_Number], Kind ReferenceToFormula, Loss None
[Theory] [InlineData("Text","Formula_Text")] [InlineData("Email","Formula_Text")] [InlineData("Currency","Formula_Number")]
         [InlineData("RecordId","Formula_Number")] [InlineData("Date","Formula_Date,Formula_DateTime")]
public void ReferenceFormulaTargets_FollowTheKey(string key, string expectedCsv)
[Fact] public void Reference_ToRegularType_IsBlocked()              // reason "A reference can only become a formula that returns its parent's key."

// Facts (repository fakes)
[Fact] public void LookupOfEncryptedSource_IsBlocked()              // RoleBlockedReason == "This lookup's source field is encrypted; its values can't be kept as plain data yet."
[Fact] public void MultiSelectLookup_IsBlocked()                    // ValueType MultiSelect → "A multi-select lookup can't change type (Quickbase doesn't allow it either)."
[Fact] public void CombinedTextSummary_IsBlocked()                  // "A Combined Text summary can't change type."
[Fact] public void ReportLink_ValueType_IsSourceFieldsType_OrNumberForRecordId()
[Fact] public void Reference_KeyType_UsesDisplayKey_ThenTableKey()
```

- [ ] **Step 2: Run; expect FAIL.**

- [ ] **Step 3: Implement**
  - Matrix `Check`: when `constraints.Role != None`, handle it before the supported-type checks: `RoleBlockedReason` → blocked; `Reference` → allowed only for `ReferenceFormulaTargets(key)` (else the reason above); `Lookup`/`Summary`/`ReportLink` → target formula ⇒ `ComputedToFormula`/`Destructive`; supported scalar target ⇒ `ComputedToScalar` with `LossFor(ValueTypeCode, target)`; `ReportLink` → `ReportLink` blocked as same type. `GetAllowedTargets` must iterate `AllSupportedTypes` for these roles (source code itself is not in the list).
  - `RelationshipFieldFacts`: role from `field.TypeCode`; `ValueTypeCode` = `FieldValueTypes.Of(field)` for Lookup/Summary; Report Link = type of `ReportLinkSettings.SourceFid` field on this table, `"Number"` when null; Reference key = `Relationship.DisplayKeyFieldId` field type, else parent `KeyFieldId` field type, `RecordId` → `"Number"`. Blocks as in the tests (encrypted source = the lookup's root source field `IsEncrypted`, via `LookupSettings.SourceTableId/SourceFid`).
  - `GetConstraintsAsync` returns `await RelationshipFieldFacts.ApplyAsync(baseline, …)`.

- [ ] **Step 4: Run; expect PASS.**
- [ ] **Step 5: Stop for review.**

---

### Task 3: Freeze Lookup / Summary / Report Link into a regular field

**Files:**
- Modify: `src/PowerBase.Application/Fields/TypeConversion/FieldTypeChangePlanner.cs` (evaluated values for computed sources; effective source type)
- Modify: `src/PowerBase.Application/Fields/TypeConversion/ChangeFieldTypeCommandHandler.cs:119-145` (new kinds, proxy)
- Modify: `src/PowerBase.Application/Fields/TypeConversion/FieldTypeChangeSettings.cs` (relationship settings dropped)
- Modify: `src/PowerBase.Application/Fields/TypeConversion/FieldTypeChangeWarnings.cs`, `FieldTypeChangeDryRun.cs`, `PreviewFieldTypeChangeQueryHandler.cs`
- Test: new `tests/PowerBase.UnitTests/Fields/TypeConversion/ComputedFieldFreezeTests.cs`, `FieldTypeChangeSettingsTests.cs`

**Interfaces:**
- Consumes: Task 2's `ConversionKind.ComputedToScalar/ComputedToFormula`, `FieldConversionConstraints.ValueTypeCode`, `Role`.
- Produces:
  - `FieldTypeChangePlan.EvaluatedValues` (`IReadOnlyDictionary<long, object?>?`, renamed from `FormulaValues`; set for `FormulaToScalar` and `ComputedToScalar`).
  - `FieldTypeChangePlan.SourceValueTypeCode` (`string`): `constraints.ValueTypeCode ?? Field.TypeCode`; `plan.Convert` uses it as the source type.
  - `FieldTypeChangePlanner.EvaluateComputedAsync(AppTable, IReadOnlyList<AppField>, AppField, RelationshipRole, CancellationToken) → Task<IReadOnlyDictionary<long, object?>>`

- [ ] **Step 1: Write the failing tests** (planner/handler with the repository fakes the module's tests already use; `IRelationalProjector` faked to return per-row values)

```csharp
[Fact] public async Task Lookup_ToText_StoresEveryLiveRecordsCurrentValue()   // projector gives {1:"DA99 text 1",2:null} → CreateFromValuesAsync receives exactly those, TypeCode "Text"
[Fact] public async Task Summary_Count_NoChildren_FreezesZero()                // projector 0 → stored 0
[Fact] public async Task ReportLink_DefaultLink_FreezesRecordId()              // SourceFid null → row Id 12 stored as "12" for Text
[Fact] public async Task ReportLink_WithSourceField_FreezesThatFieldsValue()
[Fact] public async Task Lookup_ToNumber_ConvertsFromTheLookupsValueType()     // value type Currency "$1,000.25" → 1000.25
[Fact] public async Task ConvertingTheProxyLookup_ReassignsTheProxy()          // ReferenceProxyRules.ReassignIfRemovedAsync called with [field.Id]
[Fact] public async Task ConvertingALookupThatOthersRead_RefreshesTheirSourceType() // FieldValueTypes.RefreshLookupsOfAsync called with new type
[Fact] public async Task ComputedToFormula_WritesNoColumn_EmptyExpression()
[Fact] public async Task Preview_WarnsValuesKept_FieldLeavesRelationship_DeletedRecordsBlank()
       // warnings contain: "Current values are kept as plain data; the field leaves its relationship and no longer updates."
       //                   "Deleted records are not converted: if one is restored, this field is blank on it."
[Fact] public void Build_ComputedToScalar_DropsRelationshipSettings()          // result has no relationshipId / sourceFid / function
```

- [ ] **Step 2: Run; expect FAIL.**

- [ ] **Step 3: Implement**
  - Planner `BuildAsync`: get constraints once; for `ComputedToScalar` call `EvaluateComputedAsync` (same reads as `EvaluateFormulaAsync`: `ListAllRowsDecryptedAsync` → `IRelationalProjector.ProjectAsync`; Lookup/Summary take the field's projected value; Report Link takes the `SourceFid` column value or the row `Id`). User resolution (`WithUsersAsync`) runs for `ComputedToScalar` too, keyed on `SourceValueTypeCode`.
  - Handler: `ComputedToScalar` → `CreateFromValuesAsync` (as `FormulaToScalar`); `ComputedToFormula` → `ApplyMetadataOnlyAsync`; proxy reassignment also when `Role == Lookup`; audit text unchanged in shape.
  - Settings: `ComputedToScalar`/`ComputedToFormula` start from the target type's defaults (no relationship keys carried over).
  - Warnings + dry run: computed sources read `EvaluatedValues` like formulas; add the two warning texts above.

- [ ] **Step 4: Run; expect PASS** (whole `TypeConversion` filter).
- [ ] **Step 5: Stop for review.**

---

### Task 4: Report Link as a target

**Files:**
- Modify: `src/PowerBase.Application/Fields/TypeConversion/ChangeFieldTypeCommandHandler.cs` (command gains target settings)
- Modify: `src/PowerBase.API/Models/FieldTypeConversion/FieldTypeConversionRequests.cs`, `src/PowerBase.API/Controllers/FieldTypeConversionController.cs` (pass-through only)
- Modify: `FieldTypeConversionMatrix.cs` (`"ReportLink"` target, kind `ToReportLink`, loss `Destructive`), `FieldTypeChangeSettings.cs`
- Test: `FieldTypeConversionMatrixTests.cs`, new `ReportLinkTargetTests.cs`

**Interfaces:**
- Produces: `ConversionKind.ToReportLink`; `ChangeFieldTypeCommand` gains `ReportLinkTargetDto? ReportLinkTarget` where `sealed record ReportLinkTargetDto(Guid TargetTablePublicId, int TargetFid, int? SourceFid)`. JSON body field: `reportLinkTarget`.

- [ ] **Step 1: Write the failing tests**

```csharp
[Fact] public void AnyScalar_ToReportLink_IsDestructive()           // Check("Text","ReportLink") → ToReportLink, Destructive
[Fact] public void Formula_ToReportLink_IsDestructive()
[Fact] public async Task ToReportLink_WithoutTarget_IsRejected()     // ValidationException key "reportLinkTarget": "Choose the table and field this report link matches."
[Fact] public async Task ToReportLink_DropsColumn_SavesValidatedSettings() // settings pass ReportLinkSettingsValidator; DropAsync called for a scalar source
```

- [ ] **Step 2: Run; expect FAIL.**
- [ ] **Step 3: Implement** — scalar source: `DropAsync` with the new settings; formula/computed source: `ApplyMetadataOnlyAsync`. Settings built from `ReportLinkTargetDto`, validated with the existing `ReportLinkSettingsValidator` (call only).
- [ ] **Step 4: Run; expect PASS.**
- [ ] **Step 5: Stop for review.**

---

### Task 5: Frontend — Change Type for relationship fields and the Report Link target

**Files:**
- Modify: `C:\PB-Frontend\PB-Frontend\src\app\pages\apps\table-settings\fields\field-detail\field-detail.component.ts:879` (`CHANGE_TYPE_SUPPORTED` += `Lookup`, `Summary`, `ReportLink`, `Reference`)
- Modify: `...\change-field-type\change-field-type.component.ts/.html` (Report Link target pickers; Reference hand-off)
- Modify: `C:\PB-Frontend\PB-Frontend\src\app\core\api\services\field-type-conversion.service.ts`, `core\api\models\field-type-conversion.ts` (`reportLinkTarget` in the change request)
- Test: `...\change-field-type\change-field-type.component.spec.ts` (create if absent)

**Interfaces:**
- Consumes: Task 4's `reportLinkTarget` body; targets API unchanged (`kind` now may be `ComputedToScalar`, `ComputedToFormula`, `ReferenceToFormula`, `ToReportLink`).

- [ ] **Step 1: Write the failing tests**

```ts
it('shows the Change Type link for Lookup, Summary, Report Link and Reference fields')
it('asks for target table and field when Report Link is chosen, and disables Change Type until both are picked')
it('sends reportLinkTarget {targetTablePublicId, targetFid} with the change')
it('for a Reference, choosing the formula target navigates to the field page with ?referenceFormula=1 instead of calling change-type')
```

- [ ] **Step 2: Run; expect FAIL.**
- [ ] **Step 3: Implement** — table picker lists this app's tables; field picker lists the chosen table's fields (existing tables/fields services). Warnings and samples already render from the preview.
- [ ] **Step 4: Run; expect PASS**; `npx tsc --noEmit -p tsconfig.app.json` clean.
- [ ] **Step 5: Stop for review.**

---

### Task 6: Reference → its key's formula (after "Reference Formula - 3 Nov" is unstashed)

Precondition: the user has restored the stash "Reference Formula - 3 Nov" (backend `9c2ad6d7`, frontend `7263df5b`) — do not apply it yourself.

**Files:**
- Modify: `ChangeFieldTypeCommandHandler.cs` (`ReferenceToFormula` → ValidationException pointing to the field page)
- Modify (frontend, from the stash): `field-detail.component.ts` reads `?referenceFormula=1` and preselects "Calculated by a formula"
- Test: `ComputedFieldFreezeTests.cs` (or a new `ReferenceHandOffTests.cs`), field-detail spec

- [ ] **Step 1: Write the failing tests**

```csharp
[Fact] public async Task ReferenceToFormula_ThroughChangeType_IsRedirected()
// ValidationException key "targetTypeCode": "Set the formula on the field's page: Parent record › Calculated by a formula."
```
```ts
it('preselects "Calculated by a formula" when opened with ?referenceFormula=1')
```

- [ ] **Step 2: Run; expect FAIL.** - [ ] **Step 3: Implement.** - [ ] **Step 4: Run; expect PASS.** - [ ] **Step 5: Stop for review.**

---

### Task 7: Live verification and docs

**Files:**
- Modify: `docs/field-type-conversion.md` (relationship sources, Report Link target, Reference rule, blocked list)

- [ ] **Step 1:** Start `backend-api`/`frontend` (see `.claude/launch.json`; use an env var for the Service Bus placeholder, never edit appsettings). In a scratch app (two tables, relationship, a lookup that is the proxy, a second lookup, a Count and a Sum summary, the relationship's report link, some children):
  - Lookup → Text: values identical before/after; field editable; proxy moved to the other lookup.
  - Summary Sum → Currency and Count → Number: values identical; a parent without children shows Count 0.
  - Report Link → Text: holds the parent's Record ID#.
  - Text → Multi-select: `a;b` becomes two items and two choices.
  - File → Text and File → Number.
  - Text → Report Link with a target: the link opens the matching child records.
  - Reference: only the key's formula is offered; choosing it opens the field page in formula mode (after Task 6).
- [ ] **Step 2:** Update `docs/field-type-conversion.md`; full backend `TypeConversion` tests and the frontend specs pass.
- [ ] **Step 3:** Report results to the user; delete the scratch app only with their OK. No commit without permission.
