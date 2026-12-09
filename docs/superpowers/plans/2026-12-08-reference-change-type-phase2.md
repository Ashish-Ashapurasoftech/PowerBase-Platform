# Reference Change Type — Phase 2 (unlinked state, exact Quickbase) Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** A relationship's reference field can change to every type, like Quickbase: a type that doesn't fit the parent's key
"unlinks" the field (key values kept as plain data, nothing joins through it), changing back to a fitting type relinks it, a
formula type applies at once with an empty formula, and a parent key change blanks unlinked fields.

**Architecture:** One rule, `ReferenceLinkState.IsLinked(AppField?)` (TypeCode `Reference`, not deleted), gates every path that
reads a reference column as a parent row id. Change Type gets a new role (`UnlinkedReference`) and three kinds (`ReferenceUnlink`,
`ReferenceUnlinkToFormula`, `ReferenceRelink`); `ReferenceToFormula` stops handing off and applies at once. One new converter,
`ReferenceLinkConverter`, moves the data. Supersedes Tasks 7–10 of `2026-12-04-reference-change-type-parity.md`.

**Tech Stack:** .NET 8 (xUnit, `tests/PowerBase.UnitTests`), Angular (vitest via `ng test`), SQL Server.

**Spec:** `docs/reference-change-type-parity-design.md` §4–§8 (§8 = the 8 Dec decisions, which win where they differ).
Evidence: `C:\PB-Frontend\QB_Change_Type_Findings.md` "Live test 3".

## Global Constraints

- Branch `prashantrai` in both repos, on latest develop (`1e1ae2f4` BE, `1b64106c` FE). **Never commit or push without the user's OK.**
- **Never stage or commit** `src/PowerBase.API/appsettings*.json` or `src/PowerBase.Migrator/appsettings*.json` (local secrets; they are currently staged — commit by explicit paths only).
- Build/test BE: `dotnet test tests/PowerBase.UnitTests -c Release -p:BundledNETCoreAppPackageVersion=8.0.17 --artifacts-path <scratch>` (Debug runs the Migrator and hangs).
- Test FE: `npx ng test --watch=false --include=<spec>`; type check `npx tsc --noEmit -p tsconfig.app.json`.
- "Linked" = `ReferenceLinkState.IsLinked(field)`; "fits the key" = `ReferenceTypeFit.Fits(keyTypeCode, target)`; key = `FieldConversionConstraints.ReferenceKeyTypeCode`.
- No confirmation popup. Copy (verbatim, spec §8.6):
  - Multi-select source: `You can't change the type of a Multi-select Text field`
  - Set Key warning: `Warning: Because {Table} is the parent table in one or more relationships in this application, changing its Key Field will require PowerBase to make significant changes to other tables in this application.`
  - Set Key confirm: title `Are you sure?`, body `In order to change the Key Field for this table, significant changes will be made to other tables.` / `Are you sure you want to continue?`, buttons `Set Key` / `Cancel`.
  - Not-linked notice: `This field is the reference field of the relationship to {Parent}, but its type doesn't fit {Parent}'s key ({key type}), so records don't link. Change its type to {fitting types} to link them again.`
- Fields used by "Lookup used as a reference" (hidden Reference with `ReferenceSettings.SourceLookupFid`, the Lookup with `UsedAsReferenceFid`, and the upstream reference the Lookup pulls through) are **blocked** from unlink/retype with `LookupAsReference.FindTypeChangeProblemAsync`'s reasons.

## Review Focus

1. **Text that looks like a row id.** An unlinked Text field holding "8" must not link to parent row 8 anywhere (projector, `__rid`, child list filter, `ReferenceWriteValidator`). Tests in Tasks 1–2 use the value `"8"` on purpose.
2. **Deleting a parent while a child relationship is unlinked** must not throw (SQL compared NVARCHAR to BIGINT) and must not be blocked. Task 1.
3. **Deleting a relationship whose reference is unlinked** must keep the field and its values, not revert/restore it. Task 2.
4. **Relink where some values match no parent / two parents share a key** → blank / first match per the resolver's existing rule, no exception. Task 4.
5. **Reports, filters and sorts on a lookup through an unlinked reference** return blank, not a SQL error. Task 1 (`LookupColumnExpr`).

