# Change Type → Lookup (Quickbase "Lookup - <type>") — design

Date: 2026-12-09. Status: draft for approval. Module: Field Type Conversion (Change Type).

## 1. Intent

Client feedback (30 Nov, "Needs verification"): "Changing a lookup field's type … or turning an existing field into a lookup
and choosing its reference field, must work." Changing a lookup's type already works (ComputedToScalar, 1 Dec). Turning a
field **into** a lookup does not exist in PowerBase. Quickbase has it (live test 4, 9 Dec, `C:\PB-Frontend\QB_Change_Type_Findings.md`):
every field's Change Type list ends with **"Lookup - <the field's own type>"**; applying it makes the field an unconfigured
lookup at once (values blank), and the reference field + a same-type parent "value field" are then chosen on the field page.

We build the same result, without the half-made state: the reference field and value field are chosen **in the Change Type
page**, and the field becomes a working lookup in one step.

## 2. Goals / non-goals / anti-goals

Goals
- A regular field (scalar or formula) on a child table can become a Lookup through Change Type, keeping its field id/fid, label,
  and every place that points at it (forms, reports, formulas, usage).
- Quickbase rule: the value field must hold the **same type** as the field (Text family ↔ Text family, Numeric ↔ Numeric, …).
- Clear warning before applying: current values are replaced by each record's parent value, and the field becomes read-only.

Non-goals
- Choosing a parent field of another type (the type would change too). Rejected by the user (9 Dec).
- Turning a field into a **Summary**, or into a lookup through an unlinked / missing relationship.
- Keeping the old stored values for an undo (Quickbase discards them; changing back later freezes the lookup's values, which
  ComputedToScalar already does).

Anti-goals (failure even if it "works")
- Any change in behaviour for existing lookups, Add Lookup, the relationship wizard, Lookup field options, reports, grid,
  export, summaries, formulas, search, imports or Power Flows.
- A lookup left without a relationship / source (the reason option 2 below was rejected).

## 3. Constraints

- New code goes in **new files** wherever possible; existing Change Type files get only the wiring a new conversion kind needs
  (matrix entry, handler branch, DTO field, preview warning, FE option + picker).
- Shared relationship/lookup code (LookupChain, LookupSourceCompatibility, LookupSourceRules, ReferenceLinkState,
  RelationshipFieldFactory, FieldValueTypes, SearchRefresher) is **called, not edited**. If a builder finds an edit unavoidable,
  stop and ask the user first.
- Backend build: `-c Release -p:BundledNETCoreAppPackageVersion=8.0.17`; tests with `--artifacts-path <scratch>`.
- No commit/push without the user's OK; never commit appsettings.

## 4. Approaches considered

1. **Choose the lookup inside Change Type (picked).** Picking "Lookup - X" shows Reference field + Value field pickers; the
   confirm popup warns; apply converts the field in place to a configured lookup. Same end state as Quickbase, never half-made.
2. **Exactly like Quickbase** (unconfigured lookup at once, configure later on the field page). Rejected: every lookup reader
   (grid, report SQL, export, summaries, formulas, search, compute worker) assumes a lookup has a relationship and source; a
   lookup without one risks breaking working modules.
3. **Create a new lookup via Add Lookup and delete the old field.** Rejected: field id/fid changes, so forms, reports and
   formulas using the field break.

User decisions (9 Dec): approach 1; same type only.

## 5. Behaviour

### 5.1 When "Lookup - X" is offered
Offered on a field when all hold (otherwise not listed, or listed blocked with the reason, as other targets are):
- The field is a regular stored field or a formula (not Lookup/Summary/Report Link/Reference/unlinked reference/system/
  Multi-select/button, not an unsupported type).
- Its table is the **child** of at least one relationship whose reference is **linked** (ReferenceLinkState.IsLinked).
- It is not a relationship key, not unique-locked, not the reference field of any relationship.
- At least one parent field across those relationships is a compatible source (5.2). If none: blocked, "No field of the same
  type on a parent table to look up."
Label: "Lookup - <the field's type label>" (e.g. "Lookup - Text", "Lookup - Numeric").

### 5.2 Pickers (Change Type page)
- **Reference field (in this table):** one entry per relationship where this table is the child and the reference is linked;
  shows the reference field label and the parent table name.
- **Value field (in the parent table):** parent fields that can be a lookup source (LookupSourceCompatibility.CanBeSource) and
  whose result type is compatible with the field's own value type (LookupSourceCompatibility.IsCompatible(FieldValueTypes.Of(field),
  resultType)), excluding fields whose lookup chain reaches this field (LookupSourceRules.ChainReachesAsync) or would exceed
  LookupChain.MaxLength.
- **Encryption (builder call, 9 Dec):** same as Add Lookup, which accepts encrypted sources and works in encrypted apps. The
  2 Dec block on encrypted Report Link / Summary sources exists because freezing copies decrypted values into a plain column;
  ToLookup copies nothing, so it does not apply. An encrypted field (or a field in an encrypted app) may become a lookup: its
  encrypted column is dropped. The live check includes an encrypted app (grid read through search, EncryptedRowFilter,
  summaries). If any of those paths does not handle the converted lookup, block encrypted fields/apps with a clear reason
  rather than change that shared code, and tell the user.
