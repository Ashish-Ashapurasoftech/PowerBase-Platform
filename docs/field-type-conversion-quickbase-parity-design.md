# Change Type: Quickbase parity for relationship fields and missing types — Design

Status: draft for approval · 1 Dec 2026
Related: `docs/field-type-conversion.md` (current rules), `C:\PB-Frontend\QB_Change_Type_Findings.md` (Quickbase research
and live tests).

## 1. Why

The Change Type module was built for regular and formula fields. Relationship fields (Reference, Lookup, Summary,
Report Link) and a few target types were left out. PowerBase replicates Quickbase, and Quickbase offers Change Type on all
of them, so users expect it here too. The rules below come from what Quickbase was seen to do live in YSL Dev Docs.

## 2. What Quickbase does (the behaviour to copy)

| Field | Quickbase, observed live |
|---|---|
| Lookup → a regular type | Becomes an ordinary editable field; **keeps every current value**; stops following the parent. |
| Summary → a regular type | Same: **keeps every current value**; stops recalculating. |
| Report Link → a regular type | Becomes a regular field holding **the value the link matched on** (e.g. the record's own Record ID#). |
| Reference → another type | **Stays the reference** and keeps its values; the relationship remains. If the new type doesn't fit the parent's key, records silently stop linking. |
| File Attachment → any type | Allowed (Quickbase's help says otherwise; the live app allows it). |
| Any field → Multi-select Text, Report Link, File Attachment | Allowed targets. |
| From Multi-select Text, List - User, Address, built-in fields; multi-select lookups and summaries | Not allowed. |

## 3. Goals

1. **Lookup → any supported type**, keeping current values.
2. **Summary → any supported type**, keeping current values.
3. **Report Link → any supported type**, holding the matched value.
4. **Reference → the formula type that fits the parent's key** (a calculated reference), keeping the relationship.
5. **File Attachment → any supported type** (today: only Text / Multi-line / formula).
6. **Multi-select Text as a target** (from any type that has values).
7. **Report Link as a target.**

## 4. Non-goals

- Key-field type list (Email, Multiple choice, Time of Day, User as keys): shared Set Key and relationship code; a
  separate change that needs its own approval.
- Types PowerBase doesn't have: iCalendar, vCard, Predecessor, Work Date, Formula - Multi-select Text, Formula - List User.
- Quickbase's "Lookup - <type>" option (turning a regular field into a lookup).
- Changing the type **from** Multi-select, List-user/Multi-user, Address, system fields; multi-select lookups/summaries
  (Quickbase blocks these too).

## 5. Anti-goals (a failure even if it "works")

- A relationship that silently stops linking (the Quickbase behaviour we deliberately don't copy).
- Values a user could see before the change disappearing without a destructive warning.
- Editing shared services (record repository, projector, formula engine, Set Key) for this feature without the user's OK.
  New behaviour lives in new files under `Fields/TypeConversion`; existing services are only called.

## 6. Decisions taken (by the user)

- **Lookup / Summary / Report Link keep their values** when they change type (Quickbase parity).
- **Reference: only the formula type that fits the parent's key is offered** (no regular types). The relationship
  always keeps working.
- Testing in Quickbase only in YSL Dev Docs; other YSL apps stay read-only.

## 7. Behaviour in PowerBase

### 7.1 Freezing a computed field (Lookup, Summary, Report Link → a regular type)

Lookup, Summary and Report Link have no column; their value is worked out on every read. Changing their type:

1. Reads each record's **current value exactly as users see it** (the existing read path), a chunk at a time.
2. Creates the physical column for the target type.
3. Writes each value through the existing value rules (`FieldValueConverter`) from the field's value type
   (`ResultTypeCode`) to the target type — the same conversion a regular field of that type would get.
4. Switches the field to the target type: `TypeCode` changes, the relationship settings are dropped, the field becomes
   editable and no longer belongs to the relationship.
5. Housekeeping the module already does or has helpers for: if it was the relationship's **proxy**, the proxy role
   passes to the next lookup (`ReferenceProxyRules.ReassignIfRemovedAsync`); lookups of this field (chains) get the new
   source type (`FieldValueTypes.RefreshLookupsOfAsync`); usage index, field version history, audit log, search index.

Report Link's "current value" is the value it matches on: the field named by `ReportLinkSettings.SourceFid`, or the
record's Record ID# when that is empty (the default for links made by a relationship).

To a **formula** target: no values are frozen (a formula computes its own); the field becomes a formula with an empty
expression, like Scalar → Formula today (destructive warning).

### 7.2 Reference → a fitting formula type (decided: formula targets only)

A PowerBase reference always stores the parent's row id; its regular "type" is only how it is shown, and shared code
(`ReferenceResultTypeRefresher`) keeps that equal to the key's type. So Change Type on a reference offers **only the
formula type that fits the key** (the user decided; regular types are not offered):

- Text-like key → Formula - Text
- Number / Currency key (incl. Record ID#) → Formula - Numeric
- Date key → Formula - Date, Formula - Date / Time

The key is the relationship's display key (`Relationship.DisplayKeyFieldId`) when set, else the parent table's key;
Record ID# counts as Number (the rule `CreateRelationship` already uses).

Choosing it makes the reference **calculated by a formula**: the work stashed as "Reference Formula - 3 Nov"
(`UpdateReferenceFormula`). Change Type hands over to that flow: the user enters the expression, it must return the key's
type, and every record is re-linked to the parent its formula returns. The relationship, lookups and summaries stay.
Switching back is that feature's "Chosen by the user" option. This part waits until that stash is brought back.

### 7.3 File Attachment → any type

The file name(s) are the value, read as text, then the normal text rules apply (as File → Text works today).

### 7.4 To Multi-select Text

- Each value is read as text and split into items on `;` (Quickbase's multi-select separator; also the separator in
  YSL exports), items trimmed, blanks and repeats dropped.
- The field's choices are built from the distinct items (same approach and cap as Single-select, `SelectChoiceBuilder`).
- Stored as the JSON array PowerBase already uses for Multi-select.

### 7.5 To Report Link

Values are discarded (destructive warning). Because `ReportLinkSettingsValidator` requires a target, the Change Type page
asks for the **target table and the matching field** when Report Link is chosen (my call), so the field is never saved
broken. Display options keep their defaults and can be edited on the field page afterwards.

### 7.6 What stays blocked

From: Multi-select, Multi-user, Address, Action buttons, ranges, system fields, encrypted fields (as today),
Multi-select lookups and Combined Text summaries (multi-value results). Lookups/summaries whose source field is
encrypted: blocked in this round (my call: the frozen value would have to be stored encrypted, which the module doesn't
do yet).

## 8. Approaches considered for freezing (7.1)

| Approach | Trade-off |
|---|---|
| **A. Read through the existing read path** (the record list / projector used by the grid), a chunk at a time, then write the values | Values are exactly what users saw, including lookup chains, summary filters, Combined Text, decrypted sources. Slower on very large tables (one read per chunk). |
| B. One set-based SQL statement per field (UPDATE child from parent, GROUP BY for summaries) | Fast on millions of rows, but re-implements lookup and summary logic in SQL; any difference means frozen values that don't match what users saw. |

**Chosen: A** (my call; the user can override). Correctness over speed. It runs **synchronously, all-or-nothing**, the
same way Formula → Scalar already does (`FieldTypeChangePlanner.EvaluateFormulaAsync`): the API contract and the page
flow stay as they are. There is no generic background field job to reuse; a background mode is a later step if very
large tables need it. B can be added later for plain lookups if speed becomes a problem.

**Soft-deleted records (my call):** the freeze covers them too when the existing read path can be called on those rows
without changing it (the conversion service already converts soft-deleted rows so a restored record keeps its value).
If it can't, deleted rows come back blank after a restore, and the preview says so.

## 9. Constraints

- New code in `src/PowerBase.Application/Fields/TypeConversion/` (and Infrastructure for SQL); only DI/route wiring
  touches existing files. Any edit to a shared service needs the user's OK first.
- Frontend: `change-field-type` page and `field-detail` (Change Type link shown for the new field kinds), repo
  `C:\PB-Frontend\PB-Frontend`.
- Nothing is committed or pushed without the user's permission.
- The reference-formula part depends on the stash "Reference Formula - 3 Nov" (backend + frontend).

## 10. Phases (order agreed in principle)

1. **Rules only**: File → any type; Multi-select as a target.
2. **Freeze step + Lookup** → any type.
3. **Summary** → any type (reuses the freeze step).
4. **Report Link** → any type; **to Report Link** as a target.
5. **Reference → its fitting formula type**, once the "Reference Formula - 3 Nov" stash is back.
6. (Separate approval) key-field types.

Each phase: unit tests, frontend, and a live check in the local dev app against a scratch app.

## 11. Left to the builder

- Chunk size, and the row count above which freezing runs as a background job.
- Exact warning texts in the preview (must say values are kept and the field leaves the relationship, or that values
  are discarded).
- How the preview shows sample frozen values.
