# Reference Change Type: Quickbase Parity Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Change Type on a Reference offers Quickbase's full type list and is the only way to switch a reference between
formula and normal. The "Parent record: Chosen by the user / Calculated by a formula" option is removed.

**Architecture:** Two phases.
- **Phase 1 (Tasks 1–6)** stays inside the Change Type module, the reference-formula feature and the field page, plus the
  approved change to `ReferenceResultTypeRefresher`:
  - every fitting type works: a regular type is a relabel, a formula type hands off to the field page
  - types that don't fit are listed but blocked
- **Phase 2 (Tasks 7–10)** adds the "unlinked" state, so a type that doesn't fit keeps the key values and stops linking, as
  Quickbase does. It needs shared relationship code to stop joining through a reference field whose type isn't
  Reference. **Phase 2 needs the user's OK for that shared-code change before it starts.**

**Tech Stack:** .NET 8 (xUnit, `tests/PowerBase.UnitTests`), Angular (vitest via `ng test`), SQL Server.

**Spec:** `docs/reference-change-type-parity-design.md` (read it first). Quickbase evidence: `C:\PB-Frontend\QB_Change_Type_Findings.md`.

## Global Constraints

- **Repos and branch:**
  - backend `C:\PowerBase Dev`, frontend `C:\PB-Frontend\PB-Frontend`, both on branch `prashantrai`
  - **no `git commit`/push without the user's explicit permission**; where a task says "Commit", list the changed files and stop
  - never edit or stage the four `appsettings*.json` files
- **Where code may change:**
  - new backend code goes in `src/PowerBase.Application/Fields/TypeConversion` (new files preferred)
  - Phase 1 may also edit `Relationships/Commands/UpdateReferenceFormula/*` and `Relationships/ReferenceResultTypeRefresher.cs` (approved 4 Dec)
  - Phase 2 shared-code edits only after the user's OK