---

### Task 1: Link gate — shared rule + SQL paths

**Files:**
- Create: `src/PowerBase.Application/Relationships/ReferenceLinkState.cs`
- Modify: `src/PowerBase.Infrastructure/Repositories/RecordRepository.cs` — `AggregateByReferenceAsync` :1504, `ListValuesByReferenceAsync` :1563, `ListRowsByReferenceAsync` :1611, `RangeValueExpr` :1850 (lookup-of-range branch :1861-1868), `LookupColumnExpr` :1877 and its callers :1840, :3495, :3734, :3846
- Modify: `src/PowerBase.Application/Relationships/ParentDeleteGuard.cs:12-37` (+ callers `DeleteRecordCommandHandler.cs:69`, `BulkDeleteRecordsCommandHandler.cs:86,:165` pass child fields)
- Test: `tests/PowerBase.UnitTests/Relationships/ReferenceLinkStateTests.cs` (new), `ParentDeleteGuardTests.cs`, a new `tests/PowerBase.UnitTests/Infrastructure/RecordRepositoryUnlinkedSqlTests.cs` (SQL-text tests)

**Interfaces:**
- Produces: `public static class ReferenceLinkState { public static bool IsLinked(AppField? referenceField); public static bool IsLinked(IReadOnlyList<AppField> childFields, int referenceFid); }` — the second finds the field by `Fid`.
- Produces: `LookupColumnExpr(AppField lookup, string rowAlias, IReadOnlyDictionary<int, AppField> fieldLookup)`; emits `CAST(NULL AS <lookup sql type>)` when the lookup's `ReferenceFid` isn't linked.

- [ ] **Step 1: Write the failing tests**
  - `IsLinked_Reference_True`, `IsLinked_TextField_False`, `IsLinked_Deleted_False`, `IsLinked_Missing_False`
  - `AggregateByReference_UnlinkedReference_ReturnsEmptyWithoutQuery` (fieldLookup has the ref as Text; repository returns empty/0 before building SQL)
  - `LookupColumnExpr_UnlinkedReference_EmitsNull` (generated SQL contains `NULL` and no `= c.f_{refFid}`)
  - `RangeValueExpr_LookupThroughUnlinked_EmitsNull`
  - `ParentDeleteGuard_SkipsUnlinkedRelationship` (child ref is Text holding `"8"`; delete of parent 8 not blocked, `AggregateByReferenceAsync` never called)
- [ ] **Step 2: Run them; they fail.**
- [ ] **Step 3: Implement.** `AggregateByReference`/`ListValues`/`ListRows`: when `fieldLookup`/`fields` is given and the ref isn't linked, return empty/0. `ParentDeleteGuard` takes the child fields per relationship (`IAppFieldRepository.ListByTableAsync`) and skips unlinked. `CountReferencingAsync` is unused — leave it.
- [ ] **Step 4: Run the full unit suite; all pass.**
- [ ] **Step 5: Commit (list files; ask the user first).**

### Task 2: Link gate — projector, queries and services

