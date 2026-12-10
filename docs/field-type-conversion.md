# Field Type Conversion ("Change Type") — Spec

Quickbase-compatible field type conversion for PowerBase (scope §10.1 Formula → Scalar, §10.2 Scalar → Scalar).
This file is the source of truth for the conversion rules. The code that implements them lives in
`src/PowerBase.Application/Fields/TypeConversion/` (new, isolated module — existing field/record code is not modified
by Phase 1), and the tests that pin them are in `tests/PowerBase.UnitTests/Fields/TypeConversion/`.

## General rules
- The system attempts a typecast. If it fails, the value becomes **NULL** (shown blank).
- **No record is ever deleted.** Only the one field's values change.
- **Any → Text is always retained.**
- The operation is logged (audit `SchemaChanged`, Phase 3).
- "First occurrence" rule: when text holds more than one candidate (number, date, time, email, phone), the first one
  wins and the rest is ignored (`test12_27` → `12`).

## Supported types
| | Codes |
|---|---|
| Scalar | Text, TextMultiLine, RichText, SingleSelect, Number, Currency, Percent, Rating, Date, DateTime, Time, Duration, Boolean, Email, Phone, Url, File, User |
| Target only | MultiSelect: a field can become one, but a Multi-select field can't change type |
| Formula | Formula_Text, Formula_Number, Formula_Date, Formula_DateTime, Formula_Duration, Formula_Bool, Formula_User, Formula_Url, Formula_Time, Formula_Phone, Formula_Email, Formula_RichText |
| Relationship (Dec 2026, see below) | Lookup, Summary, ReportLink (→ any supported type); Reference (→ every type, as Quickbase: a type that fits its parent's key keeps the link, any other type "unlinks" it); ReportLink also as a target |
| **Not supported** (Change Type hidden or refused) | ActionButton_* (File, Signature, Prompt, Data), MultiSelect as a source, Address, MultiUser, Formula_ListUser, Formula_MultiSelect, DateRange, NumericRange, system fields (Record ID#, Date Created/Modified, Record Owner, Last Modified By); lookups/summaries/report links whose values are multi-value or compound (MultiSelect, MultiUser, Address, ranges), Combined Text summaries, lookups whose source is encrypted or whose value type is unknown |

Restrictions:
- Same type → not offered.
- **File** as a source can become any other supported type: its file names (comma-separated) are read as Text and
  converted by that type's Text rules (`invoice 42.pdf` → Number 42). As a target every value becomes blank
  (destructive warning).
- **MultiSelect** is a target only (never a source). Every value converts without loss.
- **Relationship parent key** fields may only become a key-eligible type: Text, Number, Currency, Percent, Rating, Date.
- A change that would make a Summary field invalid is blocked (Phase 3, `SummaryDependencyGuard`).

## Conversion kinds
| Kind | Behaviour |
|---|---|
| Scalar → Scalar | Every stored value goes through the value rules below. |
| Numeric family (Number ↔ Currency ↔ Percent ↔ Rating) | Same as the existing "Display As" switch: entering Percent ×100, leaving Percent ÷100 (Percent is stored as a whole percentage, 115 = 115 %). |
| Formula → Scalar | Each record's evaluated formula value is converted with the value rules (the formula type is treated as its scalar twin, e.g. Formula_Text = Text) and stored. The expression is discarded and the field becomes editable. |
| Scalar → Formula | Stored data is discarded (destructive warning). Settings are reset to defaults: an old expression is **never** restored. |
| Formula → Formula | Expression kept, recompiled against the new result type. Compile errors are shown as a warning, not a blocker. |
| Computed → Scalar (Lookup, Summary, Report Link) | Every live record's **current** value, exactly as the record read shows it, is stored in a new column and converted from the field's value type (`ResultTypeCode`; a lookup uses its root source field's settings) by the value rules. The field leaves the relationship and no longer updates. A Report Link stores the value it matched on: the `SourceFid` field's value, or the record's Record ID#. Soft-deleted records are not converted. Same all-or-nothing path as Formula → Scalar. |
| Computed → Formula | No values kept (destructive); the formula starts empty. |
| → Report Link | Any field except a Report Link (a Reference → Report Link is an unlink, below). Values discarded (destructive). The request carries the target (`reportLinkTarget`: table in the same app, matching field, optional field in this table); the settings get `targetAppPublicId` and `linkText` = the field's label. Refused while lookups or summaries read the field. |
| → Lookup (`ToLookup`, Dec 2026) | Quickbase "Lookup - <the field's type>". A regular field (stored or formula) on a table that is the child of a **linked** relationship becomes a Lookup of the **same type**: the request carries `lookupTarget` (relationship + parent field), picked on the Change Type page from `GET …/change-type/lookup-target-options` (same rules as Lookup field options: `LookupSourceCompatibility`, chain cap, no loops). Settings built as Add Lookup does; the field keeps its id/fid; its column is dropped (a formula has none), Unique/Required/Default cleared; values replaced by each record's parent value (destructive). Blocked: relationship fields (Reference, unlinked reference, Lookup, Summary, Report Link), keys, unique-locked fields, no same-type parent field, a Report Link matching on the field, summaries over it (existing summary guard), lookups reading it that would exceed `LookupChain.MaxLength`. A Reference's dropdown does not list it. Known limit: a value summary (Sum, Avg, Min, Max, Distinct, Combined Text) over the field blocks the change, even where it would still work on the lookup; a Count does not. A source worked out from the field itself (a parent summary of it, or of a child formula) is refused (compute dependency graph). Design `docs/superpowers/specs/2026-12-09-change-type-to-lookup-design.md`. |
| Reference → a regular type that fits the key | Fitting = `ReferenceTypeFit.Fits(keyType, target)` (Number-like key: Number, Currency, Percent, Rating; Date-like: Date, DateTime; text-like: Text, Single choice). A relabel: the relationship, parents and stored ids are kept and only the type label changes. A calculated Reference drops its formula and keeps the parents it resolved. |
| Reference → a formula type that fits the key (`ReferenceToFormula`) | Applied at once, as Quickbase: the field stays a calculated Reference with an **empty** formula (`formulaExpression: ""` + `formulaResultType`), every record's parent is blank and nobody can pick one, until a formula is saved on the field page (that save links the records). A calculated Reference keeps its expression when it moves to another fitting formula type. |
| Reference → a type that doesn't fit the key (`ReferenceUnlink`) | The field is **unlinked**: it keeps the relationship but holds each record's parent **key value** as plain data, converted by the value rules (unconvertible → blank); lookups, summaries, report links, parent/child screens and pickers through it are blank. Its old reference settings are kept under the reserved settings key `unlinkedReference`. Report Link: every value is gone. Multi-select: each value one item, and it can never be changed back (Quickbase refuses too). |
| Reference → a formula type that doesn't fit (`ReferenceUnlinkToFormula`) | Unlinked formula field: an empty formula, or the calculated Reference's own expression. |
| Unlinked field → a type that fits the key (`ReferenceRelink`) | Each value is matched to the parent's key (the calculated-reference matching rules; Text → Number takes the first number, "Dept 11" → 11); no match → blank. The old reference settings (dropdown filter, original markers) come back. → a fitting formula type: as `ReferenceToFormula`. → another type that doesn't fit: an ordinary conversion, still unlinked. |
| Parent key change (Set Key / display key) | Linked references keep their parents. Unlinked references are **blanked** (Quickbase replaces the reference field and the unlinked values are lost); no automatic relink. Search is refreshed for the blanked fields and an audit entry names them. |
| Confirmation (every change) | Every Change Type asks for confirmation with a reason the user types (the box starts empty). A reference change that unlinks or empties the link also shows a warning: "Changing this field to X will stop it linking to the P table. Lookups and summaries through it will be blank until you change it back." (Report Link / Multi-select: "…, and this can't be undone. Changing it back later won't link the records again; each record's parent would have to be picked again."; formula: "Every record's link to the P table will be blank until you save a formula for this field."). |

## Relationship fields (Quickbase parity, Dec 2026)
Design: `docs/field-type-conversion-quickbase-parity-design.md`. Quickbase behaviour was verified live in YSL Dev Docs
(`C:\PB-Frontend\QB_Change_Type_Findings.md`). Blocked with a reason: Lookup/Summary/Report Link → File; computed
fields whose value type is unsupported or target-only; a Reference with a missing relationship; any Multi-select source
("You can't change the type of a Multi-select Text field"); the fields of a "Lookup used as a reference" (its hidden
Reference, the Lookup, and the reference it pulls through); relinking or turning into a formula an unlinked field that is a
relationship key or unique-locked. The proxy lookup hands its role to the next lookup when converted. Live-checked 2 Dec
2026 in "ZZ Change Type Test" (lookup → Text frozen, Sum → Currency, Count → Number incl. 0, Report Link → Text = Record ID#,
Text → Multi-select, Text → Report Link with target, blocked cases).

**Reference parity, Phase 2 (8 Dec 2026)** — design `docs/reference-change-type-parity-design.md` §8, plan
`docs/superpowers/plans/2026-12-08-reference-change-type-phase2.md`. One rule, `ReferenceLinkState.IsLinked` (TypeCode
`Reference`, not deleted), gates every path that reads a reference column as a parent id (lookups, summaries, report SQL,
sorts/filters, `__rid` links, drill filters, parent/child screens, pickers, parent delete guard, relationship delete).
Deleting a relationship whose reference is unlinked keeps the field and its values. Live-checked 8 Dec 2026 on
"ZZ Change Type Test" (Text-keyed Department): unlink → relink, Multi-select (stuck + message), Report Link → back (blank),
Formula applied at once → formula saved (linked) → back to Text (parents kept), parent key change (unlinked blanked, linked
kept; two-step key warning), parent delete and relationship delete while unlinked. Known limits: a form saved while a field
is unlinked resets its record-picker choice; children of soft-deleted parents get a blank key on unlink; a link change turns
"Must be unique" off.

## Value rules (Scalar → Scalar, and Formula → Scalar via the scalar twin)

### To Text / TextMultiLine
| From | Result |
|---|---|
| Text, Email, Url, SingleSelect | Value as-is. |
| TextMultiLine → Text | Line breaks collapse into one space. |
| RichText | HTML kept as-is (QB parity). |
| Number, Currency, Percent, Rating | Plain invariant number, no grouping or symbol (`1200.5`), so nothing is rounded away. |
| Date | App date format (default `MM-DD-YYYY`). |
| DateTime | App date format + ` h:mm AM/PM`. |
| Time | `h:mm AM/PM`. |
| Duration | Smart text (`3 days`, `90 mins`). |
| Boolean | `Yes` / `No`. |
| Phone | The number, plus ` x{ext}` when there is an extension. |
| File | File name(s), comma-separated (this is also the text every other target reads for a File source). |
| User | The user's **email** (lossless round-trip; user id text if the user no longer exists). |

### To RichText
The text form of the value, **HTML-encoded**, with line breaks as `<br>`. RichText is rendered as trusted HTML, so
markup typed into a Text field shows literally instead of running (security: no stored XSS). This deliberately differs
from QB, which renders HTML typed into text.

### To SingleSelect
The text form of the value, on one line. The distinct values become the field's choices (first-seen order, capped at
500; values beyond the cap are still stored and flagged in the preview).

### To MultiSelect
The text form of the value, on one line, split on `;`, each item trimmed, empty items dropped and repeats dropped
(case-insensitive, first spelling kept). `,` is not a separator (`a, b` is one item). Stored as a JSON array of strings
(`["Red","Green"]`); NULL when no item is left. The distinct items become the field's choices (first-seen order,
same 500 cap as SingleSelect).

### To Number / Currency / Percent / Rating
| From | Result |
|---|---|
| Text-like (HTML stripped first) | First numeric occurrence. Sign, decimals and `,` thousand groups understood. |
| Boolean | 1 / 0. |
| Duration | Value in the source's display unit (Weeks/Days/Hours/Seconds), minutes otherwise. |
| Date, DateTime, Time, User, File | First numeric occurrence in the value **as shown** (date in the app's format, user as email, file name): `10-02-2026` → 10 (MM-DD-YYYY; the day for DD-MM-YYYY), `1:30 PM` → 1, `invoice 2024.pdf` → 2024. No number → NULL. |

Examples: `test12test12` → 12, `test12test` → 12, `test1` → 1, `test` → NULL, `Mahesh - 4000` → 4000,
`$1,200.50` → 1200.50, `-7.5 kg` → -7.5, `<b>42</b>` → 42.

### To Boolean
| From | Result |
|---|---|
| Text-like | `true/false`, `yes/no`, `1/0` (case-insensitive, trimmed). Anything else → NULL. |
| Number family | 0 → unchecked, 1 → checked, else NULL. |
| Others | NULL. |

### To Date / DateTime
| From | Result |
|---|---|
| Text-like | First date found: the app date format first (MM-DD vs DD-MM order), then ISO `YYYY-MM-DD`, then month-name forms (`Oct 2, 2026`, `2 October 2026`). A time after the date is kept for DateTime. Unparseable → NULL — **never 01-01-1970**. |
| Date → DateTime | Midnight. |
| DateTime → Date | Date part. |
| Others | NULL. |

### To Time
Text-like: first `h:mm[:ss] [am/pm]` or `h am/pm` found. DateTime → its time part. Others → NULL.

### To Duration (stored as whole minutes)
| From | Result |
|---|---|
| Text-like | `3 days`, `2h 30m`, `1 wk 2 days`, `1:30` (h:mm), `1:30:15` (h:mm:ss). A bare number uses the target's display unit. |
| Number family | Value in the target's display unit (Weeks/Days/Hours/Seconds), minutes otherwise. |
| Others | NULL. |

### To Email / Phone / Url / User / File
| To | Rule |
|---|---|
| Email | First email address found in the text; User → that user's email. Else NULL. |
| Phone | First phone-like run with ≥ 7 digits (`+`, spaces, `()`, `.`, `-` allowed), optional `x`/`ext` extension. Stored as `{"number","ext"}`. Else NULL. |
| Url | Text as-is (trimmed, one line); the display adds `http://`. |
| User | First email in the text matched (case-insensitive) against **this app's users**. Unmatched → NULL. |
| File | Always NULL (destructive). |

## Dependents (Phases 3–4)
- Formulas reference fields by fid, so nothing needs to be re-saved; the preview lists dependent formulas that will no
  longer compile.
- Reports keep their saved configuration. Invalid parts (Sum on text, numeric grouping on text, operators that don't fit
  the new type) are ignored at run time and come back if the type is reverted.
- Lookups get their stored source type rewritten; Summaries are guarded.

## Test scenarios (from QB analysis)
| # | Scenario | Expected in PowerBase |
|---|---|---|
| 1 | Text `test12test12` → Number | 12 |
| 2 | Text `test` → Number | blank |
| 3 | Formula Text `Mahesh - 4000` → Number | 4000 (QB gives 0 — fixed) |
| 4 | Text `abc` → Date | blank (QB gives 01-01-1970 — fixed) |
| 5 | Text `10-02-2026` → Date | Oct 2 2026 (app MM-DD-YYYY) |
| 6 | Text `Yes` / `0` / `maybe` → Boolean | checked / unchecked / blank |
| 7 | Number 5 → Boolean | blank |
| 8 | Boolean → Text | Yes / No |
| 9 | Text `mahesh@x.com` → User (app user) | that user; Text again → `mahesh@x.com` |
| 10 | RichText `<h2><u>Mahesh</u></h2>` → Text | HTML kept |
| 11 | RichText `<p>Total 25</p>` → Number | 25 |
| 12 | Multi-line `testing⏎testing1` → Text | `testing testing1` |
| 13 | Text → Duration `3 days` | 4320 minutes |
| 14 | Formula Text → Text → Formula Text | data kept, then cleared with an empty expression |
| 15 | Currency → Text → Currency | values round-trip; summary/chart aggregations come back |
| 16 | Name field (used in a formula) Text → Number → Text | formula works again without re-save |

## Open points to confirm with business
- SingleSelect / MultiSelect choice cap (500).
- Url: QB stores `http://` in the value; we only add it on display.
- RichText → Text keeps HTML (QB parity) rather than stripping it.
- Text → RichText encodes HTML (security) instead of rendering it like QB. Rendering it would need a server-side HTML
  sanitizer first.
- Bare number → Duration with display "Smart" or a clock format uses minutes.