- **"Fits the key":** decided by `ReferenceTypeFit.Fits(keyTypeCode, targetTypeCode)` (Task 1), the only rule used by the matrix, the refresher and the frontend list. The key comes from `FieldConversionConstraints.ReferenceKeyTypeCode` (display key, else table key, else Record ID# as `Number`). Families:

  | Key type | Fitting targets |
  |---|---|
  | `Number` / `Currency` / `Percent` / `Rating` / `RecordId` | `Number`, `Currency`, `Percent`, `Rating`, `Formula_Number` |
  | `Date` / `DateTime` | `Date`, `DateTime`, `Formula_Date`, `Formula_DateTime` |
  | anything else (text-like) | `Text`, `SingleSelect`, `Formula_Text` |
- **Always blocked for a relationship's reference field** (exact reasons):
  - `ReportLink`: "A relationship's reference field can't become a Report Link. Delete the relationship first."
  - `MultiSelect`: "A relationship's reference field can't become Multi-select Text: it couldn't be changed back, so its records could never link again."
- **Phase 1 reason for a type that doesn't fit:** "This type doesn't fit the parent's key ({keyType}), so records would stop linking. This isn't available yet." (`{keyType}` = `ReferenceKeyTypeCode`)
- **Build and test:**
  - backend: `dotnet test tests/PowerBase.UnitTests -c Release -p:BundledNETCoreAppPackageVersion=8.0.17 --artifacts-path <scratch dir> --filter "FullyQualifiedName~TypeConversion|FullyQualifiedName~Relationships"`
  - API build: `dotnet build src/PowerBase.API -c Release -p:BundledNETCoreAppPackageVersion=8.0.17 --artifacts-path <scratch dir>` (Debug runs the Migrator and hangs)
  - frontend, from `C:\PB-Frontend\PB-Frontend`: `npx ng test --watch=false --include="src/app/pages/apps/table-settings/fields/**/*.spec.ts"` and `npx tsc --noEmit -p tsconfig.app.json`

## Review Focus

1. **A calculated reference changed to Numeric.**
   - Expected: each record keeps the parent the formula gave it, the field can be picked by hand again, and no record is re-linked.
   - Test: Task 2.
2. **Opening the hand-off and leaving the field page without saving.**
   - Expected: the type and every parent are unchanged, and reloading the page shows the saved state, not an empty formula box.
   - Test: Task 6.
3. **A parent key change while a reference shows Currency.**
   - Expected: Currency is kept if the new key is still numeric, and reset to the key's type if it isn't.
   - Test: Task 4.
4. **A reference whose relationship has a display key of type Date.**
   - Expected: the list offers Date, Date / Time and the date formulas as fitting; Number shows the "doesn't fit" reason.
   - Test: Task 1.
5. **(Phase 2) Unlink → relink when some key values no longer exist in the parent.**
   - Expected: those records stay blank, and the preview counted them before the change.
   - Test: Task 9.

---

## Phase 1

### Task 1: Matrix — the full list for a reference

**Files:**
- Create: `src/PowerBase.Application/Fields/TypeConversion/ReferenceTypeFit.cs`
- Modify: `src/PowerBase.Application/Fields/TypeConversion/ConversionCheck.cs`: add `ConversionKind.ReferenceRetype`
- Modify: `src/PowerBase.Application/Fields/TypeConversion/FieldTypeConversionMatrix.cs:141-159`: replace `ReferenceFormulaTargets` and the Reference branch of `CheckRelationshipRole`
- Test: `tests/PowerBase.UnitTests/Fields/TypeConversion/ReferenceTypeFitTests.cs` (new), `FieldTypeConversionMatrixTests.cs`

**Interfaces:**
- Produces:
  - `public static bool ReferenceTypeFit.Fits(string keyTypeCode, string targetTypeCode)`
  - `ConversionKind.ReferenceRetype`, for a fitting regular target, with `DataLossLevel.None`
  - `ConversionKind.ReferenceToFormula`, for a fitting formula target, with `DataLossLevel.None`
  - The `Formula_*` targets of a calculated reference count the same as for a picked one.

- [ ] **Step 1: Write the failing tests**

```csharp
[Theory] [InlineData("RecordId","Currency",true)] [InlineData("Number","Percent",true)] [InlineData("Number","Formula_Number",true)]
[InlineData("Number","Text",false)] [InlineData("Date","DateTime",true)] [InlineData("Date","Formula_DateTime",true)]
[InlineData("Text","SingleSelect",true)] [InlineData("Email","Formula_Text",true)] [InlineData("Text","Number",false)]
public void Fits_FollowsTheKeyFamilies(string key, string target, bool fits)   // ReferenceTypeFit.Fits(key,target).Should().Be(fits)

[Fact] public void Reference_NumberKey_RegularFittingTarget_IsRetype()      // Check("Reference","Currency", RefKey("Number")) → Allowed, Kind ReferenceRetype, Loss None
[Fact] public void Reference_NumberKey_FormulaNumber_IsReferenceToFormula() // Kind ReferenceToFormula
[Fact] public void Reference_DateKey_Number_IsBlockedAsNotFitting()         // BlockedReason == "This type doesn't fit the parent's key (Date), so records would stop linking. This isn't available yet."
[Fact] public void Reference_ReportLink_IsBlocked()                         // BlockedReason == "A relationship's reference field can't become a Report Link. Delete the relationship first."
[Fact] public void Reference_MultiSelect_IsBlocked()                        // BlockedReason starts "A relationship's reference field can't become Multi-select Text"
[Fact] public void Reference_AllTargets_AreListed()                          // every SupportedScalarTypes + SupportedFormulaTypes + "ReportLink" code gets a ConversionCheck (allowed or blocked), none throws
```
(`RefKey(k)` = `new FieldConversionConstraints(false,false,false) with { Role = RelationshipRole.Reference, ReferenceKeyTypeCode = k }`.)

- [ ] **Step 2: Run them; expect failures:** `ReferenceTypeFit` missing, `ReferenceRetype` missing, and the old message "A reference can only become a formula…".
- [ ] **Step 3: Implement `ReferenceTypeFit.Fits` with the Global Constraints table, then the matrix branch.**
  - Order of checks: Report Link, then Multi-select, then fit.
  - A target that fits and `IsFormula` → `ReferenceToFormula`; any other target that fits → `ReferenceRetype`.
  - Delete `ReferenceFormulaTargets` and move its callers to `ReferenceTypeFit`.
- [ ] **Step 4: Run the TypeConversion tests; all pass.**
- [ ] **Step 5: Commit** (list the files and stop).

### Task 2: Apply `ReferenceRetype` (including calculated → normal)

**Files:**
- Create: `src/PowerBase.Application/Fields/TypeConversion/ReferenceRetypeApplier.cs`
- Modify: `src/PowerBase.Application/Fields/TypeConversion/ChangeFieldTypeCommandHandler.cs:82-87`. Dispatch `ReferenceRetype` to the applier before the column logic. For `ReferenceToFormula`, the message becomes "Write the formula on the field page. The type changes when the formula is saved."
- Modify: `src/PowerBase.Application/Fields/TypeConversion/PreviewFieldTypeChangeQueryHandler.cs`: the `ReferenceRetype` preview warnings below
- Test: `tests/PowerBase.UnitTests/Fields/TypeConversion/ReferenceRetypeApplierTests.cs` (new)

**Interfaces:**
- Consumes: `ConversionKind.ReferenceRetype` (Task 1).
- Produces: `Task<ChangeFieldTypeResultDto> ReferenceRetypeApplier.ApplyAsync(FieldTypeChangePlan plan, string commitMessage, CancellationToken ct)`. It saves the field settings, field version, audit entry and field-reference reindex in one transaction, in the same way as `UpdateReferenceFormulaCommandHandler.SaveAsync`.

- [ ] **Step 1: Write the failing tests**

```csharp
[Fact] public async Task Retype_SetsResultTypeCode_AndLeavesColumnAlone()   // settings.ResultTypeCode == "Currency"; _columns received no calls; _records received no SetReferenceColumnAsync
[Fact] public async Task Retype_OfCalculatedReference_DropsFormula_KeepsParents() // FormulaExpression/FormulaResultType null; SetReferenceColumnAsync not called
[Fact] public async Task Retype_WritesFieldVersion_WithCommitMessage()       // _versions.CreateVersionIfChangedAsync received commit message "why"
[Fact] public async Task Preview_Retype_SaysRecordsStayLinked()              // warnings contain "Records stay linked to Parent."
[Fact] public async Task Preview_Retype_OfCalculated_SaysFormulaIsRemoved()  // warnings contain "The formula is removed. Each record keeps its current parent, and it can be picked by hand again."
```
- [ ] **Step 2: Run them; expect failures** (`ReferenceRetypeApplier` missing).
- [ ] **Step 3: Implement the applier and the handler and preview changes.** `TypeCode` stays `"Reference"`, and so does the BIGINT column.
- [ ] **Step 4: Run the TypeConversion and Relationships tests; all pass.**
- [ ] **Step 5: Commit** (list and stop).

### Task 3: `UpdateReferenceFormula` takes the chosen formula type

**Files:**
- Modify: `src/PowerBase.Application/Relationships/Commands/UpdateReferenceFormula/UpdateReferenceFormulaCommandHandler.cs`. The command gets `string? TargetTypeCode = null`. When given, it must be a fitting `Formula_*` code (`ReferenceTypeFit.Fits`), or the command is rejected with `ValidationException["targetTypeCode"]` = "This formula type doesn't fit the parent's key." Saved as `FormulaResultType` (`Formula_Date` → `Date`, `Formula_DateTime` → `DateTime`). When null, it uses the key's type as today. Remove the "to a normal Reference" branch (blank expression): that is now Change Type → a regular type (Task 2). A blank expression → `ValidationException["expression"]` = "Write a formula. To pick the parent by hand again, change the field to a regular type with Change Type."
- Modify: `src/PowerBase.API/Controllers/RelationshipsController.cs:292` (`PUT tables/{t}/fields/{f}/reference-formula`), to pass `targetTypeCode` from the body.
- Test: `tests/PowerBase.UnitTests/Relationships/UpdateReferenceFormulaCommandHandlerTests.cs`, `UpdateReferenceFormulaEdgeCaseTests.cs`

- [ ] **Step 1: Write the failing tests**

```csharp
[Fact] public async Task DateKey_FormulaDateTime_IsSavedAsDateTime()       // settings.FormulaResultType == "DateTime"
[Fact] public async Task NonFittingTarget_IsRejected()                     // TargetTypeCode "Formula_Text" on a Number key → ValidationException key "targetTypeCode"
[Fact] public async Task BlankExpression_IsRejected_WithChangeTypeHint()   // message as above; settings unchanged
```
Update the existing "to normal" tests so they assert the new rejection. Calculated → normal is covered in Task 2.
- [ ] **Step 2: Run them; expect failures.**
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run the Relationships tests; all pass.**
- [ ] **Step 5: Commit** (list and stop).

### Task 4: `ReferenceResultTypeRefresher` keeps a type that still fits (shared change, approved)

**Files:**
- Modify: `src/PowerBase.Application/Relationships/ReferenceResultTypeRefresher.cs:53`. Skip the update when the saved `ResultTypeCode` fits the new key (`ReferenceTypeFit.Fits(newKeyType, settings.ResultTypeCode)`). Otherwise set it to the key's type, as today.
- Test: `tests/PowerBase.UnitTests/Relationships/ReferenceResultTypeRefresherTests.cs` (existing)

- [ ] **Step 1: Write the failing tests**

```csharp
[Fact] public async Task CurrencyOnNumberKey_StaysCurrency_WhenKeyStaysNumeric()   // new key Number → ResultTypeCode still "Currency", UpdateAsync not called
[Fact] public async Task CurrencyOnNumberKey_BecomesText_WhenKeyBecomesText()      // new key Text → ResultTypeCode "Text"
[Fact] public async Task NullResultType_IsSetToKeyType()                           // unchanged old behaviour
```
- [ ] **Step 2: Run; the first test fails.**
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run the Relationships tests; all pass.**
- [ ] **Step 5: Commit** (list and stop).

### Task 5: Frontend Change Type page — full list and hand-off with the chosen formula type

**Files:**
- Modify: `src/app/pages/apps/table-settings/fields/change-field-type/change-field-type.component.ts:152-181`. `goToReferenceFormula()` sends `referenceFormula=<target code>` (e.g. `Formula_Number`) instead of `1`. `ReferenceRetype` follows the normal preview → Change Type path.
- Modify: `change-field-type.component.html`: no change is expected. The list comes from the API, and blocked targets show their reason as for other fields.
- Test: `change-field-type.component.spec.ts`

- [ ] **Step 1: Write the failing tests**

```ts
it('hands a reference over to the field page with the chosen formula type')  // navigate called with queryParams { referenceFormula: 'Formula_Number' }
it('previews and applies a fitting regular type on a reference')            // conversion.preview called with 'Currency'; no navigation
```
- [ ] **Step 2: Run; expect failures.**
- [ ] **Step 3: Implement.**
- [ ] **Step 4: Run the fields specs and `tsc`; all pass.**
- [ ] **Step 5: Commit** (list and stop).

### Task 6: Frontend field page — remove "Parent record", add the Formula box

**Files:**
- Modify: `src/app/pages/apps/table-settings/fields/field-detail/reference-formula.ts`:
  - remove `REFERENCE_VALUE_MODES` and `ReferenceValueMode`
  - `shouldOpenReferenceFormula(param, typeCode, alreadyCalculated, handled)` accepts a `Formula_*` code, and `'1'` for old links
  - add `formulaTargetOf(param: string | null): string | null`
- Modify: `field-detail.component.html:507-535` and `field-detail.component.ts:914-1000, 1367-1380`. Replace the "Parent record" row with a **Formula** row, shown when the reference is calculated or the hand-off is open:
  - `app-formula-expression-editor`
  - a **Save formula** button, which opens the existing confirm dialog (`refFormulaAction = 'apply'`) and calls `updateReferenceFormula(..., { expression, targetTypeCode })`
  - remove `onRefValueModeChange` and the `'switchToUser'` action
- Hand-off note above the editor, shown only while the hand-off is open: "Write the formula that returns the {{refParentKeyLabel}} of the {{parentTableName}} record. The field becomes {{targetLabel}} when you save the formula. Nothing changes until then."
- Type label of a calculated reference: "Formula - {{type}} (Reference)", in the field list and field detail through the existing `relationshipValueType` / `taggedValueType` helpers (`core/utils/field-type-helpers.ts`), from `settings.formulaResultType`.
- Modify: `src/app/core/api/services/relationships.service.ts:76`: the body gets `targetTypeCode?: string | null`.
- Test: `field-detail/reference-formula.spec.ts`, plus a field-detail spec if one exists for the reference section, plus `core/utils/field-type-helpers.spec.ts`

- [ ] **Step 1: Write the failing tests**

```ts
it('opens the formula box for ?referenceFormula=Formula_Number on a Reference')   // shouldOpenReferenceFormula('Formula_Number','Reference',false,false) === true
it('reads the target formula type from the hand-off')                              // formulaTargetOf('Formula_Date') === 'Formula_Date'; formulaTargetOf('1') === null
it('labels a calculated reference as a formula reference')                        // label for {typeCode:'Reference', settings:'{"formulaExpression":"[A]","formulaResultType":"Number"}'} === 'Formula - Numeric (Reference)'
it('has no Parent record option')                                                 // template has no #refValueMode element
```
- [ ] **Step 2: Run; expect failures.**
- [ ] **Step 3: Implement.** After a successful save, `loadField()` runs and the hand-off param is cleared (existing `referenceFormulaParamHandled`), so a reload shows the saved state.
- [ ] **Step 4: Run the fields specs and `tsc`; all pass.**
- [ ] **Step 5: Commit** (list and stop).

---

## Phase 2: needs the user's OK for the shared-code change before starting

### Task 7: Link gate — nothing joins through a reference field whose type isn't Reference

**Files (shared code):**
- Create: `src/PowerBase.Application/Relationships/ReferenceLinkState.cs`: `public static bool IsLinked(AppField? referenceField) => referenceField is { TypeCode: "Reference", IsDeleted: false };`
- Modify, so each returns blank or empty (or refuses) when the reference field isn't linked:
  - `Relationships/RelationalProjector.cs`: lookups at 142-176, summaries from 316
  - `Relationships/PermissionAwareRelationalProjector.cs:64-130`
  - `Infrastructure/Repositories/RecordRepository.cs`:
    - `AggregateByReferenceAsync`, `ListValuesByReferenceAsync`, `ListRowsByReferenceAsync`, `CountReferencingAsync`: return empty or 0
    - `LookupColumnExpr` (1373), `RangeValueExpr` (1357) and the parent comparison at 3116: emit `NULL` or `1 = 0`. They take the reference field's TypeCode from the field list they already receive.
  - `Relationships/ParentDeleteGuard.cs`: skip the relationship
  - `Relationships/ReferenceRelinkService.cs:251-277` (`TargetsAsync`): skip the field
  - `Relationships/Queries/GetParentRecordQueryHandler.cs:63`: null
  - `Relationships/Queries/GetChildRecordsForParentQueryHandler.cs:102`: empty
  - `Relationships/EncryptedRowFilter.cs:169` and `EncryptedSummaryAggregator`: blank
  - `GetParentOptions`, `IsParentAllowed`, `GetControllingFill`, `Forms/RecordPickerRules.cs`: no picker, empty options
  - `UpdateReferenceFilter`, `UpdateLookupSource`, `SummarySettingsBuilder`: `ValidationException` "This relationship's reference field doesn't link (its type doesn't fit the parent's key)."
- Test: one test per gated path in its existing test class: `...WhenReferenceFieldIsText_ReturnsBlank` (or `_IsRefused`). For the repository SQL builders, test the generated SQL text contains `NULL` / `1 = 0`.

- [ ] Step 1: write the failing tests (one per path above).
- [ ] Step 2: run them; they fail.
- [ ] Step 3: implement.
- [ ] Step 4: run the full unit test suite; all pass.
- [ ] Step 5: commit (list and stop).

### Task 8: Unlinked role and the new kinds in the matrix

**Files:**
- Modify: `Fields/TypeConversion/RelationshipFieldFacts.cs:77-91`. A field that is some relationship's `ReferenceFieldId` but whose `TypeCode` isn't `Reference` gets `Role = RelationshipRole.UnlinkedReference` with `ReferenceKeyTypeCode`. Add the role to the enum.
- Modify: `ConversionCheck.cs`: add `ReferenceUnlink`, `ReferenceUnlinkToFormula` and `ReferenceRelink`.
- Modify: `FieldTypeConversionMatrix.cs`:
  - Reference + a target that doesn't fit → `ReferenceUnlink` (regular) or `ReferenceUnlinkToFormula` (formula), loss `Some`. This replaces the Phase 1 "isn't available yet" reason.
  - UnlinkedReference + a fitting regular target → `ReferenceRelink`.
  - UnlinkedReference + a fitting formula target → `ReferenceToFormula`.
  - UnlinkedReference + a target that doesn't fit → the normal kind for its type.
  - Report Link and Multi-select are blocked in both roles.
- Modify: `Relationships/Queries/RelationshipQueriesHandler.cs:86-92`: report the field's real `TypeCode` and `isLinked`.
- Test: `FieldTypeConversionMatrixTests.cs`, `RelationshipFieldFactsTests.cs`

- [ ] Step 1: write the failing tests:

```csharp
[Fact] public void Reference_NumberKey_Text_IsUnlink()                 // Kind ReferenceUnlink, Loss Some
[Fact] public void Reference_NumberKey_FormulaText_IsUnlinkToFormula()
[Fact] public void Unlinked_NumberKey_Number_IsRelink()
[Fact] public void Unlinked_NumberKey_FormulaNumber_IsReferenceToFormula()
[Fact] public async Task TextFieldThatIsARelationshipsReference_IsUnlinkedReference() // Role UnlinkedReference, ReferenceKeyTypeCode "Number"
```
- [ ] Steps 2–5: as above.

### Task 9: Apply unlink and relink, with preview counts

**Files:**
- Create: `Fields/TypeConversion/ReferenceLinkConverter.cs`:
  - **Unlink:** build `rowId → parent key value` (parent rows read with `GetRowsByIdsAsync` on the display key; a Record ID# key is the row id itself). Then `IFieldColumnConversionService.ConvertAsync(table, field, metadata, convert, ct)`, where `convert` maps the old parent id to its key and passes it through `FieldValueConverter` (key type → target). A value that can't be converted becomes blank.
  - **Unlink to a formula:** `DropAsync`, then save the field as that formula type with an empty expression.
  - **Relink:** each value → `KeyFieldResolver.ConvertToColumnType` + `GetIdsByColumnValuesAsync` (the matching rules in `CalculatedReferenceResolver.ResolveRowsAsync`). Then `ConvertAsync` to BIGINT, with `TypeCode = "Reference"` and `ResultTypeCode = target`. An unlinked formula field is first evaluated, as Formula → Scalar does, then matched.
- Modify: `ChangeFieldTypeCommandHandler.cs`: dispatch the three kinds.
- Modify: `PreviewFieldTypeChangeQueryHandler.cs`, with warnings:
  - "{N} record(s) will stop linking to {Parent}."
  - "{M} record(s) will link to {Parent} again; {K} value(s) match no {Parent} record and will be blank."
- Modify: `UpdateReferenceFormulaCommandHandler.cs`: accept an unlinked field (`Role UnlinkedReference`). It first turns it back into a Reference (BIGINT column, `TypeCode "Reference"`), then sets the formula, in one transaction.
- Test: `ReferenceLinkConverterTests.cs` (new):

```csharp
[Fact] public async Task Unlink_ToText_HoldsParentKey()                // parent key Record ID#: child row 1 → parent 8 → "8"
[Fact] public async Task Unlink_ToDate_FromNumberKey_IsBlank()         // unconvertible → null
[Fact] public async Task Relink_MatchesKeys_AndBlanksMisses()          // "8" → parent 8; "999" → null; preview counts M=1,K=1
[Fact] public async Task Relink_FromUnlinkedFormula_EvaluatesThenMatches()
[Fact] public async Task FormulaSave_OnUnlinkedField_RelinksThroughFormula()
```
- [ ] Steps 1–5: as above.

### Task 10: Frontend — the unlinked notice, preview warnings, relationship detail

**Files:**
- Modify: `field-detail.component.html/.ts`. For a field that is a relationship's reference but isn't linked, show the notice from the spec §6, with the fitting types listed. Hide the "Reference field options" card.
- Modify: relationship detail component: show the field's real type and "Not linked".
- The Change Type preview already renders the API warnings; no change is expected.
- Test: field-detail spec — `it('shows the not-linked notice for an unlinked reference field')`.
- [ ] Steps 1–5: as above.

---

## Final check (after each phase)

- Live test in PowerBase dev on a throwaway table, never on client data:
  - Phase 1:
    - Reference → Currency → Numeric (still linked)
    - Reference → Formula - Numeric hand-off: leave without saving, then save
    - calculated → Numeric (parents kept)
    - a parent key change keeps Currency
  - Phase 2:
    - Numeric reference → Text (lookups blank, preview count)
    - → Numeric (links again, misses blank)
    - delete a parent while the reference is unlinked (no false block)
- Update `docs/field-type-conversion.md` (Reference section).
- Correct the Reference section of `C:\PB-Frontend\FTC_Change_Type_Final_Report.docx` (tell the user if it was already sent).