- **Text family (builder call, 9 Dec):** a Text-family field may look up any Text-family source (Text, Multi-line, Text
  multiple choice, formula Text), as Quickbase and Lookup field options already allow. The lookup takes the **source's**
  types from LookupChain.ResolveForNewLookupAsync (exactly as UpdateLookupSource does), so a Text field looking up a
  multiple-choice field shows "Text - Multiple Choice (lookup)", as Quickbase did in live test 4. Lookups of the converted
  field further down are updated by the existing RefreshLookupsOfAsync call (dependents of this field only; no other lookup
  changes).
- Same option-building logic as GetLookupSourceOptionsQueryHandler, in a new query for a non-lookup field.

### 5.3 Confirm popup (existing reason dialog)
Warning: "Changing this field to a lookup replaces its values with each record's {Value field} from the {Parent} table, and
the field can no longer be edited. Its current values can't be brought back." Plus, when the usage list shows forms, form
rules, imports or Power Flows that fill the field in: "Forms, rules, imports and flows that fill in this field will no longer
change it." The reason box starts empty, as every Change Type.

### 5.4 Apply (new ConversionKind.ToLookup)
All-or-nothing, like ToReportLink:
1. Re-validate the request target on the server (5.1/5.2 rules; never trust the client).
2. Build LookupSettings exactly as Add Lookup does: RelationshipId, ReferenceFid, SourceTableId, SourceFid, and
   SourceTypeCode/ResultTypeCode from LookupChain.ResolveForNewLookupAsync.
3. Drop the field's column (a formula has none: metadata only). TypeCode → Lookup; Unique, Required, Default cleared.
4. Field version + audit entry ("Field type changed: X from Text to Lookup …", with relationship and source), search refresh,
   usage reindex (field + relationship), same as the other kinds.
5. Materialize settings as a newly created lookup gets them (builder checks what RelationshipFieldFactory.CreateAsync sets).
6. The relationship's proxy is not changed.
Result DTO: rows scanned, values replaced (= rows), warnings.

**Preview (builder call, 9 Dec):** the preview request carries the same optional `lookupTarget`; with it, the server runs the
5.1/5.2/5.5 checks and returns blockers and the 5.3 warning. The "After" samples stay empty for ToLookup (no per-record
parent read in the preview); the popup's warning says what happens instead. The page calls preview when both pickers are set
and again if either changes.

### 5.5 Dependents
Same type family in and out, so formulas on the field, lookups of it in child tables and summaries over it keep working
(within the Text family the stored subtype may follow the source, see 5.2). Still checked:
- Lookups of this field become lookups of a lookup: if the chain would exceed LookupChain.MaxLength, block with the reason
  (ResolveForNewLookupAsync already enforces the cap for the field itself).
- Summaries over this field: if summarising a lookup isn't allowed by the existing summary rules, block with the reason.
- Report Links that match on this field: if matching on a lookup isn't supported, block with the reason.
- Broken formulas (analyzer) as today.

### 5.6 Afterwards
The field page shows it as a normal lookup ("Text (lookup)" etc.), Lookup field options work as for any lookup. Change Type on
it offers today's lookup targets (freeze into a plain field, formula, Report Link).

## 6. Where it changes (expected)

Backend (new files): `LookupTargetBuilder` (validate + settings), `GetLookupTargetOptionsQueryHandler` (+ DTOs), tests.
Backend (wiring in Change Type files): ConversionKind.ToLookup; matrix "Lookup" target + checks; ChangeFieldTypeCommandHandler
branch; preview/analyzer blockers + warning; request DTO `lookupTarget { relationshipPublicId, sourceFid }`; API endpoint for
the options.
Frontend: change-field-type component (option, two pickers, warning text), conversion service/models, specs.

## 7. Testing and regression safety

- Unit tests: matrix (offered/blocked cases), builder validation (each rule), handler apply (column dropped, settings, flags,
  audit), analyzer blockers, options query (same-type filtering, unlinked/encrypted/loop excluded).
- FE specs: option shown, pickers filter, request carries lookupTarget, warning texts.
- Full BE + FE suites must stay green apart from the known pre-existing failures (pb-filter-node ×3, pipeline fixture spec).
- Live check on an encrypted app as well: grid read through search, a filter, and a summary over the converted lookup.
- Live check (local, ZZ Change Type Test): Text → Lookup - Text through Department; Numeric → Lookup - Numeric; formula →
  lookup; blocked cases (key, reference, no relationship, other-type parent); then the existing Change Type scenarios
  (lookup freeze, reference Phase 2 round trip) re-run to prove nothing else moved.

## 8. Left to the builder

Exact names, file placement within TypeConversion/, API route shape (follow the Report Link target pattern), how 5.5's three
"if not supported" checks are answered by the existing code (read, don't change), materialize defaults.
