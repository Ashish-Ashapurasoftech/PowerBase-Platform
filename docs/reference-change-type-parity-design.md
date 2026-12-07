# Reference fields in Change Type: Quickbase parity — Design

Date: 4 Dec 2026. Replaces sections 6 (reference bullet) and 7.2 of `field-type-conversion-quickbase-parity-design.md`.
Evidence: `C:\PB-Frontend\QB_Change_Type_Findings.md` (live tests 1 Dec and 4 Dec 2026, YSL Dev Docs).

## 1. Why

- Change Type on a Reference offers only the one formula type that fits the parent's key (often just "Formula - numeric").
  Quickbase offers the full list.
- "Switch a reference between formula and normal" (3 Nov meeting) was built as a new "Parent record: Chosen by the user /
  Calculated by a formula" setting. Quickbase has no such setting: a reference becomes a formula, and back, through
  Change Type.

## 2. What Quickbase does (verified live)

| Change | Quickbase |
|---|---|
| Reference → any type | Offered: the same full list as every field. Applied at once, only the general caution. |
| Reference → a type that doesn't fit the key (Numeric ref → Text) | Still the reference, relationship kept, values kept, **nothing links** (lookups blank). Back to Numeric: links again. |
| Reference → Formula - Numeric | Formula box on the field page is **empty**; every record's reference is blank until a formula is saved there. Saving the formula links the records again. |
| Formula reference → Numeric | Values kept (the formula's last results), still linked. |

## 3. Decisions (user, 4 Dec 2026)

1. **Every type, like Quickbase.** A type that doesn't fit the parent's key keeps the parent's key value as plain data;
   the relationship stays but stops linking; changing back to a fitting type links the records again by key. The preview
   warns (Quickbase doesn't).
2. **Formula on the field page.** Choosing a formula type on Change Type opens the field page with an empty Formula box;
   the type and the formula are saved together when the formula is saved. Nothing changes before that (no blank gap).
   The "Parent record" option is removed.
3. **Shared code change approved:** `ReferenceResultTypeRefresher` resets a reference's type only when it no longer fits
   the new key.

## 4. States of a relationship's reference field

| State | Field | Column | Links |
|---|---|---|---|
| **Linked, picked** | `TypeCode = "Reference"`, `ReferenceSettings.ResultTypeCode` = shown type (fits the key) | BIGINT parent row id | Yes |
| **Linked, calculated** | as above + `FormulaExpression` (+ `FormulaResultType`) | BIGINT parent row id | Yes |
| **Unlinked** (new) | `TypeCode` = the chosen regular or formula type; still the relationship's `ReferenceFieldId` | the parent key value as that type (none for a formula) | No: lookups, summaries, report links and the parent link through it are blank |

"Fits the key" = `ReferenceFieldCompatibility.IsAllowed(keyType, target)`, key = relationship display key, else the parent
table's key, else Record ID# (counts as `Number`).

## 5. Transitions through Change Type

| From | To | Kind | What happens |
|---|---|---|---|
| Linked | fitting regular type | `ReferenceRetype` | `ResultTypeCode = target`. A calculated reference also drops its formula: each record keeps its current parent. No data moves. |
| Linked | fitting formula type | `ReferenceToFormula` | Hand-off to the field page (empty Formula box, or the current formula when already calculated). Saving runs `UpdateReferenceFormula`. |
| Linked | type that doesn't fit | `ReferenceUnlink` | New column of the target type holding each record's parent key value, converted by the normal value rules (unconvertible → blank). `TypeCode = target`. Preview: "N records will stop linking to <Parent>". |
| Linked | formula type that doesn't fit | `ReferenceUnlinkToFormula` | Becomes that formula type with an empty formula (as Quickbase); unlinked. Preview warns. |
| Unlinked | fitting regular type | `ReferenceRelink` | Each value looked up as the parent's key (the calculated-reference matching rules); BIGINT column; `TypeCode = "Reference"`, `ResultTypeCode = target`. No match → blank. Preview: "M records will link again, K values match no parent". |
| Unlinked | fitting formula type | `ReferenceToFormula` | Same hand-off; saving the formula turns the field back into a linked, calculated reference. |
| Unlinked | type that doesn't fit | existing kinds | An ordinary Change Type of a plain field; it stays unlinked. |

Blocked for a relationship's reference field (linked or unlinked), each with a reason: **Report Link** (no column, the
relationship would have no field), **Multi-select Text** (PowerBase can't change it back, so the relationship could never
link again). Other blocks stay as they are (keys, unique locks, encryption).

## 6. Field page

- The "Parent record" option and its confirm dialog are removed.
- A calculated reference shows a **Formula** box (as formula fields do) under Reference field options; saving a changed
  formula asks for confirmation (it re-links records) and runs `UpdateReferenceFormula`.
- Hand-off from Change Type (`?referenceFormula=<targetType>`): the Formula box opens empty (or with the current formula),
  with a note "Nothing changes until you save the formula". Leaving without saving changes nothing.
- An unlinked reference field shows a notice: "This field is the reference field of the relationship to <Parent>, but its
  type doesn't fit <Parent>'s key (<key type>), so records don't link. Change its type to <fitting types> to link them
  again."
- Type label of a calculated reference: "Formula - <type> (Reference)".

## 7. Non-goals

- A parent key change that makes an unlinked field's type fit again does not re-link it automatically (Quickbase would,
  because it stores key values). Change Type re-links it.
- No background job: all conversions run while the user waits, all-or-nothing, like Formula → Scalar.
