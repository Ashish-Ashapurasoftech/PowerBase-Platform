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

## 8. Phase 2 decisions (user, 8 Dec 2026) — supersede §5 and §6 where they differ

Evidence: `C:\PB-Frontend\QB_Change_Type_Findings.md`, "Live test 3" (8 Dec 2026, YSL Dev Docs).

1. **Exact Quickbase, no confirmation popup.** Change Type applies at once after the page's caution, as Quickbase does.
   The preview's extra warnings/counts are not shown.
2. **Every type is offered on a relationship's reference field**, including Report Link and Multi-select Text.
   - A type that fits the key: as Phase 1 (relabel, stays linked).
   - A type that doesn't fit: the field is **unlinked** (§4): relationship kept, each record keeps its parent's key value
     converted by the normal value rules (unconvertible → blank), lookups/summaries through it blank.
   - **Report Link**: unlinked, every value blank (Quickbase: values blank, and blank again after changing back).
   - **Multi-select Text**: unlinked, each value kept as one item. A Multi-select field can't be changed to any type
     (Quickbase refuses too), so it stays unlinked for good.
3. **Changing an unlinked field back to a fitting type relinks it**: each value is matched to the parent's key (the
   calculated-reference matching rules); no match → blank. Text → Number takes the first number ("Dept 11" → 11).
4. **Reference → any formula type is applied at once, as Quickbase**: the field becomes that formula with an **empty
   formula**; every record's parent is blank until a formula is saved on the field page. A formula that fits the key keeps
   the field a (calculated) reference; saving the formula relinks. This replaces Phase 1's field-page hand-off
   (`?referenceFormula=`). A formula type that doesn't fit: unlinked with an empty formula.
5. **Parent key change** (table key or relationship display key): linked references keep their parents (as today);
   **unlinked references are blanked** (Quickbase replaces the reference field and the unlinked values are lost); no
   automatic relink.
6. **Quickbase wording, PowerBase instead of Quickbase:**
   - Change Type page caution, always the plain text: "Changing a field type converts all the data in the field to fit the
     new field type. If the data cannot be converted, it is lost. To prevent the loss of data, copy the field that you want
     to change, and make changes to the copy first." / "Even if data is not lost, changing the field type may cause
     problems if the field is used elsewhere (such as a formula). If you are unsure where this field is used, check the
     field usage."
   - Multi-select source: "You can't change the type of a Multi-select Text field".
   - Set Key on a table that is a parent: "Warning: Because {Table} is the parent table in one or more relationships in this
     application, changing its Key Field will require PowerBase to make significant changes to other tables in this
     application." then "Are you sure?" — "In order to change the Key Field for this table, significant changes will be
     made to other tables. Are you sure you want to continue?" with Set Key / Cancel.
7. The field page shows the "not linked" notice of §6 for an unlinked reference field.

**Update 8 Dec 2026 (user, after the live check): §8.1 "no confirmation popup" is replaced.** Every Change Type asks for
confirmation with a reason the user types (the reason box starts empty), as before Phase 2. A reference change that
unlinks or empties the link also shows a warning in that confirmation, naming "the {Parent} table":
- unlink: "Changing this field to {Type} will stop it linking to the {Parent} table. Lookups and summaries through it will be
  blank until you change it back."
- Report Link / Multi-select: "Changing this field to {Type} will stop it linking to the {Parent} table, and this can't be
  undone. Changing it back later won't link the records again; each record's parent would have to be picked again."
- formula with no saved formula: "Every record's link to the {Parent} table will be blank until you save a formula for this field."