**Files (each returns blank/empty/false, or refuses, when the reference isn't linked):**
- `Relationships/RelationalProjector.cs`: lookups `ProjectReferencesAndLookupsAsync` :169 (load child fields once; skip lookups whose `ReferenceFid` isn't linked), summaries gate right after :598 (Count 0, Exists false, others null — as :588-591), `ResolveLookupValuesAsync` :1334-1362
- `Relationships/ReferenceRelinkService.cs` `TargetsAsync` :353-379 (skip unlinked)
- `Relationships/Queries/GetParentRecordQueryHandler.cs:57-63` (null)
- `Relationships/Queries/GetChildRecordsForParentQueryHandler.cs:97-104` (empty; also covers Report Link "related" views through `FilterFid`)
- `Relationships/EncryptedRowFilter.cs` `WithLookupValue` :161-195; `EncryptedSummaryAggregator` `Aggregate` :24 / `MatchingRows` :65 (blank)
- `GetParentOptionsQueryHandler.cs` after :154 (empty result), `IsParentAllowedQueryHandler.cs:60` (false), `GetControllingFillQueryHandler.cs:47-50` (none), `Forms/RecordPickerRules.cs:23` (no relationship)
- `Relationships/ReferenceWriteValidator.cs` `LookupValueAsync` :212-241: return `(true, null)` when the reference isn't linked (drop the `SourceTableId` fallback for that case)
- `Records/RecordResult.cs:51-54`: no `__rid` when the lookup's reference isn't linked
- `UpdateReferenceFilterCommandHandler.cs:54`, `UpdateLookupSourceCommandHandler.cs:63`, `AddLookupFieldsCommandHandler.cs:42`, `SummarySettingsBuilder.Build` :26: `ValidationException` `This relationship's reference field doesn't link (its type doesn't fit the parent's key).`
- `DeleteRelationshipCommandHandler.cs:76-145`: an unlinked reference field is kept as it is (no `RevertToNumberFieldAsync` / `TryRestoreOriginalFieldAsync`)
- `Relationships/Queries/RelationshipQueriesHandler.cs:86-92`: report the field's real `typeCode` and add `isLinked` to `RelationshipDto`
- Test: one test per path in its existing class (`RelationalProjectorTests`, `PermissionAwareRelationalProjectorTests`, `ReferenceRelinkServiceTests`, `GetParentRecordQueryHandlerTests`, `EncryptedRowFilterTests`, `ReferenceWriteValidatorLookupTests`, …), named `…_WhenReferenceIsUnlinked_…`; every fixture's unlinked field is Text holding `"8"` with a parent row 8 present.

**Interfaces:** Consumes `ReferenceLinkState` (Task 1). Produces `RelationshipDto.IsLinked` (bool) for Task 6.

- [ ] Steps 1–5 as Task 1.

### Task 3: Unlinked role and the new kinds in the matrix

**Files:**
- Modify: `Fields/TypeConversion/ConversionCheck.cs:4-26` — add `ReferenceUnlink`, `ReferenceUnlinkToFormula`, `ReferenceRelink`; add `RelationshipRole.UnlinkedReference` (:56)
- Modify: `Fields/TypeConversion/RelationshipFieldFacts.cs:81-92` — a field that is some relationship's reference (`r.ReferenceFieldId == field.Id`) but isn't linked gets `Role = UnlinkedReference` + `ReferenceKeyTypeCode`; for Reference/Unlinked roles set `RoleBlockedReason` from `LookupAsReference.FindTypeChangeProblemAsync` (hidden reference, the Lookup, and the upstream reference a Lookup-as-reference pulls through)
- Modify: `Fields/TypeConversion/FieldTypeConversionMatrix.cs` `CheckRelationshipRole` :141-183:
  - Reference + fitting regular → `ReferenceRetype` (as now); + fitting formula → `ReferenceToFormula` (now applied at once, loss `Some`)
  - Reference + non-fitting regular (incl. `ReportLink`, `MultiSelect`) → `ReferenceUnlink`, loss `Some`; + non-fitting formula → `ReferenceUnlinkToFormula`, loss `Some` (remove the :148-156 blocks)
  - UnlinkedReference + fitting regular → `ReferenceRelink`; + fitting formula → `ReferenceToFormula`; + non-fitting → the normal kind for its type
  - Any MultiSelect source → blocked `You can't change the type of a Multi-select Text field`
- Modify: `GetFieldTypeChangeTargetsQueryHandler.cs:45-46` — `includeBlocked` also for `UnlinkedReference`
- Test: `FieldTypeConversionMatrixRelationshipTests.cs`, `RelationshipFieldFactsTests.cs`, `FieldTypeChangeTargetsTests.cs`

**Interfaces:** Produces the three `ConversionKind`s and `RelationshipRole.UnlinkedReference` for Task 4.

- [ ] **Step 1: Write the failing tests**
  - `Reference_NumberKey_Text_IsUnlink`, `Reference_NumberKey_ReportLink_IsUnlink`, `Reference_NumberKey_MultiSelect_IsUnlink`
  - `Reference_NumberKey_FormulaText_IsUnlinkToFormula`, `Reference_NumberKey_FormulaNumber_IsReferenceToFormula`
  - `Unlinked_NumberKey_Number_IsRelink`, `Unlinked_NumberKey_FormulaNumber_IsReferenceToFormula`, `Unlinked_NumberKey_Date_IsNormalKind`
  - `MultiSelectSource_AnyTarget_IsBlocked` (reason exactly as in Global Constraints)
  - `TextFieldThatIsARelationshipsReference_IsUnlinkedReference`
  - `HiddenReferenceOfLookupAsReference_IsBlocked`, `UpstreamReferenceOfLookupAsReference_IsBlocked`
- [ ] Steps 2–5 as Task 1.

### Task 4: Moving the data — ReferenceLinkConverter + handler

**Files:**
- Create: `Fields/TypeConversion/ReferenceLinkConverter.cs`
- Modify: `Fields/Commands/ChangeFieldType/ChangeFieldTypeCommandHandler.cs` — dispatch before :101 (replace the :88-92 "Write the formula on the field page" throw); keep `ReferenceResultTypeRefresher` at :196
- Modify: `PreviewFieldTypeChangeQueryHandler.cs:41-49` — the new kinds return a plain preview (no extra warnings)
- Modify: `Relationships/Commands/UpdateReferenceFormula/UpdateReferenceFormulaCommandHandler.cs:91` — also accept a Reference whose `FormulaExpression` is empty (just converted), and an unlinked formula-type field of a relationship (turn it back into `TypeCode "Reference"` + BIGINT column, then the normal path)
- Modify: `Relationships/CalculatedReferenceResolver.cs` — an empty `FormulaExpression` resolves every row to null (no parse error)
- Test: `tests/PowerBase.UnitTests/Fields/TypeConversion/ReferenceLinkConverterTests.cs` (new), `UpdateReferenceFormulaEdgeCaseTests.cs`

**Interfaces:**
- Consumes: `IFieldColumnConversionService.ConvertAsync(table, field, metadata, convert, ct)`, `DropAsync(table, field, metadata, ct)`; `GetRowsByIdsAsync`; `KeyFieldResolver.ResolveDisplayKey/ConvertToColumnType`; `GetIdsByColumnValuesAsync`; `FieldValueConverter.Convert(raw, sourceType, targetType, context)`.
- Produces: `ReferenceLinkConverter.UnlinkAsync(AppTable, AppField, Relationship, string targetTypeCode, ct)`, `UnlinkToFormulaAsync(…)`, `RelinkAsync(AppTable, AppField, Relationship, string targetTypeCode, ct)`, `ToEmptyFormulaAsync(AppTable, AppField, Relationship, string formulaTypeCode, ct)`.

Behaviour (spec §8):
- **Unlink:** row → parent id → parent key value (`GetRowsByIdsAsync` on the key; Record ID# key = the id) → `FieldValueConverter` (key type → target) → new column of the target type; `TypeCode = target`. `ReportLink`: no column, every value gone. `MultiSelect`: each value one item.
- **UnlinkToFormula:** `DropAsync`, `TypeCode = formula type`, empty expression.
- **Relink:** each value → `ConvertToColumnType` → `GetIdsByColumnValuesAsync` (matching rules of `ResolveRowsAsync`, Text→Number first number via `FieldValueConverter`) → BIGINT column; `TypeCode "Reference"`, `ResultTypeCode = target`; no match → null.
- **ToEmptyFormula (Reference → fitting formula):** column set to NULL for every row; `FormulaExpression = ""`, `FormulaResultType = formula type`; stays `TypeCode "Reference"` (calculated). Saving a formula on the field page relinks (existing `UpdateReferenceFormula`).

- [ ] **Step 1: Write the failing tests**
  - `Unlink_ToText_HoldsParentKey` (Record ID# key: child row 1 → parent 8 → "8")
  - `Unlink_ToDate_FromNumberKey_IsBlank`
  - `Unlink_ToReportLink_DropsValues`, `Unlink_ToMultiSelect_OneItemEach`
  - `Relink_MatchesKeys_AndBlanksMisses` ("8" → 8; "Sales" → null; "Dept 11" → 11)
  - `ReferenceToFormula_AppliesAtOnce_EmptyFormula_AllParentsBlank`
  - `FormulaSave_OnEmptyCalculatedReference_Relinks`
  - `FormulaSave_OnUnlinkedFormulaField_TurnsBackIntoReference`
- [ ] Steps 2–5 as Task 1.

### Task 5: Parent key change blanks unlinked references

**Files:**
- Create: `Relationships/UnlinkedReferenceBlanker.cs` — `public static Task BlankForParentAsync(AppTable parent, IRelationshipRepository, IAppTableRepository, IAppFieldRepository, IFieldColumnConversionService, CancellationToken)`: for each relationship whose parent is `parent` and whose reference field isn't linked, set its column to null (no column → nothing).
- Modify: `Fields/Commands/SetKey/SetKeyCommandHandler.cs` after :140, `Relationships/Commands/UpdateDisplayKey/UpdateDisplayKeyCommandHandler.cs` after :86
- Test: `SetKeyCommandHandlerTests.cs` `SetKey_BlanksUnlinkedChildReference_KeepsLinkedParents`; `UpdateDisplayKeyCommandHandlerTests.cs` `UpdateDisplayKey_BlanksUnlinkedReference`
- [ ] Steps 1–5 as Task 1.

### Task 6: Frontend

**Files:**
- `pages/apps/table-settings/fields/change-field-type/change-field-type.component.{ts,html}`:
  - remove the `?referenceFormula` hand-off (`onTargetChange` :147-176, `goToReferenceFormula` :178-183); every kind applies through the normal Change Type call; after `ReferenceToFormula`/`ReferenceUnlinkToFormula`, open the field page (as Quickbase lands on the field page)
  - caution box html :73-104: always Quickbase's two paragraphs (drop the usage-summary variants)
  - the Multi-select reason shows as the page error, not a list item
- `field-detail/field-detail.component.{ts,html}`:
  - drop the `referenceFormula` consumer (`applyField` :1451-1468, `reference-formula.ts`)
  - a calculated reference with an empty formula shows the Formula box empty (save = `updateReferenceFormula`)
  - unlinked field: load the owning relationship by publicId (`loadOwningRelationship` :1176-1199 also for non-Reference fields that the relationships list returns with role `reference`), show the not-linked notice (copy in Global Constraints) with the fitting types
- `fields/table-fields-settings.component.{ts,html}` `confirmSetKeyWithRelationshipWarning` :1016-1029: Quickbase's warning + `Are you sure?` step (copy in Global Constraints); shown whenever the table is a parent (not only when it has records)
- `relationships/relationship-detail/relationship-detail.component.ts` `typePrefix`/`typeSuffix` :109-147: use the DTO's real `typeCode`; show `Not linked` when `isLinked` is false
- Test: `change-field-type.component.spec.ts`, `field-detail.component.spec.ts`, `table-fields-settings.component.spec.ts`, `relationship-detail.component.spec.ts` — one `it` per bullet; `npx tsc --noEmit -p tsconfig.app.json` clean
- [ ] Steps 1–5 as Task 1.

### Task 7: Live check and docs

- Live, on ZZ Change Type Test › Employees.Department (API restarted by the user):
  1. Numeric reference → Text: lookups blank, values = parent key
  2. edit values "Sales"/"0010"/"8" → back to Numeric: "Sales" blank, others link
  3. → Multi-select: unlinked; Change Type on it shows the Multi-select message
  4. a second reference → Report Link → back: all blank
  5. → Formula - Numeric: applied at once, every parent blank; save `[Record ID#]`-based formula → links
  6. unlinked field + parent Set Key (warning + Are you sure?) → unlinked values blank, linked parents kept
  7. delete a parent while unlinked: allowed; delete the relationship while unlinked: field and values kept
- Update `docs/field-type-conversion.md` (Reference section), `C:\PB-Frontend\FTC_Change_Type_Final_Report.docx`, `C:\PB-Frontend\FTC_Module_Points_Tracker.xlsx`.
