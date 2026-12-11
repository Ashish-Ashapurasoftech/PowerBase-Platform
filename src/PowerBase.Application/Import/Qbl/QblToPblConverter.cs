using System.Text.RegularExpressions;
using PowerBase.Application.Apps.Commands;
using PowerBase.Application.Common.Services;
using PowerBase.Application.Import.Pbl;
using PowerBase.Application.Reports;
using PowerBase.Domain.Entities;

namespace PowerBase.Application.Import.Qbl;

public sealed class QblConversionResult
{
    public string AppRef { get; init; } = string.Empty;
    public PblDocument Document { get; init; } = new();
    public List<PblIssue> Issues { get; init; } = [];
}

/// <summary>
/// Converts a parsed <see cref="QblDocument"/> into a <see cref="PblDocument"/>. Only QBL
/// constructs with a genuine PowerBase equivalent produce PBL elements — everything else
/// becomes a <see cref="PblIssue"/> (never silently dropped or approximated into the wrong
/// construct). See <c>QBL_COMPATIBILITY_MATRIX.md</c> for the full construct-by-construct
/// mapping this implements.
///
/// Runs in three ordered passes because relationships are cross-table and reports can reference
/// relationship-derived fields:
///   Pass A — Tables + scalar/formula Fields. Reference/Lookup/Summary fields are set aside
///            (via <see cref="RelationshipFieldCollector"/>) rather than converted directly.
///   Pass B — Relationships, built from Pass A's collected Reference/Lookup/Summary field info
///            plus each table's own <c>QB::Relationship::Child</c> nodes. Enriches Pass A's
///            per-table field-name-by-ref maps with the Reference/Lookup/Summary field names
///            that will exist once Pass B's relationships are actually created.
///   Pass C — Reports, using the now-enriched field-name maps so a report column referencing a
///            Lookup/Summary/Reference field resolves correctly instead of being flagged
///            unavailable.
///   Pass D — Roles, from the App's own <c>Roles</c> children plus every table's
///            <c>Properties.RolePermissions</c> map (that's where the real CRUD grants live —
///            confirmed real shape — the Role node itself only carries cosmetic toggles).
///            Independent of B/C; only needs Pass A's tables.
/// </summary>
public static class QblToPblConverter
{
    /// <summary>Converts a document expected to hold exactly one application (first one wins when the caller has
    /// already ruled out several). Multi-application files go through <see cref="ConvertAll"/>.</summary>
    public static QblConversionResult Convert(QblDocument qbl) => ConvertAll(qbl)[0];

    /// <summary>Converts every <c>QB::Application</c> in the file, in file order, each independently. A file with no
    /// application yields a single result carrying <c>QBL_MISSING_APPLICATION</c>.</summary>
    public static IReadOnlyList<QblConversionResult> ConvertAll(QblDocument qbl)
    {
        var apps = qbl.Resources.Where(kv => kv.Value.Type == "QB::Application").ToList();
        if (apps.Count == 0)
        {
            return [new QblConversionResult
            {
                Document = new PblDocument(),
                Issues =
                [
                    new PblIssue
                    {
                        Severity = PblIssueSeverity.Error,
                        Code = "QBL_MISSING_APPLICATION",
                        Message = "QBL document has no QB::Application resource.",
                    },
                ],
            }];
        }

        var allApps = apps.ToDictionary(a => a.Key, a => a.Value, StringComparer.Ordinal);
        return apps.Select(a => ConvertApplication(a.Key, a.Value, qbl.ExternalResources, allApps)).ToList();
    }

    /// <summary>The applications in a document as (ref, name), in file order.</summary>
    public static IReadOnlyList<(string Ref, string Name)> ListApplications(QblDocument qbl) =>
        qbl.Resources.Where(kv => kv.Value.Type == "QB::Application")
            .Select(kv => (kv.Key, ResolveScalar(kv.Value, "Name") ?? kv.Key)).ToList();

    private static QblConversionResult ConvertApplication(string appRef, QblResourceNode appNode, IReadOnlyDictionary<string, QblResourceNode>? externalResources = null,
        IReadOnlyDictionary<string, QblResourceNode>? allApps = null)
    {
        var issues = new List<PblIssue>();

        var pblApp = new PblApp
        {
            LogicalRef = appRef,
            Name = ResolveScalar(appNode, "Name") ?? "",
            Description = NullIfBlank(ResolveScalar(appNode, "Description")),
            Icon = QblIconMapper.MapApp(ResolveScalar(appNode, "AppIcon")),
            Color = NullIfBlank(ResolveScalar(appNode, "AppColor")),
            Formatting = QblAppTableMapper.Formatting(appNode, issues, appRef),
            Security = QblAppTableMapper.Security(appNode, issues, appRef),
        };
        var tableOrder = QblAppTableMapper.TableOrder(appNode);
        var roleNameByRef = appNode.ChildMap("Roles").ToDictionary(r => r.Key, r => ResolveScalar(r.Value, "Name") ?? r.Key, StringComparer.Ordinal);
        // Rules name the built-in Administrator role, which the file does not list among the app's own roles.
        roleNameByRef.TryAdd("$Role_Administrator", "Administrator");

        // Pass A.
        var tables = new List<PblTable>();
        var tableNodeByRef = new Dictionary<string, QblResourceNode>(StringComparer.Ordinal);
        var fieldNameByRefPerTable = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
        var relFieldsPerTable = new Dictionary<string, RelationshipFieldCollector>(StringComparer.Ordinal);
        // Tracks every field/lookup/summary Name already used per table (case-insensitive, same
        // as PblValidator's own DUPLICATE_FIELD_NAME check) so a same-table collision can be
        // caught and skipped here instead of hard-blocking the whole import downstream.
        // Confirmed real data: two distinct fields on the same table can share a display Name
        // (e.g. a Formula field and a Summary field both labeled "Latest Auth Units (OLP)") -
        // Quickbase itself never enforces this, so treat it the same as the
        // QBL_DUPLICATE_REPORT_NAME case below: first wins, later ones flagged and skipped.
        var seenFieldNamesByTableRef = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        // Per table: a field's full Quickbase label -> the shortened name it was imported under (labels over FIELD_NAME_MAX).
        var shortenedFieldNamesByTableRef = new Dictionary<string, Dictionary<string, string>>(StringComparer.Ordinal);
        var addressSubComponentOwnerByTableRef = new Dictionary<string, Dictionary<string, (string CompositeFieldRef, string SubFieldKey)>>(StringComparer.Ordinal);

        foreach (var (tableRef, tableNode) in appNode.ChildMap("Tables"))
        {
            var fieldNameByRef = new Dictionary<string, string>(StringComparer.Ordinal);
            var relFields = new RelationshipFieldCollector();
            var seenFieldNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var seenFieldLabels = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            // Address composite fields explicitly link to their own sub-component shadow fields
            // via Street1/Street2/City/State/PostalCode/Country !Ref properties (confirmed real
            // shape) - build a reverse map (shadow field ref -> composite field ref + canonical
            // PowerBase sub-field key) so a Lookup/Summary that targets one of these Quickbase-only
            // shadow fields can be redirected to the composite Address field PowerBase actually
            // creates, with a sub-field annotation, instead of permanently failing to resolve
            // (confirmed real pattern: a Lookup pulling "just the city" from a parent's Address).
            // Stored per-table (not consulted until Pass B) since a Lookup lives on the CHILD
            // table but targets a field on the PARENT table - the owning table isn't known until
            // every table has been walked.
            var addressSubComponentOwner = new Dictionary<string, (string CompositeFieldRef, string SubFieldKey)>(StringComparer.Ordinal);
            foreach (var (addrFieldRef, addrFieldNode) in tableNode.ChildMap("Fields"))
            {
                if (addrFieldNode.Type != "QB::Field::Address")
                    continue;
                foreach (var (qblPropName, subFieldKey) in QblFieldTypeMap.AddressSubComponentPropertyToKey)
                {
                    var subRef = addrFieldNode.PropertyRef(qblPropName)?["Field"];
                    if (subRef is not null)
                        addressSubComponentOwner[subRef] = (addrFieldRef, subFieldKey);
                }
            }
            addressSubComponentOwnerByTableRef[tableRef] = addressSubComponentOwner;

            var table = new PblTable
            {
                LogicalRef = tableRef,
                Name = ResolveScalar(tableNode, "Name") ?? "",
                SingularLabel = NullIfBlank(ResolveScalar(tableNode, "RecordNameSingular")),
                PluralLabel = NullIfBlank(ResolveScalar(tableNode, "RecordNamePlural")),
                Icon = QblIconMapper.MapTable(ResolveScalar(tableNode, "TableIconName")),
                Description = NullIfBlank(ResolveScalar(tableNode, "Description")),
                AliasHint = QblAppTableMapper.AliasHint(tableNode),
                IsShowInBar = QblAppTableMapper.IsShowInBar(tableNode),
                AutoSaveOnLeave = QblAppTableMapper.AutoSaveOnLeave(tableNode),
                DisplayOrder = tableOrder is not null && tableOrder.IndexOf(tableRef) is var orderIndex && orderIndex >= 0 ? orderIndex : int.MaxValue,
            };

            foreach (var (fieldRef, fieldNode) in tableNode.ChildMap("Fields"))
            {
                CollectRelationshipField(tableRef, fieldRef, fieldNode, relFields, issues);

                // System fields (Record ID#, Date Created, etc.) never become a standalone
                // PblField - PowerBase's own seeder already creates one per table - but real
                // Quickbase data can have a relationship Summary/Lookup that targets one directly
                // (confirmed: Function: Maximum over QB::Field::RecordID, a common "latest
                // related record" pattern). Register the PowerBase-seeded field's Name here so
                // that later resolution succeeds instead of leaving the Summary/Lookup - and
                // everything chained off it - permanently unresolved.
                if (QblFieldTypeMap.SystemFieldNames.TryGetValue(fieldNode.Type, out var systemFieldName))
                {
                    fieldNameByRef[fieldRef] = systemFieldName;
                    // powerflowextraRd: keep the source's label for the built-in field (Quickbase lets an app rename
                    // "Last Modified By" to e.g. "LastModifiedBy"), so the import can label the seeded system field the
                    // same way and a custom field holding the default label is not numbered "(2)".
                    var systemLabel = NullIfBlank(ResolveScalar(fieldNode, "Label"))?.Trim();
                    if (systemLabel is not null)
                    {
                        seenFieldLabels.Add(systemLabel);
                        if (!string.Equals(systemLabel, systemFieldName, StringComparison.Ordinal))
                            (table.SystemFieldLabels ??= new(StringComparer.Ordinal))[systemFieldName] = systemLabel;
                    }
                    continue;
                }

                var field = ConvertField(tableRef, fieldRef, fieldNode, issues);
                if (field is null)
                    continue;

                // Quickbase allows very long labels (a whole survey question); meta.AppField.Name/Label hold FIELD_NAME_MAX characters.
                // InferFieldName already shortened the name; shorten the label the same way and keep the full text in the import report.
                var fullLabel = NullIfBlank(ResolveScalar(fieldNode, "Label"))?.Trim();
                var wasShortened = fullLabel is not null && fullLabel.Length > FIELD_NAME_MAX;
                if (field.Label is { Length: > FIELD_NAME_MAX })
                    field.Label = FitFieldText(field.Label);

                // Two fields of one table can share a name in a real export; PowerBase needs unique names, so the later one is kept
                // under a numbered name (and label) instead of being dropped with its data, form elements and report columns.
                var uniqueFieldName = NumberedName(seenFieldNames, field.Name);
                if (!string.Equals(uniqueFieldName, field.Name, StringComparison.Ordinal))
                {
                    issues.Add(Warning("QBL_DUPLICATE_FIELD_NAME", $"Field '{field.Name}' is already used on table '{table.Name}'; imported as '{uniqueFieldName}'.", fieldRef));
                    field.Label = (field.Label ?? field.Name) + uniqueFieldName[field.Name.Length..];
                    field.Name = uniqueFieldName;
                }

                // PowerBase also needs labels unique per table. Two fields can share a label in a
                // real export; keep both, numbering the later one, and say so.
                var wantedLabel = (field.Label ?? field.Name).Trim();
                var uniqueLabel = wantedLabel;
                for (var n = 2; !seenFieldLabels.Add(uniqueLabel); n++)
                    uniqueLabel = $"{wantedLabel} ({n})";
                if (!string.Equals(uniqueLabel, wantedLabel, StringComparison.Ordinal))
                {
                    field.Label = uniqueLabel;
                    issues.Add(Warning("QBL_DUPLICATE_FIELD_LABEL", $"Field label '{wantedLabel}' is already used on table '{table.Name}'; imported as '{uniqueLabel}'.", fieldRef));
                }

                if (wasShortened)
                {
                    (shortenedFieldNamesByTableRef.TryGetValue(tableRef, out var shortened) ? shortened : shortenedFieldNamesByTableRef[tableRef] = new(StringComparer.Ordinal))[fullLabel!] = field.Name;
                    issues.Add(Warning("QBL_FIELD_LABEL_SHORTENED", $"Field label on table '{table.Name}' is longer than {FIELD_NAME_MAX} characters, so it was imported as '{field.Name}'. Full label: {fullLabel}", fieldRef));
                }

                table.Fields.Add(field);
                fieldNameByRef[fieldRef] = field.Name;
            }

            ScalePercentFormulas(table, tableNode, issues);
            tables.Add(table);
            tableNodeByRef[tableRef] = tableNode;
            fieldNameByRefPerTable[tableRef] = fieldNameByRef;
            relFieldsPerTable[tableRef] = relFields;
            // PblValidator reserves PowerBase's five system field names ("Record ID#", "Date Created", …) on every table for
            // references / lookups / summaries. A Summary or Lookup that a Quickbase app labelled exactly like a built-in field
            // (M Kohn and Co: a Summary named "Record ID#" next to the built-in one) must therefore be numbered here like any other
            // duplicate — otherwise DUPLICATE_FIELD_NAME blocks the whole application.
            foreach (var systemName in QblFieldTypeMap.SystemFieldNames.Values)
                seenFieldNames.Add(systemName);
            seenFieldNamesByTableRef[tableRef] = seenFieldNames;
        }

        // Runs once Pass A has seen every table, since a formula on the first table can name the
        // last one.
        RewriteQuickbaseTableIdRefs(tables, issues);

        // Pass B.
        var relationships = new List<PblRelationship>();
        foreach (var (childTableRef, tableNode) in tableNodeByRef)
        {
            foreach (var (relRef, relNode) in tableNode.ChildMap("Relationships"))
            {
                if (relNode.Type is "QB::Relationship::CrossAppChild" or "QB::Relationship::CrossAppParent")
                {
                    const string crossAppReason = "Its relationship is a cross-app (master/child application) relationship, which is not supported yet";
                    if (relFieldsPerTable.TryGetValue(childTableRef, out var crossAppFields) && crossAppFields.References.TryGetValue(relRef, out var crossAppReference))
                        crossAppFields.Reasons[crossAppReference.FieldRef] = ("QBL_UNSUPPORTED_CROSS_APP_RELATIONSHIP", crossAppReason);
                    var crossAppTableLabel = tables.FirstOrDefault(t => t.LogicalRef == childTableRef)?.Name ?? InferFieldName(childTableRef, null);
                    issues.Add(Warning("QBL_UNSUPPORTED_CROSS_APP_RELATIONSHIP", $"Table '{crossAppTableLabel}' has a relationship to a table in a different application. Linking tables across separate applications (Master/Child App mode) isn't supported by this import yet, so placeholder fields were created in its place. Please set up this relationship manually in PowerBase after import.", relRef));
                    continue;
                }

                if (relNode.Type != "QB::Relationship::Child")
                    continue; // Parent-side anchors carry no data of their own.

                var skeleton = BuildRelationshipSkeleton(relRef, relNode, childTableRef, relFieldsPerTable, fieldNameByRefPerTable, issues);
                if (skeleton is not null)
                {
                    EnsureUniqueReferenceName(skeleton, relRef, relFieldsPerTable[childTableRef].References[relRef].FieldRef, fieldNameByRefPerTable[childTableRef], seenFieldNamesByTableRef[childTableRef], tables, issues);
                    relationships.Add(skeleton);
                }
            }
        }

        // Resolve Lookups/Summaries as a fixed point rather than in one pass: a chained lookup
        // (a real Quickbase pattern — confirmed present in real exports, e.g. a Lookup whose
        // TargetField is itself another table's Lookup field) depends on that other
        // relationship having already enriched the field-name maps, and relationship/table
        // iteration order isn't guaranteed to respect that dependency. Loop until a full pass
        // makes no further progress, then flag whatever's still unresolved.
        var tableNameByRef = tables.ToDictionary(t => t.LogicalRef, t => t.Name, StringComparer.Ordinal);
        ResolveRelationshipLookupsAndSummaries(relationships, relFieldsPerTable, fieldNameByRefPerTable, seenFieldNamesByTableRef, tableNameByRef, addressSubComponentOwnerByTableRef, issues);
        // Every lookup has its name now: carry each reference's own Proxy field (not PowerBase's "first lookup" default).
        ResolveRelationshipProxies(relationships, relFieldsPerTable, fieldNameByRefPerTable, issues);

        AttachReportLinks(tables, relationships, tableNodeByRef, relFieldsPerTable, fieldNameByRefPerTable, seenFieldNamesByTableRef, issues, appRef, allApps);
        // Whatever Reference/Lookup/Summary field never became part of a relationship keeps its place as a plain field.
        EmitRelationshipPlaceholders(tables, relationships, relFieldsPerTable, fieldNameByRefPerTable, seenFieldNamesByTableRef, issues);
        ApplyTableDefaultReportSettings(tables, relationships, tableNodeByRef, fieldNameByRefPerTable, issues);

        // Dependent dropdowns, now that every field of both tables has a name.
        foreach (var rel in relationships)
        {
            // A lookup used as the reference: its comment and settings went to the lookup, not to the hidden reference.
            if (rel.ReferenceLookupName is null
                && relFieldsPerTable.TryGetValue(rel.ChildTableRef, out var ownFields) && ownFields.References.TryGetValue(rel.LogicalRef, out var ownReference))
            {
                rel.ReferenceFieldDescription = ownReference.Description;
                rel.ReferenceFieldDefaultValue = ownReference.DefaultValue;
                ApplyReferenceFormula(rel, ownReference, issues);
            }
            if (!relFieldsPerTable.TryGetValue(rel.ChildTableRef, out var childFields)
                || !childFields.References.TryGetValue(rel.LogicalRef, out var referenceInfo)
                || referenceInfo.FilterFieldRef is null || referenceInfo.MatchFieldRef is null)
                continue;
            if (fieldNameByRefPerTable[rel.ChildTableRef].TryGetValue(referenceInfo.FilterFieldRef, out var formFieldName)
                && fieldNameByRefPerTable[rel.ParentTableRef].TryGetValue(referenceInfo.MatchFieldRef, out var parentFieldName))
            {
                rel.ReferenceFilterFormFieldName = formFieldName;
                rel.ReferenceFilterParentFieldName = parentFieldName;
            }
            else
                issues.Add(Warning("QBL_REFERENCE_FILTER_FIELD_UNAVAILABLE", $"The choices of reference '{rel.ReferenceFieldName}' depend on a field that was not converted; the dependent dropdown was not set up.", rel.LogicalRef));
        }

        // Relationship/Lookup/Summary refs are QBL keys scoped to their owning table's own
        // Fields/Relationships map, not globally unique — Quickbase auto-names them from the
        // label (e.g. every table's "Name" field can independently end up as local key
        // "$Field_Name"), so the same local key legitimately recurs across different tables in
        // real exports (confirmed: a real 55K-line export produced duplicate LogicalRefs like
        // "$Field_Name" and "$Field_Email" across dozens of unrelated tables). Qualify by table
        // now, after all raw-ref-keyed resolution above is done — nothing above or below this
        // point resolves a relationship/lookup/summary by its own LogicalRef, only by table ref
        // + field name, so requalifying here is safe.
        foreach (var rel in relationships)
        {
            foreach (var lookup in rel.Lookups)
                lookup.LogicalRef = Qualify(rel.ChildTableRef, lookup.LogicalRef);
            foreach (var summary in rel.Summaries)
                summary.LogicalRef = Qualify(rel.ParentTableRef, summary.LogicalRef);
            rel.LogicalRef = Qualify(rel.ChildTableRef, rel.LogicalRef);
        }

        // Source field Id → field name, per table. Every QBL field node carries a numeric Id, and the things that
        // point at fields by number (record filters, key/picker/title settings, formulas) need it resolved.
        var fieldNameBySourceId = new Dictionary<string, Dictionary<int, string>>(StringComparer.Ordinal);
        foreach (var (tableRef, tableNode) in tableNodeByRef)
        {
            var byId = new Dictionary<int, string>();
            var namesByRef = fieldNameByRefPerTable[tableRef];
            foreach (var (fieldRef, fieldNode) in tableNode.ChildMap("Fields"))
                if (fieldNode.SourceId is { } sourceId && namesByRef.TryGetValue(fieldRef, out var resolvedName))
                    byId[sourceId] = resolvedName;
            fieldNameBySourceId[tableRef] = byId;
        }

        // A bracketed number can also be an app variable that happens to be named with digits (Quickbase files have variables "1202", "1226"…).
        // The formula engine binds a variable before a field, so such a token must stay as written and is not a field id at all.
        var variableNames = ConvertVariables(appNode, []).Select(v => v.Name).ToHashSet(StringComparer.Ordinal);
        RewriteShortenedFieldRefs(tables.Where(t => t.Fields.Count > 0).SelectMany(t => t.Fields
            .Where(f => string.Equals(f.TypeCode, "Formula", StringComparison.OrdinalIgnoreCase))
            .Select(f => (t.LogicalRef, (Func<string?>)(() => f.FormulaExpression), (Action<string>)(v => f.FormulaExpression = v)))), shortenedFieldNamesByTableRef);
        RewriteNumericFieldRefs(tables, fieldNameBySourceId, variableNames, issues);

        foreach (var table in tables)
            ApplyTableFieldSettings(table, tableNodeByRef[table.LogicalRef], fieldNameByRefPerTable[table.LogicalRef], issues);

        // Summary "only where…" queries refer to the CHILD table's fields. A query that cannot be translated would make the
        // summary count/sum every child record — a wrong number — so that summary is left out and reported instead.
        foreach (var rel in relationships)
        {
            var childFields = fieldNameBySourceId.GetValueOrDefault(rel.ChildTableRef) ?? [];
            foreach (var summary in rel.Summaries.ToList().Where(sm => !string.IsNullOrWhiteSpace(sm.QueryCriteria)))
            {
                var result = QblCriteriaTranslator.Translate(summary.QueryCriteria, id => childFields.GetValueOrDefault(id), allowRelativeDates: true);
                if (result.Succeeded)
                {
                    summary.Filter = result.Filter;
                    continue;
                }
                summary.SkipReason = $"its filter query cannot be translated ({result.Problem}); creating it would count every related record";
                issues.Add(Warning("QBL_SUMMARY_QUERY_UNTRANSLATABLE", $"Summary '{summary.Name}': {summary.SkipReason}; it was not created.", summary.LogicalRef));
            }
        }

        // Create tables in the source app's own order so PowerBase's table order matches.
        tables = tables.Select((t, i) => (Table: t, Index: i)).OrderBy(x => x.Table.DisplayOrder).ThenBy(x => x.Index).Select(x => x.Table).ToList();

        // Pass C.
        var forms = new List<PblForm>();
        var formRoleDefaults = new List<PblFormRoleDefault>();
        var connectedTables = new List<PblConnectedTable>();
        foreach (var table in tables)
        {
            var tableNode = tableNodeByRef[table.LogicalRef];
            var fieldNameByRef = fieldNameByRefPerTable[table.LogicalRef];

            // A report can show a report link as a column (it is a computed field with its own number); the link is not in the field-name map
            // because forms treat it specially, so the reports get a copy that knows the links by their labels.
            var reportFieldNameByRef = new Dictionary<string, string>(fieldNameByRef, StringComparer.Ordinal);
            foreach (var (linkRef, _) in tableNode.ChildMap("Fields").Where(x => x.Value.Type == "QB::Field::ReportLink"))
            {
                if (reportFieldNameByRef.ContainsKey(linkRef)) continue; // a stand-in field already carries its name
                var qualifiedLink = Qualify(table.LogicalRef, linkRef);
                var standalone = table.ReportLinks.FirstOrDefault(l => l.LogicalRef == qualifiedLink);
                var linkLabel = relationships.FirstOrDefault(r => r.ReportLink?.LogicalRef == qualifiedLink)?.ReportLink?.Label
                    ?? (standalone is null ? null : standalone.Label ?? standalone.Name);
                if (!string.IsNullOrWhiteSpace(linkLabel)) reportFieldNameByRef[linkRef] = linkLabel;
            }

            // Confirmed real data: Quickbase can carry multiple auto-generated "Embedded for X"
            // reports with the IDENTICAL name on the same table (one per relationship, with no
            // dedup on Quickbase's side) - PowerBase requires report names unique per table, so
            // reusing PBL's ordinary DUPLICATE_REPORT_NAME error here would hard-block the whole
            // import over a report Quickbase itself doesn't treat as load-bearing. Flag and skip
            // the repeat instead, same as any other unsupported-construct gap.
            var seenReportNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            // Pie / stacked-bar / gauge charts sit under the table's own "Charts" key, beside "Reports".
            var tableReportsAndCharts = tableNode.ChildMap("Reports").Concat(tableNode.ChildMap("Charts"))
                .ToDictionary(x => x.Key, x => x.Value, StringComparer.Ordinal);
            var convertedReports = new List<(string Ref, int? SourceId, PblReport Report)>();
            foreach (var (reportRef, reportNode) in tableReportsAndCharts)
            {
                // A report-level formula column's own definition (Report::Formula::Text/Numeric/...) — not a report
                // itself; it is only ever reached by a !Ref from inside the report that uses it (see ResolveReportColumns).
                if (reportNode.Type.StartsWith("QB::Report::Formula::", StringComparison.Ordinal))
                    continue;

                var report = ConvertReport(table.LogicalRef, reportRef, reportNode, reportFieldNameByRef, fieldNameBySourceId.GetValueOrDefault(table.LogicalRef) ?? [], tableReportsAndCharts, issues,
                    TableDefaultColorCoding(tableNode));
                if (report is not null)
                    convertedReports.Add((reportRef, reportNode.SourceId, report));
            }

            // Report names are unique per table in PowerBase: a repeat (Quickbase has many auto-named "Embedded for X") is kept, numbered.
            // Numbering goes by Quickbase report id, not by the order the file lists them, so the lowest id keeps the plain name and
            // "Name (2)", "Name (3)"… follow in id order — the same copy every time the app is imported.
            foreach (var (reportRef, _, report) in convertedReports.OrderBy(x => x.SourceId ?? int.MaxValue))
            {
                var uniqueReportName = NumberedName(seenReportNames, report.Name);
                if (!string.Equals(uniqueReportName, report.Name, StringComparison.Ordinal))
                {
                    issues.Add(Warning("QBL_DUPLICATE_REPORT_NAME", $"Report '{report.Name}' is already used on table '{table.Name}'; imported as '{uniqueReportName}'.", reportRef));
                    report.Name = uniqueReportName;
                }
            }

            table.Reports.AddRange(convertedReports.Select(x => x.Report));

            ConvertTableHomePageSettings(tableNode, table, roleNameByRef, issues);

            // Report-link fields: Quickbase's "File records" lists the Files of a Folder through Files' reference field.
            // A report link is not converted as a field (PowerBase makes its own per relationship), so the form sees it under a marked name
            // and the element is then tied to the child table instead of a field name.
            const string ReportLinkMark = "\u0001ReportLink:";
            var reportLinks = new Dictionary<string, (string ChildTableRef, string ReferenceFieldName)>(StringComparer.Ordinal);
            var formFieldNameByRef = fieldNameByRef;
            foreach (var (linkRef, linkNode) in tableNode.ChildMap("Fields").Where(x => x.Value.Type == "QB::Field::ReportLink"))
            {
                var linkTarget = NestedRef(linkNode, "FieldRelationship", "Target");
                if (linkTarget?["Table"] is { } linkTable && linkTarget["Field"] is { } linkField
                    && fieldNameByRefPerTable.TryGetValue(linkTable, out var linkTableFields) && linkTableFields.TryGetValue(linkField, out var referenceName))
                {
                    if (ReferenceEquals(formFieldNameByRef, fieldNameByRef)) formFieldNameByRef = new Dictionary<string, string>(fieldNameByRef, StringComparer.Ordinal);
                    var marked = ReportLinkMark + linkRef;
                    formFieldNameByRef[linkRef] = marked;
                    reportLinks[marked] = (linkTable, referenceName);
                }
            }

            foreach (var (formRef, formV2Node) in GetFormV2Nodes(tableNode))
            {
                var formFieldTypes = FieldTypesByName(table, tables, relationships);
                var convertedForm = ConvertForm(formRef, formV2Node, table.LogicalRef, formFieldNameByRef, roleNameByRef, formFieldTypes, FieldHelpByName(table), issues);
                ApplyMinimumFieldWidths(convertedForm, formFieldTypes);
                if (reportLinks.Count > 0)
                    foreach (var element in convertedForm.Sections.SelectMany(s => s.Blocks).SelectMany(b => b.Elements)
                                 .Where(e => e.ElementType == "Field" && e.FieldName is not null && reportLinks.ContainsKey(e.FieldName)))
                    {
                        var (childTableRef, referenceFieldName) = reportLinks[element.FieldName!];
                        element.FieldName = null;
                        element.ReportLinkChildTableRef = childTableRef;
                        element.ReportLinkReferenceFieldName = referenceFieldName;
                    }
                ResolveEmbeddedReportLinks(convertedForm, table, relationships);
                forms.Add(convertedForm);
            }

            formRoleDefaults.AddRange(ConvertFormRoleDefaults(tableNode, table.LogicalRef));
            if (ConvertConnectedTable(tableNode, table, externalResources, fieldNameByRef, issues) is { } connected)
                connectedTables.Add(connected);
        }

        RewriteShortenedFieldRefs(forms.SelectMany(form => form.Rules
            .Select(r => (form.TableRef, (Func<string?>)(() => r.ExpressionText), (Action<string>)(v => r.ExpressionText = v)))), shortenedFieldNamesByTableRef);
        RewriteRuleFormulas(forms, fieldNameBySourceId, variableNames, issues);

        // Pass D.
        var roles = new List<PblRole>();
        var convertedTableRefs = tables.Select(t => t.LogicalRef).ToList();
        foreach (var (roleRef, roleNode) in appNode.ChildMap("Roles"))
        {
            roles.Add(new PblRole
            {
                LogicalRef = roleRef,
                Name = ResolveScalar(roleNode, "Name") ?? roleRef,
                Description = NullIfBlank(ResolveScalar(roleNode, "Description")),
                IsDefault = roleNode.PropertyBool("Default"),
                ManageUsers = roleNode.PropertyBool("ManageUsers"),
                EditApp = roleNode.PropertyBool("EditApp"),
                DisableAccess = roleNode.PropertyBool("DisableAccess"),
                RestrictAccessToNewTables = roleNode.PropertyBool("RestrictAccessToNewTablesForThisRole"),
                Ui = QblRoleUiMapper.Map(roleNode, convertedTableRefs),
            });

            foreach (var message in QblUnmappedSettings.ForRole(roleNode))
                issues.Add(Warning("QBL_ROLE_SETTING_NOT_CARRIED", $"Role '{ResolveScalar(roleNode, "Name") ?? roleRef}': {message}", roleRef));
        }

        if (appNode.Properties.ContainsKey("RoleOrder") && roles.Count > 1)
            issues.Add(Warning("QBL_ROLE_ORDER_NOT_CARRIED", "Quickbase keeps the roles in a set order; PowerBase orders roles itself, so the order was not carried.", appRef));

        var tablePermissionsByRoleRef = new Dictionary<string, List<PblTablePermission>>(StringComparer.Ordinal);
        var refreshTablesByRoleRef = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        foreach (var table in tables)
        {
            var tableNode = tableNodeByRef[table.LogicalRef];
            if (!tableNode.Properties.TryGetValue("RolePermissions", out var rpRaw) || rpRaw is not Dictionary<string, object?> rolePermsMap)
                continue;

            foreach (var (roleRefKey, permsRaw) in rolePermsMap)
            {
                if (permsRaw is not Dictionary<string, object?> perms)
                    continue;

                if (GetBool(perms, "CanRefreshConnectedData"))
                {
                    if (!refreshTablesByRoleRef.TryGetValue(roleRefKey, out var refreshTables)) refreshTablesByRoleRef[roleRefKey] = refreshTables = [];
                    refreshTables.Add(table.Name);
                }

                var permission = ConvertTablePermission(table.LogicalRef, table.Name, roleRefKey, perms, fieldNameBySourceId.GetValueOrDefault(table.LogicalRef) ?? [], issues);
                if (!tablePermissionsByRoleRef.TryGetValue(roleRefKey, out var list))
                    tablePermissionsByRoleRef[roleRefKey] = list = [];
                list.Add(permission);
            }
        }

        foreach (var role in roles)
        {
            if (tablePermissionsByRoleRef.TryGetValue(role.LogicalRef, out var perms))
                role.TablePermissions = perms;

            if (refreshTablesByRoleRef.TryGetValue(role.LogicalRef, out var refreshTables))
                issues.Add(Warning("QBL_ROLE_SETTING_NOT_CARRIED",
                    $"Role '{role.Name}': Quickbase lets this role refresh connected data on {string.Join(", ", refreshTables.Select(t => $"'{t}'"))}. PowerBase has no per-role setting for refreshing connected data.",
                    role.LogicalRef));
        }

        // A table whose permission list leaves a role out gives that role no access in Quickbase (its role page shows None / None).
        // PowerBase's default for a missing row is "view all records", so the role gets an explicit no-access row instead.
        foreach (var table in tables)
        {
            if (!tableNodeByRef[table.LogicalRef].Properties.TryGetValue("RolePermissions", out var rpRaw) || rpRaw is not Dictionary<string, object?> listed)
                continue;
            foreach (var role in roles.Where(r => !listed.ContainsKey(r.LogicalRef)))
                role.TablePermissions.Add(new PblTablePermission { TableRef = table.LogicalRef, ViewScope = "None", ModifyScope = "None" });
        }

        ApplyFieldPermissions(tables, tableNodeByRef, fieldNameByRefPerTable, relationships, roles, issues);

        // "Disable access" keeps the role's table permissions exactly as in Quickbase; the role itself is imported as disabled
        // (PowerBase's "Disable access to app for users with this role"), so nobody gets in until an admin turns it back on.

        var variables = ConvertVariables(appNode, issues);
        var pages = ConvertCodePages(appNode, issues);
        var dashboards = ConvertDashboards(appNode, issues);

        // Reference / lookup / summary / report-link labels: same column limit as any field label (their names were fitted by InferFieldName).
        foreach (var rel in relationships)
        {
            if (rel.ReferenceFieldLabel is { Length: > FIELD_NAME_MAX }) rel.ReferenceFieldLabel = FitFieldText(rel.ReferenceFieldLabel);
            foreach (var lookup in rel.Lookups)
                if (lookup.Label is { Length: > FIELD_NAME_MAX }) lookup.Label = FitFieldText(lookup.Label);
            foreach (var summary in rel.Summaries)
                if (summary.Label is { Length: > FIELD_NAME_MAX }) summary.Label = FitFieldText(summary.Label);
            if (rel.ReportLink?.Label is { Length: > FIELD_NAME_MAX }) rel.ReportLink.Label = FitFieldText(rel.ReportLink.Label);
        }
        foreach (var table in tables)
            foreach (var field in table.Fields)
                if (field.Label is { Length: > FIELD_NAME_MAX }) field.Label = FitFieldText(field.Label);

        var document = new PblDocument { App = pblApp, Tables = tables, Relationships = relationships, Forms = forms, Roles = roles, Variables = variables, Pages = pages, FormRoleDefaults = formRoleDefaults, ConnectedTables = connectedTables, Dashboards = dashboards };
        return new QblConversionResult { AppRef = appRef, Document = document, Issues = issues };
    }

    /// <summary>Whether Quickbase's automatic ("Default") record picker can show a field of this type.</summary>
    private static bool IsDefaultRecordPickerCandidate(string type) =>
        type is not ("QB::Field::RecordID" or "QB::Field::DateCreated" or "QB::Field::DateModified" or "QB::Field::RecordOwner"
            or "QB::Field::LastModifiedBy" or "QB::Field::ReportLink" or "QB::Field::URL::Formula")
        && !QblFieldTypeMap.AddressSubComponentTypes.Contains(type);

    /// <summary>Table settings that name fields — key field, record title, record picker, custom data rule. Resolved once every
    /// field name is known. A reference that does not resolve is reported and left at the PowerBase default.</summary>
    private static void ApplyTableFieldSettings(PblTable table, QblResourceNode tableNode, Dictionary<string, string> fieldNameByRef, List<PblIssue> issues)
    {
        string? NameOf(QblRef? r) => r?["Field"] is { } fieldRef && fieldNameByRef.TryGetValue(fieldRef, out var n) ? n : null;

        // Record ID# is PowerBase's built-in key; only a different key field needs recording.
        var keyName = NameOf(tableNode.PropertyRef("KeyField"));
        if (keyName is not null && !string.Equals(keyName, "Record ID#", StringComparison.OrdinalIgnoreCase))
            table.KeyFieldName = keyName;
        else if (keyName is null && tableNode.PropertyRef("KeyField") is not null)
            issues.Add(Warning("QBL_TABLE_KEY_FIELD_UNRESOLVED", $"Table '{table.Name}': key field not found; Record ID# is used.", table.LogicalRef));

        if (tableNode.PropertyBool("UseCustomRecordTitleField"))
        {
            var titleName = NameOf(tableNode.PropertyRef("RecordTitleField"));
            if (titleName is not null) table.RecordTitleFieldName = titleName;
            else issues.Add(Warning("QBL_TABLE_TITLE_FIELD_UNRESOLVED", $"Table '{table.Name}': record title field not found.", table.LogicalRef));
        }

        if (tableNode.Properties.TryGetValue("DefaultRecordPicker", out var picker) && picker is IEnumerable<object?> pickerList && picker is not string)
        {
            foreach (var item in pickerList)
            {
                var pickerName = NameOf(item as QblRef);
                if (pickerName is not null && table.RecordPickerFieldNames.Count < 3 && !table.RecordPickerFieldNames.Contains(pickerName))
                    table.RecordPickerFieldNames.Add(pickerName);
            }
        }
        else if (string.Equals(tableNode.PropertyString("DefaultRecordPicker")?.Trim(), "Default", StringComparison.OrdinalIgnoreCase))
        {
            // Quickbase's "Default" picker is not written out: Quickbase shows the table's first three ordinary fields by field id (built-in
            // fields, report links and URL buttons are passed over; a reference field counts). Set the same three explicitly, so the picker
            // does not depend on the order PowerBase happens to create fields in (references are created last).
            foreach (var (fieldRef, _) in tableNode.ChildMap("Fields")
                         .Where(f => f.Value.SourceId is not null && IsDefaultRecordPickerCandidate(f.Value.Type))
                         .OrderBy(f => f.Value.SourceId))
            {
                if (table.RecordPickerFieldNames.Count == 3) break;
                if (fieldNameByRef.TryGetValue(fieldRef, out var pickerName) && !table.RecordPickerFieldNames.Contains(pickerName))
                    table.RecordPickerFieldNames.Add(pickerName);
            }
        }

        if (tableNode.Properties.TryGetValue("CustomDataRules", out var rulesRaw) && rulesRaw is IReadOnlyDictionary<string, object?> rules)
        {
            var formula = rules.TryGetValue("Formula", out var f) ? f?.ToString() : null;
            var on = rules.TryGetValue("TurnedOn", out var t) && (t is true || string.Equals(t?.ToString(), "true", StringComparison.OrdinalIgnoreCase));
            if (!string.IsNullOrWhiteSpace(formula))
            {
                table.CustomDataRule = formula;
                table.CustomDataRuleEnabled = on;
            }
        }
    }

    /// <summary>QBL <c>QB::Application::Variable</c> nodes (under the app's <c>Variables</c> map)
    /// map 1:1 to PowerBase app variables. A name PowerBase can't accept (bracket characters, or an
    /// id-looking name like <c>var_5</c>) or a value over the column limit is flagged, not altered.</summary>
    private static List<PblVariable> ConvertVariables(QblResourceNode appNode, List<PblIssue> issues)
    {
        var result = new List<PblVariable>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var (varRef, varNode) in appNode.ChildMap("Variables"))
        {
            if (varNode.Type != "QB::Application::Variable")
                continue;

            var name = ResolveScalar(varNode, "Name")?.Trim();
            var value = ResolveScalar(varNode, "Value") ?? "";

            if (string.IsNullOrEmpty(name))
            {
                issues.Add(Warning("QBL_VARIABLE_NO_NAME", $"An application variable (identified only as '{InferFieldName(varRef, null)}' — no name is recorded for it) was skipped. Please check this variable in Quickbase and give it a name if you need it in PowerBase.", varRef));
                continue;
            }
            if (name.Length > MAX_VARIABLE_NAME_LENGTH)
            {
                issues.Add(Warning("QBL_VARIABLE_NAME_TOO_LONG", $"Variable '{name}' name exceeds {MAX_VARIABLE_NAME_LENGTH} characters; skipped.", varRef));
                continue;
            }
            if (!AppVariableNameRules.HasNoBracketCharacters(name) || AppVariableNameRules.IsReserved(name))
            {
                issues.Add(Warning("QBL_VARIABLE_INVALID_NAME", $"Variable '{name}' has a name PowerBase cannot accept (brackets or a reserved id-style name); skipped.", varRef));
                continue;
            }
            if (value.Length > MAX_VARIABLE_VALUE_LENGTH)
            {
                issues.Add(Warning("QBL_VARIABLE_VALUE_TOO_LONG", $"Variable '{name}' value exceeds {MAX_VARIABLE_VALUE_LENGTH} characters; skipped.", varRef));
                continue;
            }
            if (!seen.Add(name))
            {
                issues.Add(Warning("QBL_DUPLICATE_VARIABLE_NAME", $"Variable '{name}' is already defined; only the first is imported.", varRef));
                continue;
            }

            result.Add(new PblVariable { LogicalRef = varRef, Name = name, Value = value, Description = NullIfBlank(ResolveScalar(varNode, "Description")) });
        }

        return result;
    }

    /// <summary>QBL <c>QB::CodePage</c> nodes (under the app's <c>Pages</c> map) carry one
    /// <c>RawCode</c> blob. Any other page type (homepages, rich-text pages) has no PowerBase
    /// equivalent and is flagged.</summary>
    private static List<PblPage> ConvertCodePages(QblResourceNode appNode, List<PblIssue> issues)
    {
        var result = new List<PblPage>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var (pageRef, pageNode) in PageNodes(appNode))
        {
            if (pageNode.Type == "QB::Dashboard")
                continue; // converted by ConvertDashboards

            if (pageNode.Type != "QB::CodePage")
            {
                var unsupportedPageLabel = NullIfBlank(ResolveScalar(pageNode, "Name")) ?? InferFieldName(pageRef, null);
                issues.Add(Warning("QBL_UNSUPPORTED_PAGE_TYPE", $"Page '{unsupportedPageLabel}' is a '{pageNode.Type}' page, which has no equivalent in PowerBase, so it was not imported. Recreate this page manually in PowerBase if you need it.", pageRef));
                continue;
            }

            var name = ResolveScalar(pageNode, "Name")?.Trim();
            if (string.IsNullOrEmpty(name))
                name = pageRef;
            if (name.Length > MAX_PAGE_NAME_LENGTH)
                name = name[..MAX_PAGE_NAME_LENGTH];

            if (!seen.Add(name))
            {
                issues.Add(Warning("QBL_DUPLICATE_PAGE_NAME", $"Code page '{name}' is already defined; only the first is imported.", pageRef));
                continue;
            }

            result.Add(new PblPage { LogicalRef = pageRef, Name = name, Code = ResolveScalar(pageNode, "RawCode") ?? "" });
        }

        return result;
    }

    /// <summary>Quickbase dashboards → PowerBase dashboard pages. Report, summary and chart widgets point at reports by (table, report); buttons
    /// become one-button button bars. A search or KPI widget has no PowerBase widget and is reported.</summary>
    private static List<PblDashboard> ConvertDashboards(QblResourceNode appNode, List<PblIssue> issues)
    {
        var result = new List<PblDashboard>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var (pageRef, pageNode) in PageNodes(appNode))
        {
            if (pageNode.Type != "QB::Dashboard") continue;

            var name = ResolveScalar(pageNode, "Name")?.Trim();
            if (string.IsNullOrEmpty(name)) name = pageRef;
            if (name.Length > MAX_PAGE_NAME_LENGTH) name = name[..MAX_PAGE_NAME_LENGTH];
            var unique = NumberedName(seen, name);
            if (!string.Equals(unique, name, StringComparison.Ordinal))
                issues.Add(Warning("QBL_DUPLICATE_PAGE_NAME", $"Dashboard '{name}' is already defined; imported as '{unique}'.", pageRef));

            var dashboard = new PblDashboard { LogicalRef = pageRef, Name = unique };
            foreach (var (_, tabNode) in pageNode.ChildMap("Tabs"))
            {
                var tab = new PblDashboardTab { Name = ResolveScalar(tabNode, "Name")?.Trim() is { Length: > 0 } tabName ? tabName : $"Tab {dashboard.Tabs.Count + 1}" };
                foreach (var (widgetRef, widgetNode) in tabNode.ChildMap("Widgets"))
                {
                    var widget = ConvertDashboardWidget(widgetNode);
                    if (widget is null)
                    {
                        var widgetLabel = NullIfBlank(ResolveScalar(widgetNode, "Name")) ?? InferFieldName(widgetRef, null);
                        issues.Add(Warning("QBL_UNSUPPORTED_DASHBOARD_WIDGET", $"Dashboard '{unique}' has a widget ('{widgetLabel}', type '{widgetNode.Type}') with no equivalent in PowerBase, so it was not imported. Recreate this widget manually on the dashboard if you need it.", pageRef));
                        continue;
                    }
                    tab.Widgets.Add(widget);
                }
                dashboard.Tabs.Add(tab);
            }

            if (dashboard.Tabs.Count == 0)
                dashboard.Tabs.Add(new PblDashboardTab { Name = "Tab 1" });
            result.Add(dashboard);
        }

        return result;
    }

    private static PblDashboardWidget? ConvertDashboardWidget(QblResourceNode node)
    {
        int Number(string key, int fallback) => int.TryParse(ResolveScalar(node, key), out var n) ? n : fallback;
        // Quickbase counts its canvas in small rows; PowerBase's dashboard grid has 12 columns of taller rows.
        var widget = new PblDashboardWidget
        {
            Title = ResolveScalar(node, "Title")?.Trim() ?? "",
            ShowTitle = !string.Equals(ResolveScalar(node, "ShowTitle"), "false", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(ResolveScalar(node, "Title")),
            X = Math.Clamp(Number("X", 0), 0, 11),
            Y = Math.Max(0, Number("Y", 0) / 6),
            W = Math.Clamp(Number("Width", 4), 1, 12),
            H = Math.Max(2, (int)Math.Ceiling(Number("Height", 12) / 6.0)),
        };
        widget.X = Math.Min(widget.X, 12 - widget.W);

        string? ReportRef()
        {
            var reference = node.PropertyRef("Report");
            var table = reference?["Table"];
            var report = reference?["Report"] ?? reference?["Chart"];
            return table is null || report is null ? null : Qualify(table, report);
        }

        switch (node.Type)
        {
            case "QB::Dashboard::Widget::Table" or "QB::Dashboard::Widget::Summary" or "QB::Dashboard::Widget::Chart":
                widget.WidgetType = "Report";
                widget.ReportRef = ReportRef();
                return widget.ReportRef is null ? null : widget;
            case "QB::Dashboard::Widget::Spacer":
                widget.WidgetType = "Spacer";
                return widget;
            case "QB::Dashboard::Widget::RichText":
                widget.WidgetType = "Text";
                widget.Content = ResolveScalar(node, "Content") ?? "";
                return widget;
            case "QB::Dashboard::Widget::WebPage":
                widget.WidgetType = "WebPage";
                widget.Url = ResolveScalar(node, "Url");
                return string.IsNullOrWhiteSpace(widget.Url) ? null : widget;
            case "QB::Dashboard::Widget::Button::OpenLink":
                widget.WidgetType = "ButtonBar";
                widget.ButtonLabel = ResolveScalar(node, "Text") ?? "Open";
                widget.Url = ResolveScalar(node, "Link");
                widget.ButtonColor = NullIfBlank(ResolveScalar(node, "Color"));
                widget.OpenInNewTab = string.Equals(ResolveScalar(node, "OpenInNewWindow"), "true", StringComparison.OrdinalIgnoreCase);
                return string.IsNullOrWhiteSpace(widget.Url) ? null : widget;
            case "QB::Dashboard::Widget::Button::OpenReport":
                widget.WidgetType = "ButtonBar";
                widget.ButtonLabel = ResolveScalar(node, "Text") ?? "Open report";
                widget.ReportRef = ReportRef();
                widget.ButtonColor = NullIfBlank(ResolveScalar(node, "Color"));
                widget.OpenInNewTab = string.Equals(ResolveScalar(node, "OpenInNewWindow"), "true", StringComparison.OrdinalIgnoreCase);
                return widget.ReportRef is null ? null : widget;
            default:
                return null; // Search, KPI …
        }
    }

    /// <summary>The app's pages. A real export wraps them like it wraps forms — <c>Pages: { Resources: { $Page_X: … } }</c> — while a
    /// hand-written one may list them directly under <c>Pages</c>; both are read.</summary>
    private static IReadOnlyDictionary<string, QblResourceNode> PageNodes(QblResourceNode appNode)
    {
        var result = new Dictionary<string, QblResourceNode>(StringComparer.Ordinal);

        if (appNode.Children.TryGetValue("Pages", out var raw) && raw is IReadOnlyDictionary<string, object?> wrapper)
        {
            if (wrapper.TryGetValue("Resources", out var resourcesRaw) && resourcesRaw is IReadOnlyDictionary<string, object?> resources)
            {
                foreach (var (key, value) in resources)
                    if (value is QblResourceNode node) result[key] = node;
            }
            else
            {
                foreach (var (key, value) in wrapper)
                    if (value is QblResourceNode node) result[key] = node;
            }
        }

        return result;
    }

    private const int MAX_VARIABLE_NAME_LENGTH = 100;
    private const int MAX_VARIABLE_VALUE_LENGTH = 500;
    private const int MAX_PAGE_NAME_LENGTH = 200;

    /// <summary>Quickbase writes another table's id as the pseudo-field <c>[_DBID_TABLE_NAME]</c>
    /// (the table's name upper-cased, non-alphanumerics collapsed to underscores). PowerBase
    /// spells the same thing <c>Dbid("Table Name")</c> — a real function that resolves a table id
    /// by name at evaluation time — so this is a direct rename rather than an approximation.
    /// These appear throughout record-URL formulas, which is what makes them worth translating.
    ///
    /// A ref naming a table that isn't in this import (real exports carry plenty, left over from
    /// other apps or deleted tables) is left untouched and flagged: there's nothing to point it at,
    /// and inventing a target would be worse than saying so.</summary>
    private static void RewriteQuickbaseTableIdRefs(List<PblTable> tables, List<PblIssue> issues)
    {
        var tableNameBySlug = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var t in tables)
            tableNameBySlug[QuickbaseTableSlug(t.Name)] = t.Name;

        // Tables keep their source alias (see PblTable.AliasHint), so [_DBID_X] naming one of them already resolves as written.
        var aliasSlugs = tables.Where(t => t.AliasHint is not null).Select(t => t.AliasHint!["_DBID_".Length..]).ToHashSet(StringComparer.Ordinal);

        foreach (var table in tables)
        {
            foreach (var field in table.Fields)
            {
                if (!string.Equals(field.TypeCode, "Formula", StringComparison.OrdinalIgnoreCase) ||
                    string.IsNullOrWhiteSpace(field.FormulaExpression))
                    continue;

                var unresolved = new List<string>();
                field.FormulaExpression = ReplaceOutsideStringLiterals(field.FormulaExpression, QuickbaseTableIdRef, m =>
                {
                    var slug = m.Groups["slug"].Value;
                    if (aliasSlugs.Contains(slug))
                        return m.Value;
                    if (tableNameBySlug.TryGetValue(slug, out var tableName))
                        return $"Dbid(\"{tableName}\")";

                    unresolved.Add(slug);
                    return m.Value;
                });

                foreach (var slug in unresolved.Distinct())
                {
                    issues.Add(Warning(
                        "QBL_FORMULA_UNKNOWN_TABLE_REF",
                        $"Formula field '{field.Name}' references Quickbase table '{slug}', which is not part of this import; left as-is for manual review.",
                        field.LogicalRef));
                }
            }
        }
    }

    /// <summary>Quickbase formulas can name a field by its numeric id — <c>[1226]</c>. Each is rewritten to the field's name through the table's
    /// source-id map; an id that does not resolve is left as written and reported (the formula then needs manual review).</summary>
    private static void RewriteNumericFieldRefs(List<PblTable> tables, Dictionary<string, Dictionary<int, string>> fieldNameBySourceId, HashSet<string> variableNames, List<PblIssue> issues)
    {
        foreach (var table in tables)
        {
            var byId = fieldNameBySourceId.GetValueOrDefault(table.LogicalRef);
            if (byId is null) continue;

            foreach (var field in table.Fields.Where(f => string.Equals(f.TypeCode, "Formula", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(f.FormulaExpression)))
            {
                var unresolved = new List<string>();
                field.FormulaExpression = ReplaceOutsideStringLiterals(field.FormulaExpression!, NumericFieldRef, m =>
                {
                    if (variableNames.Contains(m.Groups["id"].Value))
                        return m.Value;
                    if (int.TryParse(m.Groups["id"].Value, out var id) && byId.TryGetValue(id, out var name))
                        return $"[{name}]";
                    unresolved.Add(m.Groups["id"].Value);
                    return m.Value;
                });

                foreach (var id in unresolved.Distinct())
                    issues.Add(Warning("QBL_FORMULA_UNKNOWN_FIELD_ID", $"Formula field '{field.Name}' refers to field id {id}, which is not on its table; left as written for manual review.", field.LogicalRef));
            }
        }
    }

    /// <summary>The formulas inside form rules (a "formula is true" condition, or a mixed condition tree turned into a formula) name fields the same
    /// way table formulas do, so they get the same numeric-id rewrite.</summary>
    private static void RewriteRuleFormulas(List<PblForm> forms, Dictionary<string, Dictionary<int, string>> fieldNameBySourceId, HashSet<string> variableNames, List<PblIssue> issues)
    {
        foreach (var form in forms)
        {
            var byId = fieldNameBySourceId.GetValueOrDefault(form.TableRef);
            if (byId is null) continue;

            foreach (var rule in form.Rules.Where(r => r.IsExpressionMode && !string.IsNullOrWhiteSpace(r.ExpressionText)))
            {
                var unresolved = new List<string>();
                rule.ExpressionText = ReplaceOutsideStringLiterals(rule.ExpressionText!, NumericFieldRef, m =>
                {
                    if (variableNames.Contains(m.Groups["id"].Value))
                        return m.Value;
                    if (int.TryParse(m.Groups["id"].Value, out var id) && byId.TryGetValue(id, out var name))
                        return $"[{name}]";
                    unresolved.Add(m.Groups["id"].Value);
                    return m.Value;
                });

                foreach (var id in unresolved.Distinct())
                    issues.Add(Warning("QBL_FORMULA_UNKNOWN_FIELD_ID", $"Form rule '{rule.Name}' refers to field id {id}, which is not on its table; left as written for manual review.", rule.LogicalRef));
            }
        }
    }

    private static readonly Regex NumericFieldRef = new(@"\[(?:_fid_)?(?<id>\d+)\]", RegexOptions.Compiled);

    private static readonly Regex QuickbaseTableIdRef = new(@"\[_DBID_(?<slug>[A-Za-z0-9_]+)\]", RegexOptions.Compiled);

    /// <summary>Applies <paramref name="replace"/> only to the parts of <paramref name="source"/>
    /// outside double-quoted strings and // comments. Real formulas embed <c>[_DBID_X]</c> inside URL string
    /// literals as part of Quickbase's own <c>&lt;!~db~…~db~&gt;</c> markup, where it is text rather
    /// than a reference — substituting there would splice quotes into the middle of a string and
    /// corrupt the formula rather than translate it.</summary>
    private static string ReplaceOutsideStringLiterals(string source, Regex pattern, MatchEvaluator replace)
    {
        var result = new System.Text.StringBuilder(source.Length);
        var segmentStart = 0;
        var i = 0;

        while (i < source.Length)
        {
            var isComment = source[i] == '/' && i + 1 < source.Length && source[i + 1] == '/';
            if (source[i] != '"' && !isComment)
            {
                i++;
                continue;
            }

            // Code since the last string or comment ends here - rewrite it, then copy the string / comment verbatim.
            result.Append(pattern.Replace(source[segmentStart..i], replace));

            if (isComment)
            {
                // A // comment runs to the end of its line; an id such as [16] inside it is commented-out code, not a reference.
                var lineEnd = source.IndexOf((char)10, i);
                var end = lineEnd < 0 ? source.Length : lineEnd;
                result.Append(source[i..end]);
                i = end;
                segmentStart = i;
                continue;
            }

            var stringStart = i;
            i++; // opening quote
            while (i < source.Length)
            {
                if (source[i] == '\\' && i + 1 < source.Length) { i += 2; continue; } // escape
                if (source[i] == '"') { i++; break; }
                i++;
            }

            result.Append(source[stringStart..i]);
            segmentStart = i;
        }

        result.Append(pattern.Replace(source[segmentStart..], replace));
        return result.ToString();
    }

    private static string QuickbaseTableSlug(string tableName) =>
        new(tableName.ToUpperInvariant().Select(c => char.IsLetterOrDigit(c) ? c : '_').ToArray());

    // ── Roles (Pass D) ───────────────────────────────────────────────────────

    /// <summary>Confirmed real shape: the actual CRUD grants live on the TABLE's own
    /// <c>RolePermissions</c> map, keyed by role ref — not on the Role node. <c>When:
    /// Always/Never</c> maps cleanly to PowerBase's RecordScopes; a <c>CustomAccessCriteria</c>
    /// (Quickbase's own query-criteria mini-language, a different syntax entirely from
    /// PowerBase.Formula) has no translation and is flagged rather than guessed at.</summary>
    private static PblTablePermission ConvertTablePermission(
        string tableRef, string tableName, string roleRefKey, Dictionary<string, object?> perms,
        Dictionary<int, string> fieldNameBySourceId, List<PblIssue> issues)
    {
        var view = ParseRecordAccess(perms, "CanViewRecords", tableName, roleRefKey, fieldNameBySourceId, issues);
        var modify = ParseRecordAccess(perms, "CanModifyRecords", tableName, roleRefKey, fieldNameBySourceId, issues);

        var permission = new PblTablePermission
        {
            TableRef = tableRef,
            ViewScope = view.Scope,
            RecordFilter = view.Filter,
            CanAdd = GetBool(perms, "CanAddRecords"),
            CanDelete = GetBool(perms, "CanDeleteRecords"),
            CanSaveSharedReports = GetBool(perms, "CanSaveCommonReports"),
            CanEditFieldProperties = GetBool(perms, "CanEditFieldProperties"),
        };

        // PowerBase keeps a separate "modify" record filter beside the view filter (what the role may edit or delete, bounded by what it can
        // see). A Quickbase custom Modify rule is always carried as that filter, as written — even when it is the same as the view rule —
        // so the role screen shows "Custom Rules" on Modify like Quickbase does. If its criteria could not be translated there is nothing
        // to carry, and modify access stays at None (least privilege; ParseRecordAccess reported why).
        if (view.Scope == "None")
        {
            permission.ModifyScope = "None"; // cannot modify what you cannot see — the same in Quickbase
        }
        else if (modify.Scope == "AllRecords" && modify.IsCustomRule && modify.Filter is not null)
        {
            permission.ModifyScope = "AllRecords";
            permission.ModifyRecordFilter = modify.Filter;
        }
        else
        {
            permission.ModifyScope = modify.Scope;
        }

        return permission;
    }

    private sealed record RecordAccess(string Scope, PblFilterGroup? Filter, bool IsCustomRule);

    /// <summary>
    /// Quickbase's <c>When</c> is Always / Never / CustomRule; the criteria text only counts for CustomRule (every role carries
    /// stale placeholder criteria next to Always/Never — in cares, 2,500 of them — which must be ignored, not applied). A CustomRule
    /// that cannot be translated into a PowerBase filter becomes "no access": an access rule is never silently widened.
    /// </summary>
    private static RecordAccess ParseRecordAccess(
        Dictionary<string, object?> perms, string key, string tableName, string roleRefKey,
        Dictionary<int, string> fieldNameBySourceId, List<PblIssue> issues)
    {
        if (!perms.TryGetValue(key, out var raw) || raw is not Dictionary<string, object?> access)
            return new RecordAccess("None", null, false);

        var when = access.TryGetValue("When", out var w) ? w?.ToString() : null;

        switch (when)
        {
            case "Always":
                return new RecordAccess("AllRecords", null, false);
            case "Never":
                return new RecordAccess("None", null, false);
            case "CustomRule":
            {
                var criteria = access.TryGetValue("CustomAccessCriteria", out var crit) ? crit?.ToString() : null;
                var result = QblCriteriaTranslator.Translate(criteria, id => fieldNameBySourceId.GetValueOrDefault(id));
                if (result.Succeeded)
                    return new RecordAccess("AllRecords", result.Filter, true);

                issues.Add(Warning(
                    "QBL_ROLE_CUSTOM_RULE_UNTRANSLATABLE",
                    $"Table '{tableName}' role '{roleRefKey}': {key} uses a custom rule that cannot be translated ({result.Problem}); the role has no record access on this table.",
                    roleRefKey));
                return new RecordAccess("None", null, true);
            }
            default:
                return new RecordAccess(WarnUnknownAccessWhen(when, key, tableName, roleRefKey, issues), null, false);
        }
    }

    /// <summary>Field-level <c>RolePermissions</c> (role → View/Modify/None) onto the owning role's table permission. Only fields a role is
    /// restricted on are listed — anything not listed keeps PowerBase's default (Modify), the same as in the source.</summary>
    private static void ApplyFieldPermissions(
        List<PblTable> tables, Dictionary<string, QblResourceNode> tableNodeByRef,
        Dictionary<string, Dictionary<string, string>> fieldNameByRefPerTable, List<PblRelationship> relationships,
        List<PblRole> roles, List<PblIssue> issues)
    {
        var roleByRef = roles.ToDictionary(r => r.LogicalRef, StringComparer.Ordinal);

        foreach (var table in tables)
        {
            var names = fieldNameByRefPerTable[table.LogicalRef];
            foreach (var (fieldRef, fieldNode) in tableNodeByRef[table.LogicalRef].ChildMap("Fields"))
            {
                if (!fieldNode.Properties.TryGetValue("RolePermissions", out var rpRaw) || rpRaw is not Dictionary<string, object?> byRole)
                    continue;

                // A report link is not converted as an ordinary field (PowerBase creates it per relationship / standalone link), so it is
                // not in the field-name map: it is found by its link label and, when applied, by its source field id.
                int? reportLinkSourceId = null;
                if (!names.TryGetValue(fieldRef, out var fieldName))
                {
                    if (fieldNode.Type != "QB::Field::ReportLink")
                        continue;
                    var qualifiedLink = Qualify(table.LogicalRef, fieldRef);
                    var standalone = table.ReportLinks.FirstOrDefault(l => l.LogicalRef == qualifiedLink);
                    var relLink = relationships.FirstOrDefault(r => r.ReportLink?.LogicalRef == qualifiedLink)?.ReportLink;
                    fieldName = relLink?.Label ?? standalone?.Label ?? standalone?.Name;
                    reportLinkSourceId = relLink?.SourceId ?? standalone?.SourceId;
                    if (reportLinkSourceId is null)
                    {
                        issues.Add(Warning("QBL_FIELD_PERMISSION_FIELD_UNRESOLVED", $"Table '{table.Name}': report link '{fieldName ?? fieldRef}' has field access set per role, but the link was not imported with its field id, so that field access was not applied.", fieldRef));
                        continue;
                    }
                    fieldName = string.IsNullOrWhiteSpace(fieldName) ? $"#{reportLinkSourceId}" : fieldName;
                }

                foreach (var (roleRef, accessRaw) in byRole)
                {
                    var access = accessRaw?.ToString();
                    var roleLabel = roleByRef.GetValueOrDefault(roleRef)?.Name ?? InferFieldName(roleRef, null);
                    if (access is not ("View" or "Modify" or "None"))
                    {
                        issues.Add(Warning("QBL_FIELD_PERMISSION_UNKNOWN", $"Field '{fieldName}' has a permission entry for role '{roleLabel}' with access level '{access}', which PowerBase does not support (only View, Modify or None). That permission was not applied — please set this field's access for role '{roleLabel}' manually in PowerBase after import.", fieldRef));
                        continue;
                    }
                    if (access == "Modify")
                        continue;

                    var permission = roleByRef.GetValueOrDefault(roleRef)?.TablePermissions.FirstOrDefault(p => p.TableRef == table.LogicalRef);
                    if (permission is null)
                    {
                        issues.Add(Warning("QBL_FIELD_PERMISSION_ROLE_UNRESOLVED", $"Field '{fieldName}' restricts access for role '{roleLabel}', but that role has no permission entry for table '{table.Name}'. This field restriction was not applied — please check that role's permissions on table '{table.Name}' after import.", fieldRef));
                        continue;
                    }

                    permission.FieldAccessLevel = "CustomAccess";
                    permission.FieldPermissions.Add(new PblFieldPermission { FieldName = fieldName, Access = access, ReportLinkSourceId = reportLinkSourceId });
                }
            }
        }
    }

    private static string WarnUnknownAccessWhen(string? when, string key, string tableName, string roleRefKey, List<PblIssue> issues)
    {
        issues.Add(Warning(
            "QBL_UNSUPPORTED_ROLE_ACCESS_WHEN",
            $"Table '{tableName}' role '{roleRefKey}' uses {key} value '{when}', which has no confirmed PowerBase equivalent; defaulting to no access.",
            roleRefKey));
        return "None";
    }

    private static bool GetBool(Dictionary<string, object?> dict, string key)
    {
        if (!dict.TryGetValue(key, out var v) || v is null)
            return false;
        if (v is bool b)
            return b;
        return bool.TryParse(v.ToString(), out var parsed) && parsed;
    }

    // ── Relationships (Pass B) ──────────────────────────────────────────────

    private sealed class RelationshipFieldCollector
    {
        /// <summary>Keyed by the relationship ref from Reference.Relationship.</summary>
        public Dictionary<string, ReferenceFieldInfo> References { get; } = new(StringComparer.Ordinal);

        /// <summary>Keyed by the relationship ref from Lookup.Relationship.</summary>
        public Dictionary<string, List<LookupFieldInfo>> Lookups { get; } = new(StringComparer.Ordinal);

        /// <summary>Keyed by the Reference field's own ref, from Summary.ReferenceField.</summary>
        public Dictionary<string, List<SummaryFieldInfo>> SummariesByReferenceFieldRef { get; } = new(StringComparer.Ordinal);

        /// <summary>Every Reference/Lookup/Summary field of the table, whether or not it could be turned into part of a relationship.</summary>
        public List<RelFieldRecord> Registered { get; } = [];

        /// <summary>Field refs that did become part of a relationship (so need no stand-in).</summary>
        public HashSet<string> Materialized { get; } = new(StringComparer.Ordinal);

        /// <summary>Why a field could not become part of a relationship, where the converter already knows.</summary>
        public Dictionary<string, (string Code, string Reason)> Reasons { get; } = new(StringComparer.Ordinal);
    }

    /// <summary>What the converter needs to keep a Reference/Lookup/Summary field that could not become part of a relationship: the
    /// source's own identity and a readable definition, plus a lossless snapshot of the node.</summary>
    private sealed record RelFieldRecord(
        string Kind, string FieldRef, string Name, string? Label, int? SourceId, string? Description, string? HelpText,
        string QblType, string PlaceholderType, string Definition, string MetadataJson);

    private sealed record ReferenceFieldInfo(string FieldRef, string Name, string? Label, bool IsRequired, int? SourceId = null, string? FilterFieldRef = null, string? MatchFieldRef = null, string? Description = null, bool LinkToParent = false, PblFieldFlags? Flags = null, string? ProxyFieldRef = null, string? DefaultValue = null, string? Formula = null, string? FormulaDisplayType = null, string? LookupRelRef = null);
    /// <summary>A Reference field's Quickbase default (the parent record's key a new child record starts linked to, e.g. "1"); "None" and blank =
    /// no default.</summary>
    private static string? ReferenceDefault(string? raw) =>
        string.IsNullOrWhiteSpace(raw) || string.Equals(raw.Trim(), "None", StringComparison.OrdinalIgnoreCase) ? null : raw.Trim();

    /// <summary>A Quickbase reference field whose value is a formula ("CurrentUser" = User(), "GeneralSettings" = 1, "RecordID" = [Record ID#]):
    /// the parent is worked out by the formula, not picked. PowerBase's calculated Reference does the same, so the formula goes with the
    /// relationship and is set on the reference field once it exists. A formula with no result line (all comments) keeps its comments and
    /// returns blank, the same as Quickbase.</summary>
    private static void ApplyReferenceFormula(PblRelationship rel, ReferenceFieldInfo reference, List<PblIssue> issues)
    {
        if (reference.Formula is not { } formula) return;
        var resultType = reference.FormulaDisplayType is { } displayType && QblFieldTypeMap.TryMapFormulaResultType(displayType, out var mapped) ? mapped : null;
        if (HasNoResultLine(formula))
        {
            if (resultType is null || BlankFormulaFor(resultType) is not { } blank) return;
            issues.Add(Warning("QBL_EMPTY_FORMULA", $"Reference field '{reference.Name}' has a formula with no result line; imported as a calculated reference that stays blank.", rel.LogicalRef));
            formula = WithBlankResult(formula, blank);
        }
        rel.ReferenceFormula = formula;
        rel.ReferenceFormulaResultType = resultType;
    }

    /// <summary>A formula that has no result line (every line is a comment, or only <c>var</c> lines) with a blank result added as its last
    /// line: the comments stay readable in the formula, and the result is blank, the same as Quickbase's.</summary>
    internal static string WithBlankResult(string formula, string blank) => formula.TrimEnd() + "\n" + blank;

    private sealed record LookupFieldInfo(string FieldRef, string Name, string? Label, string? TargetFieldRef, int? SourceId = null, string? Description = null, bool LinkToParent = false, PblFieldFlags? Flags = null,
        PowerBase.Domain.FieldSettings.RelationshipDisplaySettings? UrlDisplay = null);
    private sealed record SummaryFieldInfo(string FieldRef, string Name, string? Label, string Function, string? TargetFieldRef, string? Query = null, int? SourceId = null, string? Description = null, PblFieldFlags? Flags = null);

    /// <summary>If the raw target ref is one of <paramref name="tableRef"/>'s Address shadow
    /// sub-component fields (see the per-table maps built in <see cref="Convert"/>), redirects it
    /// to the actual composite Address field's ref plus the canonical sub-field key - otherwise
    /// passes the ref through unchanged with no sub-field. Consulted from Pass B (relationship
    /// resolution), not Pass A's field-collection loop, because a Lookup/Summary lives on one
    /// table but targets a field on a *different* table (parent for Lookup, child for Summary) -
    /// that owning table's own field-level scan isn't visible until every table has been walked.</summary>
    private static (string? TargetFieldRef, string? TargetSubField) ResolveAddressTarget(
        string tableRef,
        string? rawTargetFieldRef,
        Dictionary<string, Dictionary<string, (string CompositeFieldRef, string SubFieldKey)>> addressSubComponentOwnerByTableRef)
    {
        if (rawTargetFieldRef is not null &&
            addressSubComponentOwnerByTableRef.TryGetValue(tableRef, out var tableMap) &&
            tableMap.TryGetValue(rawTargetFieldRef, out var owner))
            return (owner.CompositeFieldRef, owner.SubFieldKey);
        return (rawTargetFieldRef, null);
    }

    private static void CollectRelationshipField(string tableRef, string fieldRef, QblResourceNode fieldNode, RelationshipFieldCollector collector, List<PblIssue> issues)
    {
        var label = ResolveScalar(fieldNode, "Label");
        var name = InferFieldName(fieldRef, label);

        // Every relationship field is registered first: if it never becomes part of a relationship, a stand-in field keeps its place.
        void Register(string kind, string placeholderType, string definition) =>
            collector.Registered.Add(new RelFieldRecord(kind, fieldRef, name, NullIfBlank(label), fieldNode.SourceId,
                NullIfBlank(ResolveScalar(fieldNode, "Comments")), NullIfBlank(ResolveScalar(fieldNode, "HelpText")),
                fieldNode.Type, placeholderType, definition, QblPlaceholders.SnapshotJson(fieldNode)));

        void Fail(string code, string reason, string placeholderType)
        {
            collector.Reasons[fieldRef] = (code, reason);
            issues.Add(Warning(code, $"{reason}; a placeholder {placeholderType} field was created in its place.", fieldRef));
        }

        switch (fieldNode.Type)
        {
            case "QB::Field::Reference":
            {
                var relRef = NestedRef(fieldNode, "Reference", "Relationship")?["Relationship"];
                Register("Reference", "Number", $"Reference field; relationship '{relRef ?? "(none)"}'");
                foreach (var message in QblUnmappedSettings.ForField(fieldNode))
                    issues.Add(Warning("QBL_FIELD_SETTING_NOT_CARRIED", $"Field '{name}': {message}", Qualify(tableRef, relRef ?? fieldRef)));
                if (relRef is null)
                {
                    Fail("QBL_REFERENCE_MISSING_RELATIONSHIP", $"Reference field '{name}' has no resolvable relationship", "Number");
                    return;
                }
                // "Conditional values": only parent records whose MatchField equals this record's FilterField are offered.
                string? filterFieldRef = null, matchFieldRef = null;
                if (fieldNode.Properties.TryGetValue("Reference", out var referenceBag) && referenceBag is Dictionary<string, object?> referenceMap
                    && referenceMap.TryGetValue("ConditionalValues", out var conditional) && conditional is Dictionary<string, object?> conditionalMap)
                {
                    filterFieldRef = (conditionalMap.GetValueOrDefault("FilterField") as QblRef)?["Field"];
                    matchFieldRef = (conditionalMap.GetValueOrDefault("MatchField") as QblRef)?["Field"];
                }
                // Quickbase's "Proxy field" of this reference: the child field that stands in for it on forms and reports.
                var proxyFieldRef = NestedRef(fieldNode, "Reference", "Proxy")?["Field"];
                // A lookup used as the reference (Quickbase: a Reference field with its own "Reference: Lookup"): the field is that lookup, of
                // another relationship of this table. It is collected as that relationship's lookup too; the relationship is then built on it.
                var (lookupRelRef, lookupTargetRef) = ReferenceLookupOf(fieldNode);
                if (lookupRelRef is not null)
                {
                    if (!collector.Lookups.TryGetValue(lookupRelRef, out var lookupList))
                        collector.Lookups[lookupRelRef] = lookupList = [];
                    lookupList.Add(new LookupFieldInfo(fieldRef, name, NullIfBlank(label), lookupTargetRef, fieldNode.SourceId, NullIfBlank(ResolveScalar(fieldNode, "Comments")),
                        NestedBool(fieldNode, "Reference", "DisplayAsLinkToParent"), FlagsOf(fieldNode)));
                }
                collector.References[relRef] = new ReferenceFieldInfo(fieldRef, name, NullIfBlank(label), fieldNode.PropertyBool("IsRequired"), fieldNode.SourceId, filterFieldRef, matchFieldRef, NullIfBlank(ResolveScalar(fieldNode, "Comments")), NestedBool(fieldNode, "Reference", "DisplayAsLinkToParent"), FlagsOf(fieldNode), proxyFieldRef, ReferenceDefault(ResolveScalar(fieldNode, "DefaultValue")),
                    NullIfBlank(ResolveScalar(fieldNode, "Formula")), NestedString(fieldNode, "Reference", "DisplayType"), lookupRelRef);
                return;
            }
            case "QB::Field::Lookup":
            {
                var relRef = NestedRef(fieldNode, "Lookup", "Relationship")?["Relationship"];
                var targetFieldRef = NestedRef(fieldNode, "Lookup", "TargetField")?["Field"];
                foreach (var message in QblUnmappedSettings.ForField(fieldNode))
                    issues.Add(Warning("QBL_FIELD_SETTING_NOT_CARRIED", $"Field '{name}': {message}", Qualify(tableRef, fieldRef)));
                Register("Lookup", QblPlaceholders.TEXT, $"Lookup of field '{targetFieldRef ?? "(none)"}' through relationship '{relRef ?? "(none)"}'");
                if (relRef is null)
                {
                    Fail("QBL_LOOKUP_MISSING_RELATIONSHIP", $"Lookup field '{name}' has no resolvable relationship", QblPlaceholders.TEXT);
                    return;
                }
                if (!collector.Lookups.TryGetValue(relRef, out var list))
                    collector.Lookups[relRef] = list = [];
                list.Add(new LookupFieldInfo(fieldRef, name, NullIfBlank(label), targetFieldRef, fieldNode.SourceId, NullIfBlank(ResolveScalar(fieldNode, "Comments")), NestedBool(fieldNode, "Lookup", "DisplayAsLinkToParent"), FlagsOf(fieldNode),
                    QblFieldMapper.LookupUrlDisplay(fieldNode)));
                return;
            }
            case "QB::Field::Summary":
            {
                // Confirmed real shape: ReferenceField is !Ref{Table, Field} - both parts. The
                // Field part alone is NOT enough to identify which relationship this Summary
                // belongs to: real exports show different child tables independently
                // auto-naming their own Reference field with the identical local key (e.g. two
                // unrelated child tables both ending up with "$Field_Related_Import"), so two
                // different relationships into the same parent can share that raw Field ref.
                // Keying by the (Table, Field) pair - not Field alone - is what disambiguates
                // them; matched against the relationship's own ChildTableRef in
                // ResolveRelationshipLookupsAndSummaries.
                var referenceField = NestedRef(fieldNode, "Summary", "ReferenceField");
                var referenceFieldTableRef = referenceField?["Table"];
                var referenceFieldRef = referenceField?["Field"];
                var summaryProps = fieldNode.Properties.TryGetValue("Summary", out var s) ? s as Dictionary<string, object?> : null;
                var qblFunction = summaryProps?.TryGetValue("Function", out var fn) == true ? fn?.ToString() : null;
                var query = summaryProps?.TryGetValue("Query", out var q) == true ? NullIfBlank(q?.ToString()) : null;
                var summarized = NestedRef(fieldNode, "Summary", "FieldToSummarize")?["Field"];

                foreach (var message in QblUnmappedSettings.ForField(fieldNode))
                    issues.Add(Warning("QBL_FIELD_SETTING_NOT_CARRIED", $"Field '{name}': {message}", Qualify(tableRef, fieldRef)));
                var summaryPlaceholderType = QblPlaceholders.TypeForSummaryFunction(qblFunction);
                Register("Summary", summaryPlaceholderType,
                    $"Summary: {qblFunction ?? "(no function)"}{(summarized is null ? "" : $" of field '{summarized}'")} through reference field '{referenceFieldTableRef ?? "(none)"}::{referenceFieldRef ?? "(none)"}'"
                    + (query is null ? "" : $" where {query}"));

                if (referenceFieldTableRef is null || referenceFieldRef is null || qblFunction is null)
                {
                    Fail("QBL_SUMMARY_UNRESOLVED_REFERENCE", $"Summary field '{name}' has a broken relationship/function reference", summaryPlaceholderType);
                    return;
                }

                var function = MapSummaryFunction(qblFunction);
                if (function is null)
                {
                    Fail("QBL_UNSUPPORTED_SUMMARY_FUNCTION", $"Summary field '{name}' uses function '{qblFunction}', which has no PowerBase equivalent", summaryPlaceholderType);
                    return;
                }

                var targetFieldRef = summarized;
                var referenceFieldKey = Qualify(referenceFieldTableRef, referenceFieldRef);
                if (!collector.SummariesByReferenceFieldRef.TryGetValue(referenceFieldKey, out var slist))
                    collector.SummariesByReferenceFieldRef[referenceFieldKey] = slist = [];
                slist.Add(new SummaryFieldInfo(fieldRef, name, NullIfBlank(label), function, targetFieldRef, query, fieldNode.SourceId, NullIfBlank(ResolveScalar(fieldNode, "Comments")), FlagsOf(fieldNode)));
                return;
            }
            case "QB::Field::ReferenceProxy":
                // PowerBase derives a relationship's proxy from its first lookup (see ReferenceProxyRules); the proxy is not a separate field.
                issues.Add(Warning("QBL_REFERENCE_PROXY_NOT_SEPARATE",
                    $"Reference proxy field '{name}' is represented by the relationship's proxy field in PowerBase; no separate field is created.", fieldRef));
                return;
            default:
                // QB::Field::ReportLink is handled by AttachReportLinks (a relationship's own link, a standalone link, or a stand-in field).
                return;
        }
    }

    /// <summary>PowerBase's SummaryFunctions is {Count, Exists, Sum, Avg, Min, Max, DistinctCount,
    /// CombinedText}; QBL's is {Count, Total, Average, Maximum, Minimum, StdDeviation, CombinedText,
    /// DistinctCount}. StdDeviation has no PowerBase equivalent — flagged by the caller, never
    /// approximated into a different function.</summary>
    private static string? MapSummaryFunction(string qblFunction) => qblFunction switch
    {
        "Count" => "Count",
        "Total" => "Sum",
        "Average" => "Avg",
        "Maximum" => "Max",
        "Minimum" => "Min",
        "AnyRelatedRecords" => "Exists",
        "DistinctCount" => "DistinctCount",
        "CombinedText" => "CombinedText",
        _ => null,
    };

    /// <summary>A Reference field can share its name with a PowerBase system field ("Last Modified By" is a common one, pointing
    /// at a users table) or with another field on the child table. PowerBase needs names and labels unique per table, so the
    /// reference field is renamed with a number — same treatment as a repeated field label — instead of blocking the import.</summary>
    private static void EnsureUniqueReferenceName(
        PblRelationship relationship, string relRef, string referenceFieldRef, Dictionary<string, string> fieldNameByRef, HashSet<string> seenFieldNames,
        List<PblTable> tables, List<PblIssue> issues)
    {
        var systemNames = QblFieldTypeMap.SystemFieldNames.Values;
        bool Taken(string name) => seenFieldNames.Contains(name) || systemNames.Contains(name, StringComparer.OrdinalIgnoreCase);

        var original = relationship.ReferenceFieldName;
        var unique = original;
        for (var n = 2; Taken(unique); n++)
            unique = $"{original} ({n})";

        seenFieldNames.Add(unique);
        if (string.Equals(unique, original, StringComparison.Ordinal))
            return;

        var suffix = unique[original.Length..];
        relationship.ReferenceFieldName = unique;
        relationship.ReferenceFieldLabel = (relationship.ReferenceFieldLabel ?? original) + suffix;
        // A lookup used as the reference keeps the source field (and its ref) for itself; only the hidden reference was renamed.
        if (relationship.ReferenceLookupName is null)
            fieldNameByRef[referenceFieldRef] = unique;

        var tableName = tables.FirstOrDefault(t => t.LogicalRef == relationship.ChildTableRef)?.Name ?? relationship.ChildTableRef;
        issues.Add(Warning("QBL_DUPLICATE_FIELD_NAME", $"Reference field '{original}' clashes with another field on table '{tableName}'; imported as '{unique}'.", relRef));
    }

    /// <summary>Builds a relationship's Reference-field identity only — this part never depends
    /// on another relationship, so it's always resolvable in one pass. Lookups/Summaries are
    /// resolved separately (see <see cref="ResolveRelationshipLookupsAndSummaries"/>) since those
    /// can depend on another relationship having run first.</summary>
    private static PblRelationship? BuildRelationshipSkeleton(
        string relRef,
        QblResourceNode relNode,
        string childTableRef,
        Dictionary<string, RelationshipFieldCollector> relFieldsPerTable,
        Dictionary<string, Dictionary<string, string>> fieldNameByRefPerTable,
        List<PblIssue> issues)
    {
        var parentTableRef = relNode.PropertyRef("Parent")?["Table"];
        if (parentTableRef is null)
        {
            if (relFieldsPerTable.TryGetValue(childTableRef, out var orphanFields) && orphanFields.References.TryGetValue(relRef, out var orphanReference))
                orphanFields.Reasons[orphanReference.FieldRef] = ("QBL_RELATIONSHIP_MISSING_PARENT", $"Its relationship '{relRef}' has no resolvable parent table");
            issues.Add(Warning("QBL_RELATIONSHIP_MISSING_PARENT", $"A relationship on table '{InferFieldName(childTableRef, null)}' does not point to a parent table that exists in the source file, so it could not be created. Its fields were created as placeholders — please verify the relationship in Quickbase and recreate it manually in PowerBase if needed.", relRef));
            return null;
        }

        if (!relFieldsPerTable.TryGetValue(childTableRef, out var childRelFields) || !childRelFields.References.TryGetValue(relRef, out var referenceInfo))
        {
            issues.Add(Warning("QBL_RELATIONSHIP_MISSING_REFERENCE_FIELD", $"A relationship on table '{InferFieldName(childTableRef, null)}' is missing its reference field in the source file, so it could not be created. Its fields were created as placeholders — please verify the relationship in Quickbase and recreate it manually in PowerBase if needed.", relRef));
            return null;
        }

        var relationship = new PblRelationship
        {
            LogicalRef = relRef,
            ParentTableRef = parentTableRef,
            ChildTableRef = childTableRef,
            ReferenceFieldName = referenceInfo.Name,
            ReferenceFieldLabel = referenceInfo.Label,
            IsReferenceRequired = referenceInfo.IsRequired,
            ReferenceFieldSourceId = referenceInfo.SourceId,
            ReferenceDisplayAsLinkToParent = referenceInfo.LinkToParent,
            ReferenceFlags = referenceInfo.Flags,
        };
        if (referenceInfo.LookupRelRef is not null)
        {
            // The source field is a lookup of another relationship (collected there, with its name and number). This relationship is built
            // on it: PowerBase adds a hidden calculated Reference, named as PowerBase names it (CreateRelationshipCommandHandler).
            relationship.ReferenceLookupName = referenceInfo.Name;
            relationship.ReferenceFieldName = $"{referenceInfo.Name} (reference)";
            relationship.ReferenceFieldLabel = $"{referenceInfo.Label ?? referenceInfo.Name} (reference)";
            relationship.ReferenceFieldSourceId = null;
            relationship.IsReferenceRequired = false;
            relationship.ReferenceDisplayAsLinkToParent = false;
            relationship.ReferenceFlags = null;
        }

        // Enrich Pass A's field-name maps so Pass C (Reports) — and other relationships'
        // chained Lookups/Summaries — can resolve against this relationship's Reference field,
        // which doesn't exist as a standalone PblField.
        fieldNameByRefPerTable[childTableRef][referenceInfo.FieldRef] = referenceInfo.Name;
        childRelFields.Materialized.Add(referenceInfo.FieldRef);

        return relationship;
    }

    /// <summary>Resolves every relationship's Lookups/Summaries as a fixed point: each round
    /// resolves whatever's newly resolvable given the current field-name maps, enriching those
    /// maps as it goes, until a full round makes no further progress. This is what lets a
    /// chained lookup (Lookup A's TargetField is itself Lookup B's field, on a different
    /// relationship) resolve correctly regardless of which relationship happened to be
    /// processed first — a real pattern confirmed present in real QBL exports, not a
    /// hypothetical edge case.</summary>
    /// <summary>Sets each relationship's <see cref="PblRelationship.ProxyFieldName"/> from the source Reference field's
    /// <c>Reference: Proxy</c>. Without it PowerBase would make the relationship's first lookup the proxy, so a different
    /// field than Quickbase's would act as the parent picker on forms.</summary>
    private static void ResolveRelationshipProxies(
        List<PblRelationship> relationships,
        Dictionary<string, RelationshipFieldCollector> relFieldsPerTable,
        Dictionary<string, Dictionary<string, string>> fieldNameByRefPerTable,
        List<PblIssue> issues)
    {
        foreach (var rel in relationships)
        {
            if (!relFieldsPerTable.TryGetValue(rel.ChildTableRef, out var childFields)
                || !childFields.References.TryGetValue(rel.LogicalRef, out var reference)
                || reference.ProxyFieldRef is not { } proxyRef)
                continue;

            if (fieldNameByRefPerTable.TryGetValue(rel.ChildTableRef, out var names) && names.TryGetValue(proxyRef, out var proxyName))
                rel.ProxyFieldName = proxyName;
            else
                issues.Add(Warning("QBL_REFERENCE_PROXY_UNAVAILABLE",
                    $"The proxy field '{InferFieldName(proxyRef, null)}' of reference '{reference.Name}' was not converted; PowerBase uses the relationship's first lookup as its proxy instead.",
                    rel.LogicalRef));
        }
    }

    private static void ResolveRelationshipLookupsAndSummaries(
        List<PblRelationship> relationships,
        Dictionary<string, RelationshipFieldCollector> relFieldsPerTable,
        Dictionary<string, Dictionary<string, string>> fieldNameByRefPerTable,
        Dictionary<string, HashSet<string>> seenFieldNamesByTableRef,
        Dictionary<string, string> tableNameByRef,
        Dictionary<string, Dictionary<string, (string CompositeFieldRef, string SubFieldKey)>> addressSubComponentOwnerByTableRef,
        List<PblIssue> issues)
    {
        var pendingLookups = new List<(PblRelationship Rel, LookupFieldInfo Lookup)>();
        var pendingSummaries = new List<(PblRelationship Rel, SummaryFieldInfo Summary, string ReferenceFieldRef)>();

        foreach (var rel in relationships)
        {
            if (relFieldsPerTable.TryGetValue(rel.ChildTableRef, out var childRelFields) &&
                childRelFields.Lookups.TryGetValue(rel.LogicalRef, out var lookups))
            {
                pendingLookups.AddRange(lookups.Select(l => (rel, l)));
            }

            // The Reference field's own ref is what Summary.ReferenceField points at — recover
            // it from the child table's collected References (already keyed by relationship ref).
            var referenceFieldRef = relFieldsPerTable.TryGetValue(rel.ChildTableRef, out var crf) && crf.References.TryGetValue(rel.LogicalRef, out var refInfo)
                ? refInfo.FieldRef
                : null;

            // Matched by (ChildTableRef, referenceFieldRef) - the same composite key
            // CollectRelationshipField builds from ReferenceField's own !Ref{Table, Field}. Field
            // ref alone isn't enough: different child tables can independently auto-name their
            // Reference field with the same local key, and without the table half two unrelated
            // relationships into the same parent would both match the same Summary field.
            if (referenceFieldRef is not null &&
                relFieldsPerTable.TryGetValue(rel.ParentTableRef, out var parentRelFields) &&
                parentRelFields.SummariesByReferenceFieldRef.TryGetValue(Qualify(rel.ChildTableRef, referenceFieldRef), out var summaries))
            {
                pendingSummaries.AddRange(summaries.Select(s => (rel, s, referenceFieldRef)));
            }
        }

        bool progress = true;
        while (progress && (pendingLookups.Count > 0 || pendingSummaries.Count > 0))
        {
            progress = false;

            for (var i = pendingLookups.Count - 1; i >= 0; i--)
            {
                var (rel, lookup) = pendingLookups[i];
                var parentFieldNames = fieldNameByRefPerTable.GetValueOrDefault(rel.ParentTableRef, []);
                var (lookupTargetFieldRef, lookupTargetSubField) = ResolveAddressTarget(rel.ParentTableRef, lookup.TargetFieldRef, addressSubComponentOwnerByTableRef);
                if (lookupTargetFieldRef is null || !parentFieldNames.TryGetValue(lookupTargetFieldRef, out var sourceFieldName))
                    continue;

                var childSeenNames = seenFieldNamesByTableRef.GetValueOrDefault(rel.ChildTableRef);
                if (childSeenNames is not null)
                {
                    var uniqueLookupName = NumberedName(childSeenNames, lookup.Name);
                    if (!string.Equals(uniqueLookupName, lookup.Name, StringComparison.Ordinal))
                    {
                        issues.Add(Warning("QBL_DUPLICATE_FIELD_NAME", $"Lookup field '{lookup.Name}' is already used on table '{tableNameByRef.GetValueOrDefault(rel.ChildTableRef, rel.ChildTableRef)}'; imported as '{uniqueLookupName}'.", lookup.FieldRef));
                        lookup = lookup with { Label = (lookup.Label ?? lookup.Name) + uniqueLookupName[lookup.Name.Length..], Name = uniqueLookupName };
                    }
                }

                rel.Lookups.Add(new PblLookupField { LogicalRef = lookup.FieldRef, Name = lookup.Name, Label = lookup.Label, DisplayAsLinkToParent = lookup.LinkToParent, Flags = lookup.Flags, SourceFieldName = sourceFieldName, SourceSubField = lookupTargetSubField, SourceId = lookup.SourceId, Description = lookup.Description, UrlDisplay = lookup.UrlDisplay });
                fieldNameByRefPerTable[rel.ChildTableRef][lookup.FieldRef] = lookup.Name;
                if (relFieldsPerTable.TryGetValue(rel.ChildTableRef, out var lookupOwner)) lookupOwner.Materialized.Add(lookup.FieldRef);
                pendingLookups.RemoveAt(i);
                progress = true;
            }

            for (var i = pendingSummaries.Count - 1; i >= 0; i--)
            {
                var (rel, summary, _) = pendingSummaries[i];
                var childFieldNames = fieldNameByRefPerTable.GetValueOrDefault(rel.ChildTableRef, []);
                var (summaryTargetFieldRef, summaryTargetSubField) = ResolveAddressTarget(rel.ChildTableRef, summary.TargetFieldRef, addressSubComponentOwnerByTableRef);

                if (summaryTargetSubField is not null && summary.Function is "Sum" or "Avg")
                {
                    const string subFieldReason = "uses a total/average over an address sub-component, which PowerBase can't aggregate numerically";
                    if (relFieldsPerTable.TryGetValue(rel.ParentTableRef, out var subFieldOwner))
                        subFieldOwner.Reasons[summary.FieldRef] = ("QBL_UNSUPPORTED_SUMMARY_ADDRESS_SUBFIELD", $"Summary field '{summary.Name}' {subFieldReason}");
                    issues.Add(Warning("QBL_UNSUPPORTED_SUMMARY_ADDRESS_SUBFIELD", $"Summary field '{summary.Name}' {subFieldReason}; a placeholder field was created in its place.", summary.FieldRef));
                    pendingSummaries.RemoveAt(i);
                    progress = true;
                    continue;
                }

                string? targetFieldName = null;
                if (summaryTargetFieldRef is not null && !childFieldNames.TryGetValue(summaryTargetFieldRef, out targetFieldName))
                    continue;

                var parentSeenNames = seenFieldNamesByTableRef.GetValueOrDefault(rel.ParentTableRef);
                if (parentSeenNames is not null)
                {
                    var uniqueSummaryName = NumberedName(parentSeenNames, summary.Name);
                    if (!string.Equals(uniqueSummaryName, summary.Name, StringComparison.Ordinal))
                    {
                        issues.Add(Warning("QBL_DUPLICATE_FIELD_NAME", $"Summary field '{summary.Name}' is already used on table '{tableNameByRef.GetValueOrDefault(rel.ParentTableRef, rel.ParentTableRef)}'; imported as '{uniqueSummaryName}'.", summary.FieldRef));
                        summary = summary with { Label = (summary.Label ?? summary.Name) + uniqueSummaryName[summary.Name.Length..], Name = uniqueSummaryName };
                    }
                }

                rel.Summaries.Add(new PblSummaryField { LogicalRef = summary.FieldRef, Name = summary.Name, Label = summary.Label, Function = summary.Function, TargetFieldName = targetFieldName, TargetSubField = summaryTargetSubField, QueryCriteria = summary.Query, SourceId = summary.SourceId, Description = summary.Description, Flags = summary.Flags });
                fieldNameByRefPerTable[rel.ParentTableRef][summary.FieldRef] = summary.Name;
                if (relFieldsPerTable.TryGetValue(rel.ParentTableRef, out var summaryOwner)) summaryOwner.Materialized.Add(summary.FieldRef);
                pendingSummaries.RemoveAt(i);
                progress = true;
            }
        }

        foreach (var (rel, lookup) in pendingLookups)
        {
            var reason = $"Lookup field '{lookup.Name}' references a parent field that does not exist in the source (deleted or a broken reference)";
            if (relFieldsPerTable.TryGetValue(rel.ChildTableRef, out var owner)) owner.Reasons[lookup.FieldRef] = ("QBL_LOOKUP_FIELD_UNRESOLVED", reason);
            issues.Add(Warning("QBL_LOOKUP_FIELD_UNRESOLVED", $"{reason}; a placeholder field was created in its place.", lookup.FieldRef));
        }

        foreach (var (rel, summary, _) in pendingSummaries)
        {
            var reason = $"Summary field '{summary.Name}' references a child field that does not exist in the source (deleted or a broken reference)";
            if (relFieldsPerTable.TryGetValue(rel.ParentTableRef, out var owner)) owner.Reasons[summary.FieldRef] = ("QBL_SUMMARY_FIELD_UNRESOLVED", reason);
            issues.Add(Warning("QBL_SUMMARY_FIELD_UNRESOLVED", $"{reason}; a placeholder field was created in its place.", summary.FieldRef));
        }
    }

    /// <summary>Quickbase lists a table's report links as fields of their own, numbered like any other field. A link that opens a child
    /// through its reference field becomes that relationship's own report link (same label, same number); any other becomes a standalone
    /// report link of the table. Every relationship is marked as having an explicit list of links, so PowerBase generates none of its own.
    /// Runs after lookups and summaries are resolved (a link can target one) and before relationship refs are table-qualified.</summary>
    private static void AttachReportLinks(
        List<PblTable> tables,
        List<PblRelationship> relationships,
        Dictionary<string, QblResourceNode> tableNodeByRef,
        Dictionary<string, RelationshipFieldCollector> relFieldsPerTable,
        Dictionary<string, Dictionary<string, string>> fieldNameByRefPerTable,
        Dictionary<string, HashSet<string>> seenFieldNamesByTableRef,
        List<PblIssue> issues,
        string appRef,
        IReadOnlyDictionary<string, QblResourceNode>? allApps)
    {
        foreach (var rel in relationships)
            rel.ExplicitLinks = true;

        foreach (var table in tables)
        {
            var ownerFields = tableNodeByRef[table.LogicalRef].ChildMap("Fields");
            foreach (var (linkRef, linkNode) in ownerFields.Where(x => x.Value.Type == "QB::Field::ReportLink"))
            {
                var label = NullIfBlank(ResolveScalar(linkNode, "Label"));
                var name = InferFieldName(linkRef, label);
                (name, label) = UniqueReportLinkName(table, relationships, seenFieldNamesByTableRef.GetValueOrDefault(table.LogicalRef), linkRef, name, label, issues);
                foreach (var message in QblUnmappedSettings.ForField(linkNode))
                    issues.Add(Warning("QBL_FIELD_SETTING_NOT_CARRIED", $"Field '{name}': {message}", Qualify(table.LogicalRef, linkRef)));

                var target = NestedRef(linkNode, "FieldRelationship", "Target");
                if (target?["Table"] is not { } targetTableRef || target["Field"] is not { } targetFieldRef
                    || !fieldNameByRefPerTable.TryGetValue(targetTableRef, out var targetNames) || !targetNames.TryGetValue(targetFieldRef, out var targetFieldName))
                {
                    // PowerBase links across apps of one tenant: a target in another app of this file is kept as such, resolved by app name
                    // when the link is created (that app has to be in the tenant by then).
                    if (target?["App"] is { } otherAppRef && otherAppRef != appRef && target["Table"] is { } otherTableRef && target["Field"] is { } otherFieldRef
                        && allApps is not null && allApps.TryGetValue(otherAppRef, out var otherApp)
                        && otherApp.ChildMap("Tables").TryGetValue(otherTableRef, out var otherTableNode)
                        && otherTableNode.ChildMap("Fields").TryGetValue(otherFieldRef, out var otherFieldNode))
                    {
                        var otherSourceRef = NestedRef(linkNode, "FieldRelationship", "Source")?["Field"];
                        var otherOnRecordId = otherSourceRef is null || (ownerFields.TryGetValue(otherSourceRef, out var otherSourceNode) && otherSourceNode.Type == "QB::Field::RecordID");
                        string? otherSourceName = null;
                        if (otherOnRecordId || (fieldNameByRefPerTable.TryGetValue(table.LogicalRef, out var ownFieldNames) && ownFieldNames.TryGetValue(otherSourceRef!, out otherSourceName)))
                        {
                            table.ReportLinks.Add(new PblStandaloneReportLink
                            {
                                LogicalRef = Qualify(table.LogicalRef, linkRef),
                                Name = name,
                                Label = label,
                                LinkText = NullIfBlank(ResolveScalar(linkNode, "LinkText")),
                                SourceId = linkNode.SourceId,
                                Description = NullIfBlank(ResolveScalar(linkNode, "Comments")),
                                Flags = FlagsOf(linkNode),
                                TargetAppName = ResolveScalar(otherApp, "Name"),
                                TargetTableName = ResolveScalar(otherTableNode, "Name"),
                                TargetFieldName = InferFieldName(otherFieldRef, NullIfBlank(ResolveScalar(otherFieldNode, "Label"))),
                                SourceFieldName = otherOnRecordId ? null : otherSourceName,
                            });
                            continue;
                        }
                    }

                    // "Target: Default" names no table at all: the export does not say where the link opens.
                    var targetIsDefault = linkNode.Properties.TryGetValue("FieldRelationship", out var relRaw) && relRaw is Dictionary<string, object?> relMap
                        && relMap.TryGetValue("Target", out var targetRaw) && targetRaw is string targetText && targetText == "Default";
                    if (targetIsDefault)
                    {
                        // PowerBase saves a Report link with no table chosen yet (it is picked in the field settings), so the field keeps its type and its
                        // place on forms and reports instead of becoming a Text field.
                        table.ReportLinks.Add(new PblStandaloneReportLink
                        {
                            LogicalRef = Qualify(table.LogicalRef, linkRef),
                            Name = name,
                            Label = label,
                            LinkText = NullIfBlank(ResolveScalar(linkNode, "LinkText")),
                            SourceId = linkNode.SourceId,
                            Description = NullIfBlank(ResolveScalar(linkNode, "Comments")),
                            Flags = FlagsOf(linkNode),
                            NoTarget = true,
                        });
                        issues.Add(Warning("QBL_REPORT_LINK_TARGET_UNAVAILABLE", $"Report link '{name}' on '{table.Name}' has no stored target: the Quickbase export says only 'Default' and names no table; created as a Report link with no target - choose its table and field in the field settings.", Qualify(table.LogicalRef, linkRef)));
                        continue;
                    }

                    var reason = targetIsDefault
                        ? $"Report link '{name}' on '{table.Name}' has no stored target: the Quickbase export says only 'Default' and names no table"
                        : target?["Field"] is null
                            ? $"Report link '{name}' on '{table.Name}' has no target: the field it opened no longer exists in the source"
                            : $"Report link '{name}' on '{table.Name}' opens a field that was not converted";
                    AddReportLinkPlaceholder(table, relationships, seenFieldNamesByTableRef, fieldNameByRefPerTable, linkRef, linkNode, name, label,
                        "QBL_REPORT_LINK_TARGET_UNAVAILABLE", reason, target, NestedRef(linkNode, "FieldRelationship", "Source"), issues);
                    continue;
                }

                var sourceRef = NestedRef(linkNode, "FieldRelationship", "Source")?["Field"];
                var matchesOnRecordId = sourceRef is null || (ownerFields.TryGetValue(sourceRef, out var sourceNode) && sourceNode.Type == "QB::Field::RecordID");
                var linkText = NullIfBlank(ResolveScalar(linkNode, "LinkText"));
                var description = NullIfBlank(ResolveScalar(linkNode, "Comments"));

                // A link that opens the child through its reference field is the relationship's own report link whatever it matches on in
                // Quickbase (Record ID#, or the table's key field): a PowerBase reference always holds the parent's record id.
                var relationship = relationships.FirstOrDefault(r => r.ReportLink is null && r.ParentTableRef == table.LogicalRef && r.ChildTableRef == targetTableRef
                    && relFieldsPerTable.TryGetValue(r.ChildTableRef, out var childFields)
                    && childFields.References.TryGetValue(r.LogicalRef, out var referenceInfo) && referenceInfo.FieldRef == targetFieldRef);
                if (relationship is not null)
                {
                    relationship.ReportLink = new PblReportLinkField
                    {
                        LogicalRef = Qualify(table.LogicalRef, linkRef),
                        Label = label,
                        LinkText = linkText,
                        SourceId = linkNode.SourceId,
                        Description = description,
                        Flags = FlagsOf(linkNode),
                    };
                    continue;
                }

                string? sourceFieldName = null;
                if (!matchesOnRecordId && (!fieldNameByRefPerTable.TryGetValue(table.LogicalRef, out var ownNames) || !ownNames.TryGetValue(sourceRef!, out sourceFieldName)))
                {
                    AddReportLinkPlaceholder(table, relationships, seenFieldNamesByTableRef, fieldNameByRefPerTable, linkRef, linkNode, name, label,
                        "QBL_REPORT_LINK_SOURCE_UNAVAILABLE", $"Report link '{name}' matches on a field that was not converted", target, NestedRef(linkNode, "FieldRelationship", "Source"), issues);
                    continue;
                }

                table.ReportLinks.Add(new PblStandaloneReportLink
                {
                    LogicalRef = Qualify(table.LogicalRef, linkRef),
                    Name = name,
                    Label = label,
                    LinkText = linkText,
                    SourceId = linkNode.SourceId,
                    Description = description,
                    Flags = FlagsOf(linkNode),
                    TargetTableRef = targetTableRef,
                    TargetFieldName = targetFieldName,
                    SourceFieldName = sourceFieldName,
                });
            }
        }
    }

    /// <summary>Quickbase lets two fields of a table share a label (CFTSS Sessions: lookup 392 and report link 553 are both "Goals And
    /// Objectives"). PowerBase finds fields by name, so a form asking for the lookup would get the report link. A report link whose label
    /// is already taken is numbered, as a clashing lookup or summary is; forms reach a report link through its target, not its name.</summary>
    private static (string Name, string? Label) UniqueReportLinkName(PblTable table, List<PblRelationship> relationships, HashSet<string>? seenNames,
        string linkRef, string name, string? label, List<PblIssue> issues)
    {
        var used = UsedLabels(table, relationships);
        var wantedLabel = (label ?? name).Trim();
        bool Taken(string candidateLabel, string candidateName) =>
            used.Contains(candidateLabel) || (seenNames?.Contains(candidateName) ?? false);

        if (!Taken(wantedLabel, name)) return (name, label);
        var n = 2;
        while (Taken($"{wantedLabel} ({n})", $"{name} ({n})")) n++;
        issues.Add(Warning("QBL_DUPLICATE_FIELD_NAME",
            $"Report link '{wantedLabel}' has the same name as another field on table '{table.Name}'; imported as '{wantedLabel} ({n})'.", Qualify(table.LogicalRef, linkRef)));
        return ($"{name} ({n})", $"{wantedLabel} ({n})");
    }

    /// <summary>Every label a table already uses (its fields, relationship fields, report links and the seeded system fields).</summary>
    private static HashSet<string> UsedLabels(PblTable table, List<PblRelationship> relationships)
    {
        var used = new HashSet<string>(AppSeeder.SystemFieldLabels, StringComparer.OrdinalIgnoreCase);
        foreach (var f in table.Fields) used.Add((f.Label ?? f.Name).Trim());
        foreach (var l in table.ReportLinks) used.Add((l.Label ?? l.Name).Trim());
        foreach (var rel in relationships)
        {
            if (rel.ChildTableRef == table.LogicalRef)
            {
                used.Add((rel.ReferenceFieldLabel ?? rel.ReferenceFieldName).Trim());
                foreach (var lookup in rel.Lookups) used.Add((lookup.Label ?? lookup.Name).Trim());
            }
            if (rel.ParentTableRef == table.LogicalRef)
            {
                foreach (var summary in rel.Summaries) used.Add((summary.Label ?? summary.Name).Trim());
                if (rel.ReportLink?.Label is { } linkLabel) used.Add(linkLabel.Trim());
            }
        }
        return used;
    }

    /// <summary>Adds a stand-in field to the table under a name and label no other field of the table uses (a repeat is numbered, as for
    /// any other field), and returns it.</summary>
    private static PblField AddPlaceholderField(PblTable table, List<PblRelationship> relationships, HashSet<string> seenNames, PblField field)
    {
        var wantedName = field.Name;
        field.Name = NumberedName(seenNames, wantedName);
        var wantedLabel = (field.Label ?? wantedName).Trim();
        if (!string.Equals(field.Name, wantedName, StringComparison.Ordinal))
            wantedLabel += field.Name[wantedName.Length..];

        var used = UsedLabels(table, relationships);
        var label = wantedLabel;
        for (var n = 2; !used.Add(label); n++)
            label = $"{wantedLabel} ({n})";
        field.Label = label;

        table.Fields.Add(field);
        return field;
    }

    private static void AddReportLinkPlaceholder(
        PblTable table, List<PblRelationship> relationships, Dictionary<string, HashSet<string>> seenFieldNamesByTableRef,
        Dictionary<string, Dictionary<string, string>> fieldNameByRefPerTable, string linkRef, QblResourceNode linkNode, string name, string? label,
        string code, string reason, QblRef? target, QblRef? source, List<PblIssue> issues)
    {
        var definition = $"Report link; opens field '{target?["Field"] ?? "(none)"}' of table '{target?["Table"] ?? "(none)"}'"
            + (source?["Field"] is { } sourceField ? $", matching on field '{sourceField}'" : "")
            + (NullIfBlank(ResolveScalar(linkNode, "LinkText")) is { } linkText ? $"; link text '{linkText}'" : "");
        var field = BuildPlaceholder(table.LogicalRef, linkRef, name, label, linkNode.SourceId, QblPlaceholders.TEXT, linkNode.Type, code, reason, definition,
            QblPlaceholders.SnapshotJson(linkNode), NullIfBlank(ResolveScalar(linkNode, "Comments")), NullIfBlank(ResolveScalar(linkNode, "HelpText")), null);
        AddPlaceholderField(table, relationships, seenFieldNamesByTableRef[table.LogicalRef], field);
        fieldNameByRefPerTable[table.LogicalRef][linkRef] = field.Name;
        issues.Add(Warning(code, $"{reason}; a placeholder Text field was created in its place.", field.LogicalRef));
    }

    /// <summary>For every Reference/Lookup/Summary field that never became part of a relationship (broken or cross-app relationship, a
    /// target that no longer exists, a function PowerBase lacks…): a plain field with the same name, label and number, typed after the
    /// source's result type where that is certain. The name is registered so forms, reports and rules that point at it resolve.</summary>
    private static void EmitRelationshipPlaceholders(
        List<PblTable> tables, List<PblRelationship> relationships, Dictionary<string, RelationshipFieldCollector> relFieldsPerTable,
        Dictionary<string, Dictionary<string, string>> fieldNameByRefPerTable, Dictionary<string, HashSet<string>> seenFieldNamesByTableRef,
        List<PblIssue> issues)
    {
        foreach (var table in tables)
        {
            if (!relFieldsPerTable.TryGetValue(table.LogicalRef, out var collector)) continue;

            foreach (var record in collector.Registered.Where(r => !collector.Materialized.Contains(r.FieldRef)).ToList())
            {
                var known = collector.Reasons.TryGetValue(record.FieldRef, out var r);
                var code = known ? r.Code : "QBL_RELATIONSHIP_FIELD_NOT_CREATED";
                var reason = known ? r.Reason : $"{record.Kind} field '{record.Name}' could not be created because its relationship was not created";

                var field = BuildPlaceholder(table.LogicalRef, record.FieldRef, record.Name, record.Label, record.SourceId, record.PlaceholderType, record.QblType,
                    code, reason, record.Definition, record.MetadataJson, record.Description, record.HelpText, null);
                AddPlaceholderField(table, relationships, seenFieldNamesByTableRef[table.LogicalRef], field);
                fieldNameByRefPerTable[table.LogicalRef][record.FieldRef] = field.Name;

                // The sites that already warned said so; anything else gets its own warning so no field is placed silently.
                if (!known)
                    issues.Add(Warning(code, $"{reason}; a placeholder {record.PlaceholderType} field was created in its place.", field.LogicalRef));
            }
        }
    }

    /// <summary>A Quickbase table's "Default report": its default columns are the fields flagged "add to all new reports" (in the file's field
    /// order); <c>DefaultReportSettings</c> adds the default dynamic filters, quick search and sort. They go to the table's Default Report
    /// Settings record, so the "Default report" page shows the same as Quickbase instead of every field. Runs after relationship fields and
    /// report links have their names.</summary>
    private static void ApplyTableDefaultReportSettings(
        List<PblTable> tables,
        List<PblRelationship> relationships,
        Dictionary<string, QblResourceNode> tableNodeByRef,
        Dictionary<string, Dictionary<string, string>> fieldNameByRefPerTable,
        List<PblIssue> issues)
    {
        foreach (var table in tables)
        {
            var node = tableNodeByRef[table.LogicalRef];
            var names = fieldNameByRefPerTable[table.LogicalRef];
            var settings = new PblDefaultReportSettings();

            // Report links are not fields of the table's own list; they keep their source label.
            var linkLabels = new Dictionary<string, string>(StringComparer.Ordinal);
            foreach (var rel in relationships.Where(r => r.ParentTableRef == table.LogicalRef && r.ReportLink?.Label is not null))
                linkLabels[rel.ReportLink!.LogicalRef] = rel.ReportLink.Label!;
            foreach (var link in table.ReportLinks)
                linkLabels[link.LogicalRef] = link.Label ?? link.Name;

            var columns = new List<string>();
            foreach (var (fieldRef, fieldNode) in node.ChildMap("Fields"))
            {
                if (!fieldNode.PropertyBool("AddToAllNewReports") || QblFieldTypeMap.AddressSubComponentTypes.Contains(fieldNode.Type))
                    continue;
                if (names.TryGetValue(fieldRef, out var columnName))
                    columns.Add(columnName);
                else if (linkLabels.TryGetValue(Qualify(table.LogicalRef, fieldRef), out var linkLabel))
                    columns.Add(linkLabel);
                else
                    issues.Add(Warning("QBL_DEFAULT_COLUMN_UNAVAILABLE", $"Default column '{InferFieldName(fieldRef, NullIfBlank(ResolveScalar(fieldNode, "Label")))}' of table '{table.Name}' was not converted; left out of the default columns.", fieldRef));
            }
            if (columns.Count > 0)
                settings.ColumnFieldNames = columns;

            if (node.Properties.TryGetValue("DefaultReportSettings", out var rawSettings) && rawSettings is IReadOnlyDictionary<string, object?> defaults)
            {
                if (defaults.TryGetValue("DefaultFilters", out var rawFilters) && rawFilters is IReadOnlyDictionary<string, object?> filters)
                {
                    // A scalar in a nested block can arrive as a bool or as its text.
                    if (filters.TryGetValue("AllowQuickSearch", out var quickSearch) && bool.TryParse(quickSearch?.ToString(), out var quick))
                        settings.AllowQuickSearch = quick;

                    if (filters.TryGetValue("DynamicFields", out var dynamic))
                    {
                        if (dynamic is IEnumerable<object?> list && dynamic is not string)
                        {
                            var requested = 0;
                            foreach (var item in list)
                            {
                                requested++;
                                if ((item as QblRef)?["Field"] is { } dynamicRef && names.TryGetValue(dynamicRef, out var dynamicName))
                                    settings.DynamicFilterFieldNames.Add(dynamicName);
                                else
                                    issues.Add(Warning("QBL_DEFAULT_DYNAMIC_FILTER_UNAVAILABLE", $"A default dynamic filter of table '{table.Name}' points at a field that was not converted; left out.", table.LogicalRef));
                            }
                            // An empty list is Quickbase's "no dynamic filters"; a list whose fields all failed keeps PowerBase's default instead.
                            if (settings.DynamicFilterFieldNames.Count > 0) settings.DynamicFilterType = "Custom";
                            else if (requested == 0) settings.DynamicFilterType = "None";
                        }
                        else if (string.Equals(dynamic?.ToString(), "None", StringComparison.OrdinalIgnoreCase))
                        {
                            settings.DynamicFilterType = "None";
                        }
                        else if (string.Equals(dynamic?.ToString(), "Default", StringComparison.OrdinalIgnoreCase))
                        {
                            // Quickbase's "set automatically", the same as PowerBase's "Default".
                            settings.DynamicFilterType = "Default";
                        }
                    }
                }

                // A sort on a field that no longer exists is a broken reference in the file: nothing to sort by.
                if (defaults.TryGetValue("DefaultSortOrder", out var rawSort) && rawSort is IReadOnlyDictionary<string, object?> sort
                    && (sort.GetValueOrDefault("TargetField") as QblRef)?["Field"] is { } sortRef && names.TryGetValue(sortRef, out var sortName))
                {
                    settings.SortFieldName = sortName;
                    settings.SortDescending = string.Equals(sort.GetValueOrDefault("SortOrder")?.ToString(), "Descending", StringComparison.OrdinalIgnoreCase);
                }
            }

            if (settings.ColumnFieldNames is not null || settings.DynamicFilterType is not null || settings.AllowQuickSearch is not null || settings.SortFieldName is not null)
                table.DefaultReportSettings = settings;
        }
    }

    /// <summary><paramref name="name"/>, or "name (2)", "name (3)"… when it is already in <paramref name="seen"/>; the returned name is added to the set.</summary>
    private static string NumberedName(HashSet<string> seen, string name)
    {
        var candidate = name;
        for (var n = 2; !seen.Add(candidate); n++)
            candidate = $"{name} ({n})";
        return candidate;
    }

    /// <summary>A boolean inside a nested property block (e.g. <c>Reference.DisplayAsLinkToParent</c>); false when absent.</summary>
    private static string? NestedString(QblResourceNode node, string propertyName, string innerName) =>
        node.Properties.TryGetValue(propertyName, out var raw) && raw is IDictionary<string, object?> nested && nested.TryGetValue(innerName, out var v)
            ? NullIfBlank(v?.ToString()) : null;

    private static bool NestedBool(QblResourceNode node, string propertyName, string innerName) =>
        node.Properties.TryGetValue(propertyName, out var raw) && raw is IDictionary<string, object?> nested
        && nested.TryGetValue(innerName, out var v) && (v is true || (v is string s && bool.TryParse(s, out var b) && b));

    /// <summary>The searchable / allowed-in-reports / unique choices a relationship field (reference, lookup, summary) carries, kept only when they
    /// differ from PowerBase's defaults (searchable and reportable on, unique off); null when the source left all of them at the default.</summary>
    private static PblFieldFlags? FlagsOf(QblResourceNode node)
    {
        static bool? Read(QblResourceNode n, string key) =>
            n.Properties.TryGetValue(key, out var v) ? (v is bool b ? b : v is string s && bool.TryParse(s, out var parsed) ? parsed : null) : null;
        var flags = new PblFieldFlags
        {
            IsSearchable = Read(node, "IsSearchable") == false ? false : null,
            IsReportable = Read(node, "AllowedInReports") == false ? false : null,
            IsUnique = Read(node, "IsUnique") == true ? true : null,
        };
        return flags.IsSearchable is null && flags.IsReportable is null && flags.IsUnique is null ? null : flags;
    }

    private static QblRef? NestedRef(QblResourceNode node, string propertyName, string refPropertyName)
    {
        if (node.Properties.TryGetValue(propertyName, out var raw) && raw is Dictionary<string, object?> nested)
            return nested.TryGetValue(refPropertyName, out var refVal) ? refVal as QblRef : null;
        return null;
    }

    /// <summary>A Reference field's own <c>Reference: Lookup</c> (relationship and target field), or nulls when it has none.</summary>
    private static (string? RelationshipRef, string? TargetFieldRef) ReferenceLookupOf(QblResourceNode node)
    {
        if (node.Properties.TryGetValue("Reference", out var raw) && raw is Dictionary<string, object?> reference
            && reference.TryGetValue("Lookup", out var lookupRaw) && lookupRaw is Dictionary<string, object?> lookup
            && (lookup.GetValueOrDefault("Relationship") as QblRef)?["Relationship"] is { } relRef)
            return (relRef, (lookup.GetValueOrDefault("TargetField") as QblRef)?["Field"]);
        return (null, null);
    }

    // ── Fields ──────────────────────────────────────────────────────────────

    private static readonly Regex FieldReference = new(@"\[(?<name>[^\[\]]+)\]", RegexOptions.Compiled);
    private static readonly Regex VarStatement = new(@"(^|[;\n])\s*var\s", RegexOptions.Compiled | RegexOptions.IgnoreCase);

    /// <summary>
    /// Quickbase keeps a percent as a fraction (0.83 shows as 83%); PowerBase keeps it as a whole number (83 shows as 83%), for stored
    /// Percent fields and for a Numeric formula shown as Percent alike. So a Quickbase percent formula becomes a Numeric formula shown
    /// as Percent whose expression is multiplied by 100 (CFTSS Clients › FSD Utilization: Billed/FSD).
    /// <para>Left as a plain Numeric formula, with a warning, when the ×100 would not give Quickbase's number: the formula reads another
    /// percent field (that value is already ×100 in PowerBase), or it is written with <c>var</c> statements (the last line is the
    /// result, so wrapping the whole text would not parse).</para>
    /// </summary>
    private static void ScalePercentFormulas(PblTable table, QblResourceNode tableNode, List<PblIssue> issues)
    {
        var percentFields = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (_, node) in tableNode.ChildMap("Fields"))
        {
            if (node.Type is not ("QB::Field::Percent" or "QB::Field::Percent::Formula")) continue;
            if (NullIfBlank(ResolveScalar(node, "Label"))?.Trim() is { } percentLabel) percentFields.Add(percentLabel);
            if (node.SourceId is { } percentId) { percentFields.Add($"_fid_{percentId}"); percentFields.Add(percentId.ToString()); }
        }

        foreach (var field in table.Fields.Where(f => f.SourceType == "QB::Field::Percent::Formula" && f.FormulaExpression is not null))
        {
            var expression = field.FormulaExpression!;
            if (field.OriginalFormula is null || HasNoResultLine(field.OriginalFormula))
                continue; // a blank result stays blank

            var readsPercent = FieldReference.Matches(StripStringLiterals(expression))
                .Any(m => percentFields.Contains(m.Groups["name"].Value.Trim()) && !string.Equals(m.Groups["name"].Value.Trim(), field.Label ?? field.Name, StringComparison.OrdinalIgnoreCase));
            if (readsPercent || VarStatement.IsMatch(StripStringLiterals(expression)))
            {
                issues.Add(Warning("QBL_PERCENT_FORMULA_NOT_SCALED",
                    $"Percent formula '{field.Name}' on table '{table.Name}' {(readsPercent ? "reads another percent field" : "uses var statements")}; imported as a Numeric formula " +
                    "showing Quickbase's fraction (0.83, not 83%). Multiply the result by 100 and set Display as Percent by hand.", field.LogicalRef));
                continue;
            }

            // The new line before ")" ends a trailing // comment.
            field.FormulaExpression = $"(\n{expression}\n) * 100";
            var settings = string.IsNullOrWhiteSpace(field.Settings)
                ? new System.Text.Json.Nodes.JsonObject()
                : System.Text.Json.Nodes.JsonNode.Parse(field.Settings)!.AsObject();
            settings["displayAs"] = "Percent";
            field.Settings = settings.ToJsonString();
        }
    }

    /// <summary>The formula with its "…" string literals blanked, so a bracket or "var" inside text is not read as code.</summary>
    private static string StripStringLiterals(string formula) => Regex.Replace(formula, "\"(?:[^\"\\\\]|\\\\.)*\"", "\"\"");

    private static PblField? ConvertField(string tableRef, string fieldRef, QblResourceNode fieldNode, List<PblIssue> issues)
    {
        var type = fieldNode.Type;

        // Informational skips — expected, not a gap. System fields and address sub-components
        // are already covered by PowerBase's own auto-seeding / the composite Address field.
        if (QblFieldTypeMap.SystemFieldTypes.Contains(type) || QblFieldTypeMap.AddressSubComponentTypes.Contains(type))
            return null;

        // Relationship-family fields are folded into their owning PblRelationship (see
        // CollectRelationshipField/ConvertRelationship above), never created as a standalone
        // field here.
        if (QblFieldTypeMap.RelationshipFieldTypes.Contains(type))
            return null;

        var label = ResolveScalar(fieldNode, "Label");
        var name = InferFieldName(fieldRef, label);

        if (QblFieldTypeMap.TryMapScalar(type, out var scalarTypeCode))
        {
            var mapped = QblFieldMapper.Map(fieldNode, scalarTypeCode);
            foreach (var note in mapped.Notes)
                issues.Add(Warning("QBL_FIELD_SETTING_NOT_CARRIED", $"Field '{name}': {note}", fieldRef));
            foreach (var message in QblUnmappedSettings.ForField(fieldNode))
                issues.Add(Warning("QBL_FIELD_SETTING_NOT_CARRIED", $"Field '{name}': {message}", Qualify(tableRef, fieldRef)));

            return new PblField
            {
                LogicalRef = Qualify(tableRef, fieldRef),
                Name = name,
                Label = NullIfBlank(label),
                TypeCode = scalarTypeCode,
                SourceType = type,
                SourceId = fieldNode.SourceId,
                IsRequired = mapped.IsRequired,
                Settings = mapped.SettingsJson,
                DefaultValue = mapped.DefaultValue,
                Description = mapped.Description,
                HelpText = mapped.HelpText,
                IsUnique = mapped.IsUnique,
                IsAuditable = mapped.IsAuditable,
                IsSearchable = mapped.IsSearchable,
                IsReportable = mapped.IsReportable,
                ChoiceSourceFieldRef = mapped.ChoiceSourceFieldRef is null
                    ? null
                    : Qualify(mapped.ChoiceSourceTableRef ?? tableRef, mapped.ChoiceSourceFieldRef),
            };
        }

        if (QblFieldTypeMap.TryMapFormulaResultType(type, out var resultType))
        {
            var formula = ResolveScalar(fieldNode, "Formula");
            var originalFormula = NullIfBlank(formula);
            if (string.IsNullOrWhiteSpace(formula) || HasNoResultLine(formula))
            {
                // PowerBase will not save a blank expression; a typed constant that evaluates to blank gives the same result as
                // Quickbase's empty formula, and keeps the field (and everything that points at it).
                var blank = BlankFormulaFor(resultType);
                // An all-comment (or var-only) formula keeps its text, with the blank result as its last line, so it reads as in Quickbase.
                formula = blank is null ? null : string.IsNullOrWhiteSpace(formula) ? blank : WithBlankResult(formula, blank);
                if (formula is null)
                {
                    // No blank constant exists for this result type: the field is kept as a plain field of the same type.
                    return PlaceholderFromNode(tableRef, fieldRef, fieldNode, name, label, QblPlaceholders.TypeForFormula(type), type,
                        "QBL_EMPTY_FORMULA", $"Formula field '{name}' has no expression in the source", originalFormula, issues);
                }
                issues.Add(Warning("QBL_EMPTY_FORMULA", $"Formula field '{name}' has no expression in the source; imported with a blank result ({blank}){(originalFormula is null ? "" : "; its comments are kept")}.", fieldRef));
            }

            // The source type, not only the compiled result, picks Formula_Url / _Email / _Phone / _RichText.
            var variant = type switch
            {
                "QB::Field::URL::Formula" => "Url",
                "QB::Field::Email::Formula" => "Email",
                "QB::Field::PhoneNumber::Formula" => "Phone",
                "QB::Field::RichText::Formula" => "RichText",
                _ => null,
            };
            var mapperVariant = variant ?? resultType switch { "TextList" => "MultiSelect", _ => resultType };
            var mappedFormula = QblFieldMapper.Map(fieldNode, "Formula_" + mapperVariant);
            foreach (var note in mappedFormula.Notes)
                issues.Add(Warning("QBL_FIELD_SETTING_NOT_CARRIED", $"Field '{name}': {note}", fieldRef));
            foreach (var message in QblUnmappedSettings.ForField(fieldNode))
                issues.Add(Warning("QBL_FIELD_SETTING_NOT_CARRIED", $"Field '{name}': {message}", Qualify(tableRef, fieldRef)));

            return new PblField
            {
                LogicalRef = Qualify(tableRef, fieldRef),
                Name = name,
                Label = NullIfBlank(label),
                TypeCode = "Formula",
                ResultType = resultType,
                FormulaExpression = formula,
                FormulaVariant = variant,
                SourceType = type,
                OriginalFormula = originalFormula,
                SourceId = fieldNode.SourceId,
                Settings = mappedFormula.SettingsJson,
                Description = mappedFormula.Description,
                HelpText = mappedFormula.HelpText,
                // Quickbase lets a formula be Unique; PowerBase enforces it on the formula's stored column. Applied after the
                // fields exist (PblSettingsApplier.MakeUniqueAsync), like a stored field's Unique.
                IsUnique = mappedFormula.IsUnique,
                IsAuditable = mappedFormula.IsAuditable,
                IsSearchable = mappedFormula.IsSearchable,
                IsReportable = mappedFormula.IsReportable,
            };
        }

        // Everything below has no PowerBase field of its own: a plain field keeps its place (same name, label and number), and the
        // import note keeps everything the source said about it.
        if (QblFieldTypeMap.Unsupported.Contains(type))
        {
            var explanation = ResolveScalar(fieldNode, "Explanation");
            return PlaceholderFromNode(tableRef, fieldRef, fieldNode, name, label, QblPlaceholders.TEXT, type, "QBL_UNSUPPORTED_FIELD_TYPE",
                string.IsNullOrWhiteSpace(explanation) ? $"QBL field type '{type}' has no PowerBase equivalent" : explanation.TrimEnd('.', ' '),
                NullIfBlank(ResolveScalar(fieldNode, "Formula")), issues);
        }

        if (QblFieldTypeMap.UnsupportedFormulaTypes.Contains(type))
        {
            return PlaceholderFromNode(tableRef, fieldRef, fieldNode, name, label, QblPlaceholders.TEXT, type, "QBL_UNSUPPORTED_FORMULA_RESULT_TYPE",
                $"Formula field '{name}' has no PowerBase formula result type equivalent for '{type}'",
                NullIfBlank(ResolveScalar(fieldNode, "Formula")), issues);
        }

        return PlaceholderFromNode(tableRef, fieldRef, fieldNode, name, label, QblPlaceholders.TEXT, type, "QBL_UNKNOWN_FIELD_TYPE",
            $"QBL field type '{type}' is not recognized by this import phase", NullIfBlank(ResolveScalar(fieldNode, "Formula")), issues);
    }

    private const int FIELD_DESCRIPTION_MAX = 500;

    /// <summary>A stand-in field for a source field node PowerBase cannot create as itself. Same name, label and number as the source;
    /// the plain type chosen to hold its place; never required (there is no data to satisfy it). The source description is kept
    /// (cut to what a field description holds — the full text travels with the placeholder), and so is everything else the source
    /// said, in <see cref="PblPlaceholderInfo"/>.</summary>
    private static PblField PlaceholderFromNode(
        string tableRef, string fieldRef, QblResourceNode node, string name, string? label, string typeCode, string qblType,
        string code, string reason, string? originalDefinition, List<PblIssue> issues)
    {
        var mapped = QblFieldTypeMap.ScalarTypes.Values.Contains(typeCode) ? QblFieldMapper.Map(node, typeCode) : null;
        var field = BuildPlaceholder(tableRef, fieldRef, name, label, node.SourceId, typeCode, qblType, code, reason, originalDefinition,
            QblPlaceholders.SnapshotJson(node), NullIfBlank(ResolveScalar(node, "Comments")), NullIfBlank(ResolveScalar(node, "HelpText")), mapped?.SettingsJson);
        issues.Add(Warning(code, $"{reason}; a placeholder {typeCode} field was created in its place.", fieldRef));
        return field;
    }

    private static PblField BuildPlaceholder(
        string tableRef, string fieldRef, string name, string? label, int? sourceId, string typeCode, string qblType, string code, string reason,
        string? originalDefinition, string metadataJson, string? description, string? helpText, string? settingsJson)
    {
        var trimmedDescription = description is { Length: > FIELD_DESCRIPTION_MAX } ? description[..(FIELD_DESCRIPTION_MAX - 1)] + "…" : description;
        return new PblField
        {
            LogicalRef = Qualify(tableRef, fieldRef),
            Name = name,
            Label = NullIfBlank(label),
            TypeCode = typeCode,
            SourceId = sourceId,
            SourceType = qblType,
            Description = trimmedDescription,
            HelpText = helpText,
            Settings = settingsJson,
            Placeholder = new PblPlaceholderInfo
            {
                Code = code,
                Reason = reason,
                OriginalDefinition = originalDefinition,
                OriginalMetadataJson = metadataJson,
                FullDescription = description is { Length: > FIELD_DESCRIPTION_MAX } ? description : null,
            },
        };
    }

    // ── Reports (Pass C) ─────────────────────────────────────────────────────

    private static PblReport? ConvertReport(
        string tableRef,
        string reportRef,
        QblResourceNode reportNode,
        Dictionary<string, string> fieldNameByRef,
        Dictionary<int, string> fieldNameBySourceId,
        IReadOnlyDictionary<string, QblResourceNode> tableReportsAndCharts,
        List<PblIssue> issues,
        IReadOnlyDictionary<string, object?>? tableDefaultColorCoding = null)
    {
        var reportType = reportNode.Type switch
        {
            "QB::Report::Table" => "Table",
            "QB::Report::Summary" => "Summary",
            // GridEdit is no longer a distinct PowerBase report type (it's now a session-only
            // client-side view toggle on Table reports) — a QuickBase grid-edit report imports
            // as a plain Table report.
            "QB::Report::GridEdit" => "Table",
            "QB::Chart::Pie" or "QB::Chart::StackedBar" or "QB::Chart::Bar" or "QB::Chart::Gauge" or "QB::Chart::LineBar" => "Chart",
            _ => null,
        };

        if (reportType is null)
        {
            // QB::ReportGroup (organizational only) and Calendar/Timeline/Kanban/Map/Chart
            // report types all land here — no PowerBase report type equivalent.
            if (reportNode.Type != "QB::ReportGroup")
            {
                issues.Add(Warning(
                    "QBL_UNSUPPORTED_REPORT_TYPE",
                    $"Report type '{reportNode.Type}' has no PowerBase equivalent.",
                    reportRef));
            }
            return null;
        }

        var name = ResolveScalar(reportNode, "Name") ?? reportRef;
        var report = new PblReport { LogicalRef = Qualify(tableRef, reportRef), Name = name, ReportType = reportType };

        // A Summary / Chart report can group, summarize or define a variable on one of its own report formulas.
        string? ReportFormulaName(string formulaRef) => RegisterReportFormula(
            formulaRef, report.ReportFormulas, reportNode, tableReportsAndCharts, name, "summary or chart value", "QBL_REPORT_FORMULA_NOT_CARRIED", reportRef, issues);

        if (reportType == "Chart")
        {
            if (!ApplyChartReport(report, reportNode, fieldNameByRef, issues, reportRef, ReportFormulaName, fieldNameBySourceId))
                return null;
        }
        else if (reportType == "Summary")
            ApplySummaryReport(report, reportNode, fieldNameByRef, issues, reportRef, ReportFormulaName);

        // Summary / Chart: the report a click on a value drills down to (Quickbase "DrilldownReport"), a report of the same table.
        if (reportType is "Summary" or "Chart"
            && reportNode.Properties.TryGetValue("DrilldownReport", out var drillRaw) && drillRaw is QblRef drill
            && (drill["Report"] ?? drill["Chart"]) is { } drillReportRef)
            report.DrilldownReportRef = Qualify(tableRef, drillReportRef);
        else
        {
            report.Columns.AddRange(ResolveReportColumns(reportNode, fieldNameByRef, reportRef, name, tableReportsAndCharts, report.ReportFormulas, issues));
            // Quickbase's "Default columns" radio: the report shows the table's default columns, it does not list its own.
            report.ColumnsMode = UsesTableDefaultColumns(reportNode) ? "Default" : "Custom";
        }

        var sortKey = reportNode.Properties.ContainsKey("SortAndGroup") ? "SortAndGroup" : "Sort";
        if (reportNode.Properties.TryGetValue(sortKey, out var sortRaw) && sortRaw is List<object?> sortList)
        {
            foreach (var item in sortList)
            {
                if (item is not Dictionary<string, object?> sortItem)
                    continue;

                var sortRef = sortItem.TryGetValue("Field", out var f) ? f as QblRef : null;
                var fieldRefValue = sortRef?["Field"];
                string? fieldName = null;
                if (fieldRefValue is null && sortRef is not null && sortRef.Scopes.TryGetValue("ReportFormula", out var sortFormulaRef))
                {
                    // Sorting or grouping by a report formula: it goes by the formula's name, like a column does.
                    fieldName = reportType == "Table"
                        ? RegisterReportFormula(sortFormulaRef, report.ReportFormulas, reportNode, tableReportsAndCharts, name, "sort or grouping", "QBL_REPORT_FORMULA_SORT_NOT_CARRIED", reportRef, issues)
                        : null;
                    if (reportType != "Table")
                        issues.Add(Warning("QBL_REPORT_FORMULA_SORT_NOT_CARRIED", $"Report '{name}' sorts or groups by a report-level formula, which is only carried on table reports; that sort level was left out.", reportRef));
                    if (fieldName is null)
                        continue;
                }
                else if (fieldRefValue is null || !fieldNameByRef.TryGetValue(fieldRefValue, out fieldName))
                    continue;

                var descending = string.Equals(sortItem.TryGetValue("SortOrder", out var so) ? so?.ToString() : null, "Descending", StringComparison.OrdinalIgnoreCase);
                // "Unknown"/"None" = sort only; Value/Month/… = also group, combining values that way.
                var groupBy = sortItem.TryGetValue("GroupBy", out var gb) ? gb?.ToString() : null;
                var isGroup = !string.IsNullOrWhiteSpace(groupBy) && !string.Equals(groupBy, "Unknown", StringComparison.OrdinalIgnoreCase) && !string.Equals(groupBy, "None", StringComparison.OrdinalIgnoreCase);
                report.SortFields.Add(new PblSortSpec { FieldName = fieldName, Desc = descending, IsGroup = isGroup, GroupMode = isGroup ? GroupMode(groupBy) : null });
            }
        }

        ApplyReportOptions(report, reportNode, fieldNameByRef, fieldNameBySourceId, tableReportsAndCharts, issues, reportRef);
        if (reportType == "Table")
            report.RowColor = ReadRowColor(reportNode, tableDefaultColorCoding);
        foreach (var message in QblUnmappedSettings.ForReport(reportNode))
            issues.Add(Warning("QBL_REPORT_SETTING_NOT_CARRIED", $"Report '{name}': {message}", report.LogicalRef));
        return report;
    }

    /// <summary>The table's default colour coding (<c>DefaultReportSettings.DefaultColorCoding</c>), which a report on "ColorBy: Default" uses.</summary>
    private static IReadOnlyDictionary<string, object?>? TableDefaultColorCoding(QblResourceNode tableNode) =>
        tableNode.Properties.TryGetValue("DefaultReportSettings", out var raw) && raw is IReadOnlyDictionary<string, object?> defaults
            ? defaults.GetValueOrDefault("DefaultColorCoding") as IReadOnlyDictionary<string, object?>
            : null;

    /// <summary>A table report's row colours (Quickbase <c>ColorCoding</c>): "RowValue" and "Formula" both colour a row by the colour a formula
    /// returns; "Default" takes the table's default colour coding; "None" colours nothing.</summary>
    private static PblRowColor? ReadRowColor(QblResourceNode reportNode, IReadOnlyDictionary<string, object?>? tableDefault)
    {
        var coding = reportNode.Properties.TryGetValue("ColorCoding", out var raw) ? raw as IReadOnlyDictionary<string, object?> : null;
        if (coding is null) return null;
        if (string.Equals(coding.GetValueOrDefault("ColorBy")?.ToString(), "Default", StringComparison.OrdinalIgnoreCase))
            coding = tableDefault;
        var by = coding?.GetValueOrDefault("ColorBy")?.ToString();
        if (!string.Equals(by, "RowValue", StringComparison.OrdinalIgnoreCase) && !string.Equals(by, "Formula", StringComparison.OrdinalIgnoreCase))
            return null;
        var expression = NullIfBlank(coding!.GetValueOrDefault("ColorFormula")?.ToString())?.Trim();
        if (expression is null) return null;

        var rowColor = new PblRowColor { Expression = expression };
        if (ParseChoiceColorCase(expression) is { } choice)
        {
            rowColor.ChoiceFieldName = choice.FieldName;
            rowColor.ChoiceColors = choice.Colors;
        }
        return rowColor;
    }

    private static readonly System.Text.RegularExpressions.Regex ChoiceCaseHead = new(
        @"^Case\(\s*\[(?<field>[^\]]+)\]\s*,(?<rest>.*)\)$",
        System.Text.RegularExpressions.RegexOptions.Singleline | System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    private static readonly System.Text.RegularExpressions.Regex HexColor = new("^#[0-9a-fA-F]{6}$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary><c>Case([Field], "Value", "#rrggbb", …)</c> with only text values and #rrggbb colours (no default colour) — a colour per
    /// choice; anything else (a ToText(), a checkbox, a colour name, a default) is null and stays a formula.</summary>
    internal static (string FieldName, Dictionary<string, string> Colors)? ParseChoiceColorCase(string expression)
    {
        var match = ChoiceCaseHead.Match(expression.Trim());
        if (!match.Success) return null;

        var args = new List<string>();
        var rest = match.Groups["rest"].Value;
        var i = 0;
        while (true)
        {
            while (i < rest.Length && char.IsWhiteSpace(rest[i])) i++;
            if (i >= rest.Length || rest[i] != '"') return null;
            var end = rest.IndexOf('"', i + 1);
            if (end < 0) return null;
            args.Add(rest[(i + 1)..end]);
            i = end + 1;
            while (i < rest.Length && char.IsWhiteSpace(rest[i])) i++;
            if (i >= rest.Length) break;
            if (rest[i] != ',') return null;
            i++;
        }
        if (args.Count == 0 || args.Count % 2 != 0) return null;

        var colors = new Dictionary<string, string>(StringComparer.Ordinal);
        for (var k = 0; k < args.Count; k += 2)
        {
            if (!HexColor.IsMatch(args[k + 1])) return null;
            colors.TryAdd(args[k], args[k + 1].ToLowerInvariant());
        }
        return (match.Groups["field"].Value.Trim(), colors);
    }

    /// <summary>Quickbase "group by" value → PowerBase combine mode; anything else groups by equal values.</summary>
    private static string GroupMode(string? qb) => qb switch
    {
        "Month" => "Month", "Day" => "Day", "Week" => "Week", "Quarter" => "Quarter", "Year" => "Year", "Decade" => "Decade",
        "FirstWord" => "FirstWord", "FirstLetter" => "FirstLetter",
        _ => "EqualValues",
    };

    /// <summary>Report filters, totals, grouping display, column header text, grid options, dynamic filters and role visibility.
    /// A filter that cannot be translated is reported and the report is imported without it (never with a wrong one).</summary>
    private static void ApplyReportOptions(PblReport report, QblResourceNode node, Dictionary<string, string> fieldNameByRef, Dictionary<int, string> fieldNameBySourceId,
        IReadOnlyDictionary<string, QblResourceNode> tableReportsAndCharts, List<PblIssue> issues, string reportRef)
    {
        report.Description = NullIfBlank(ResolveScalar(node, "Description"));
        report.ShowDescription = node.PropertyBool("ShowDescription");

        if (node.Properties.TryGetValue("Filters", out var filtersRaw) && filtersRaw is IReadOnlyDictionary<string, object?> filters)
        {
            var criteria = filters.TryGetValue("Criteria", out var c) ? c?.ToString() : null;
            if (!string.IsNullOrWhiteSpace(criteria) && !string.Equals(criteria.Trim(), "Default", StringComparison.OrdinalIgnoreCase))
            {
                // A negative field id in the criteria is one of the report's own formulas (table reports only): it resolves to that formula's name.
                string? ResolveCriteriaField(int id)
                {
                    if (id >= 0)
                        return fieldNameBySourceId.GetValueOrDefault(id);
                    if (report.ReportType != "Table" || ReportFormulaRefForCriteriaId(id, node) is not { } formulaRef)
                        return null;
                    return RegisterReportFormula(formulaRef, report.ReportFormulas, node, tableReportsAndCharts, report.Name, "filter", "QBL_REPORT_FORMULA_FILTER_NOT_CARRIED", reportRef, issues);
                }

                var result = QblCriteriaTranslator.Translate(criteria, ResolveCriteriaField, allowPrompts: true, allowRelativeDates: true);
                if (result.Succeeded) report.Filter = result.Filter;
                else issues.Add(Warning("QBL_REPORT_FILTER_UNTRANSLATABLE", $"Report '{report.Name}': its filter could not be translated ({result.Problem}); imported without the filter.", reportRef));
            }

            if (filters.TryGetValue("AllowQuickSearch", out var qs) && qs is bool quick) report.AllowQuickSearch = quick;

            if (filters.TryGetValue("DynamicFields", out var dyn))
            {
                if (dyn is IEnumerable<object?> list && dyn is not string)
                {
                    foreach (var item in list)
                        if ((item as QblRef)?["Field"] is { } dynRef && fieldNameByRef.TryGetValue(dynRef, out var dynName))
                            report.DynamicFilterFieldNames.Add(dynName);
                    if (report.DynamicFilterFieldNames.Count > 0) report.DynamicFilterType = "Custom";
                }
                else if (string.Equals(dyn?.ToString(), "None", StringComparison.OrdinalIgnoreCase))
                {
                    report.DynamicFilterType = "None";
                }
            }
        }

        if (node.PropertyBool("HideTotals")) report.HideTotals = true;

        report.GroupDefaultCollapsed = ResolveScalar(node, "GroupDisplay") switch { "Collapsed" => true, "Expanded" => false, _ => null };

        var header = ResolveScalar(node, "ColumnHeaderText");
        if (header is "Wrap" or "Truncate") report.ColumnHeaderText = header;

        if (node.Properties.ContainsKey("AllowEditingRecords") && !node.PropertyBool("AllowEditingRecords", true)) report.ShowEditIcon = false;
        if (node.Properties.ContainsKey("AllowViewingRecords") && !node.PropertyBool("AllowViewingRecords", true)) report.ShowViewIcon = false;
        if (node.PropertyBool("DisableDeleteCheckbox")) report.DisableBulkDelete = true;
        if (ResolveScalar(node, "InlineEditing") is "false" or "Off" or "No" or "Disabled") report.DisableGridEdit = true;

        if (node.Properties.TryGetValue("RolePermissions", out var rpRaw) && rpRaw is IReadOnlyDictionary<string, object?> byRole)
        {
            report.VisibleToRoleRefs = byRole
                .Where(kv => kv.Value is true || string.Equals(kv.Value?.ToString(), "true", StringComparison.OrdinalIgnoreCase))
                .Select(kv => kv.Key).ToList();
        }
    }


    /// <summary>QBL's <c>Columns</c> property is either an explicit list of field <c>!Ref</c>s,
    /// or the literal string <c>"Default"</c> meaning "show every field in the table's own order".
    /// PowerBase expresses that same idea as a report with *no* columns listed — that's exactly
    /// how its own seeded "List All" is defined, and the runtime expands an empty column list to
    /// every reportable field. Leaving it empty is therefore both the more faithful mapping and a
    /// sturdier one: enumerating every field instead would make the table's main view depend on
    /// all of them importing successfully, so one formula that failed to translate would take
    /// "List All" down with it.</summary>
    /// <summary>A Quickbase summary report's grouping (<c>GroupingAndCrosstabs.Rows</c> and the crosstab column) and its summarize columns
    /// (<c>Summary::Column</c>: a function over a field, or the record count). PowerBase needs at least one group; when the source has none
    /// that can be created the importer groups by Record ID# so the report still exists and can be repaired.</summary>
    private static void ApplySummaryReport(PblReport report, QblResourceNode node, Dictionary<string, string> fieldNameByRef, List<PblIssue> issues, string reportRef,
        Func<string, string?>? reportFormulaName = null)
    {
        // Before the columns: a column can show one of the report's summary formulas.
        ApplySummaryVariablesAndFormulas(report, node, fieldNameByRef, issues, reportRef, reportFormulaName);

        if (node.Properties.TryGetValue("GroupingAndCrosstabs", out var gcRaw) && gcRaw is IReadOnlyDictionary<string, object?> gc)
        {
            if (gc.TryGetValue("Rows", out var rowsRaw) && rowsRaw is IEnumerable<object?> rows && rowsRaw is not string)
            {
                foreach (var row in rows)
                {
                    if (row is not IReadOnlyDictionary<string, object?> r) continue;
                    var group = SummaryGroup(r, fieldNameByRef, report.Name, issues, reportRef, reportFormulaName);
                    if (group is not null) report.SummaryRows.Add(group);
                }
            }

            if (gc.TryGetValue("Crosstabs", out var ctRaw) && ctRaw is IReadOnlyDictionary<string, object?> ct)
                report.SummaryCrosstab = SummaryGroup(ct, fieldNameByRef, report.Name, issues, reportRef, reportFormulaName);
        }

        foreach (var (_, column) in node.ChildMap("Columns"))
        {
            if (!string.Equals(column.Type, "QB::Report::Summary::Column", StringComparison.OrdinalIgnoreCase))
            {
                // A summarize/crosstab column backed by a report formula or a summary-formula variable
                // (QB::Report::SummaryFormula::*, QB::Report::SummaryVariable) — PowerBase's summary
                // reports have no equivalent for a formula-based aggregate yet. Previously this case was
                // silently skipped (never reported); it is always reported now, same as every other
                // unsupported construct.
                issues.Add(Warning("QBL_SUMMARY_FORMULA_COLUMN_NOT_CARRIED",
                    $"Summary report '{report.Name}' has a summarize column based on a formula or variable ('{column.Type}'), which PowerBase summary reports cannot hold, so that column was left out. Add the calculation as a formula field on the table and summarize that instead.",
                    reportRef));
                continue;
            }

            // A column that shows one of the report's summary formulas.
            if (column.PropertyRef("Source")?["SummaryFormula"] is { } formulaKey)
            {
                if (report.SummaryFormulas.Any(f => f.Key == formulaKey))
                    report.Aggregations.Add(new PblSummaryAggregation { Function = "Formula", SummaryFormulaKey = formulaKey,
                        DisplayAs = string.Equals(ResolveScalar(column, "DisplayAs"), "PercentOfColumnTotal", StringComparison.OrdinalIgnoreCase) ? "PercentOfColumnTotal" : "Normal" });
                continue; // a formula that could not be carried was reported where it was read
            }

            // A column that summarizes one of the report's own report formulas.
            if (column.PropertyRef("Source")?["ReportFormula"] is { } columnFormulaRef)
            {
                var formulaFunction = MapSummarizeBy(ResolveScalar(column, "SummarizeBy"));
                if (formulaFunction is not null && reportFormulaName?.Invoke(columnFormulaRef) is { } formulaName)
                    report.Aggregations.Add(new PblSummaryAggregation { FieldName = formulaName, Function = formulaFunction,
                        DisplayAs = string.Equals(ResolveScalar(column, "DisplayAs"), "PercentOfColumnTotal", StringComparison.OrdinalIgnoreCase) ? "PercentOfColumnTotal" : "Normal" });
                continue;
            }

            // "CountOfRecords" is the record count PowerBase always shows; anything else is a field reference.
            var fieldRef = column.PropertyRef("Source")?["Field"];
            if (fieldRef is null) continue;
            if (!fieldNameByRef.TryGetValue(fieldRef, out var fieldName))
            {
                issues.Add(Warning("QBL_REPORT_FIELD_UNAVAILABLE", $"Summary report '{report.Name}' has a summarize column for field '{InferFieldName(fieldRef, null)}', which could not be found during import. Please verify that field still exists in the source data; this column was skipped.", reportRef));
                continue;
            }

            var function = MapSummarizeBy(ResolveScalar(column, "SummarizeBy"));
            if (function is null)
            {
                issues.Add(Warning("QBL_UNSUPPORTED_SUMMARY_REPORT_FUNCTION", $"Summary report '{report.Name}': summarize function '{ResolveScalar(column, "SummarizeBy")}' has no PowerBase equivalent; column skipped.", reportRef));
                continue;
            }

            var displayAs = string.Equals(ResolveScalar(column, "DisplayAs"), "PercentOfColumnTotal", StringComparison.OrdinalIgnoreCase) ? "PercentOfColumnTotal" : "Normal";
            report.Aggregations.Add(new PblSummaryAggregation { FieldName = fieldName, Function = function, DisplayAs = displayAs });
        }
    }

    /// <summary>A Quickbase summary report / chart "Summarize by" in PowerBase's vocabulary; null when PowerBase has no equivalent.</summary>
    private static string? MapSummarizeBy(string? summarizeBy) => summarizeBy switch
    {
        "Total" or "Sum" => "Sum",
        "Average" => "Avg",
        "Maximum" => "Max",
        "Minimum" => "Min",
        "DistinctCount" => "DistinctCount",
        "StdDeviation" or "StandardDeviation" => "StdDev",
        "Median" => "Median",
        _ => null,
    };

    /// <summary>The abbreviation Quickbase puts after a summary variable's field name ("CPST Hours Approved (tot)").</summary>
    private static string SummaryVariableSuffix(string function) => function switch
    {
        "Sum" => "tot", "Avg" => "avg", "Max" => "max", "Min" => "min", "StdDev" => "std", "Median" => "med", "DistinctCount" => "dct",
        _ => function.ToLowerInvariant(),
    };

    /// <summary>A Summary or Chart report's <c>SummaryFormulas</c> and <c>SummaryVariables</c>. The export does not hold a variable's name:
    /// Quickbase names it after its field and function ("CPST Hours Approved (tot)"), which is what the formulas refer to, so that name is
    /// used — or, when a formula refers to the field under a slightly different spelling, the one the formula uses.</summary>
    private static void ApplySummaryVariablesAndFormulas(PblReport report, QblResourceNode node, Dictionary<string, string> fieldNameByRef, List<PblIssue> issues, string reportRef,
        Func<string, string?>? reportFormulaName = null)
    {
        var namesUsed = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, formulaNode) in node.ChildMap("SummaryFormulas"))
        {
            if (!formulaNode.Type.StartsWith("QB::Report::SummaryFormula::", StringComparison.Ordinal))
                continue;
            var name = (NullIfBlank(ResolveScalar(formulaNode, "Label")) ?? NullIfBlank(ResolveScalar(formulaNode, "Name")) ?? key).Trim();
            var expression = NullIfBlank(ResolveScalar(formulaNode, "Formula"));
            if (expression is null)
            {
                issues.Add(Warning("QBL_SUMMARY_FORMULA_EMPTY", $"Summary formula '{name}' of report '{report.Name}' has no formula in Quickbase, so it was left out.", reportRef));
                continue;
            }
            var (resultType, displayAs) = formulaNode.Type["QB::Report::SummaryFormula::".Length..] switch
            {
                "Numeric" => ("Number", (string?)null),
                "NumericPercent" => ("Number", "Percent"),
                "NumericCurrency" or "Currency" => ("Number", "Currency"),
                "Checkbox" => ("Bool", null),
                "Date" => ("Date", null),
                "DateTime" => ("DateTime", null),
                "TimeOfDay" => ("Time", null),
                "Duration" => ("Duration", null),
                _ => ("Text", (string?)null),
            };
            report.SummaryFormulas.Add(new PblSummaryFormula
            {
                Key = key, Name = name, ResultType = resultType, DisplayAs = displayAs, Expression = expression,
                DecimalPlaces = int.TryParse(ResolveScalar(formulaNode, "DecimalPlaces"), out var places) ? places : null,
            });
            foreach (Match m in Regex.Matches(expression, @"\[([^\[\]]+)\]"))
                namesUsed.Add(m.Groups[1].Value.Trim());
        }

        foreach (var (_, variableNode) in node.ChildMap("SummaryVariables"))
        {
            var fieldRef = variableNode.PropertyRef("Source")?["Field"];
            var function = MapSummarizeBy(ResolveScalar(variableNode, "SummarizeBy"));
            // A variable can summarize a field or one of the report's own report formulas.
            string? fieldName = null;
            if (fieldRef is not null) fieldNameByRef.TryGetValue(fieldRef, out fieldName);
            else if (variableNode.PropertyRef("Source")?["ReportFormula"] is { } variableFormulaRef) fieldName = reportFormulaName?.Invoke(variableFormulaRef);
            if (fieldName is null || function is null)
            {
                issues.Add(Warning("QBL_SUMMARY_VARIABLE_NOT_CARRIED",
                    $"A summary variable of report '{report.Name}' ({(fieldRef is null ? "no field or a report formula that was not carried" : $"field '{InferFieldName(fieldRef, null)}'")}, '{ResolveScalar(variableNode, "SummarizeBy")}') could not be carried: its field was not converted or the function has no PowerBase equivalent.", reportRef));
                continue;
            }

            var name = NullIfBlank(ResolveScalar(variableNode, "Name"))?.Trim();
            if (name is null)
            {
                var standard = $"{fieldName} ({SummaryVariableSuffix(function)})";
                name = namesUsed.Contains(standard)
                    ? standard
                    : namesUsed.FirstOrDefault(n => n.StartsWith(fieldName + " (", StringComparison.OrdinalIgnoreCase) && n.EndsWith(')')
                        && !report.SummaryVariables.Any(v => string.Equals(v.Name, n, StringComparison.OrdinalIgnoreCase))) ?? standard;
            }
            report.SummaryVariables.Add(new PblSummaryVariable { Name = name, FieldName = fieldName, Function = function });
        }

        // A variable renamed in Quickbase keeps a name the export does not hold, so its formulas name something no variable is called.
        // Where exactly one such name and one unreferenced variable are left for the same function ("(tot)", "(avg)" …) they are the same
        // variable; anything more ambiguous is reported rather than guessed (two Totals could be either way round).
        var unknownNames = namesUsed.Where(n => !report.SummaryVariables.Any(v => string.Equals(v.Name, n, StringComparison.OrdinalIgnoreCase))).ToList();
        if (unknownNames.Count == 0)
            return;
        foreach (var group in report.SummaryVariables
                     .Where(v => !namesUsed.Contains(v.Name))
                     .GroupBy(v => SummaryVariableSuffix(v.Function)))
        {
            var candidates = unknownNames.Where(n => n.EndsWith($"({group.Key})", StringComparison.OrdinalIgnoreCase)).ToList();
            if (group.Count() == 1 && candidates.Count == 1)
            {
                group.Single().Name = candidates[0];
                unknownNames.Remove(candidates[0]);
            }
        }
        if (unknownNames.Count > 0)
            issues.Add(Warning("QBL_SUMMARY_VARIABLE_NAME_UNKNOWN",
                $"Report '{report.Name}': its summary formulas use the variable name(s) {string.Join(", ", unknownNames.Select(n => $"'[{n}]'"))}, but the Quickbase export does not hold variable names (they were renamed in Quickbase). The variables were imported as {string.Join(", ", report.SummaryVariables.Select(v => $"'{v.Name}'"))}; rename them to match, and the formulas will work.",
                reportRef));
    }

    private static IReadOnlyDictionary<string, object?>? AsMap(object? value) => value as IReadOnlyDictionary<string, object?>;

    private static IReadOnlyDictionary<string, object?>? Prop(QblResourceNode node, string name) =>
        node.Properties.TryGetValue(name, out var v) ? AsMap(v) : null;

    /// <summary>Pie, Bar, StackedBar, Line-and-bar and Gauge charts → a PowerBase chart report. Returns false (with the reason reported) when the chart cannot be
    /// expressed: it is grouped by a report formula or a field it uses is missing.</summary>
    private static bool ApplyChartReport(PblReport report, QblResourceNode node, Dictionary<string, string> fieldNameByRef, List<PblIssue> issues, string reportRef,
        Func<string, string?>? reportFormulaName = null, Dictionary<int, string>? fieldNameBySourceId = null)
    {
        var chart = new PblChart();
        var details = Prop(node, "DataDetails");
        // Before the values: a chart can plot one of the report's summary formulas.
        ApplySummaryVariablesAndFormulas(report, node, fieldNameByRef, issues, reportRef, reportFormulaName);

        PblSummaryGroup? Group(IReadOnlyDictionary<string, object?>? item, string what)
        {
            if (item is null) return null;
            var source = item.TryGetValue("Source", out var s) ? s as QblRef : null;
            if (source is null) return null;
            var fieldRef = source["Field"];
            if (fieldRef is null)
            {
                // Grouped by one of the chart's own report formulas.
                if (source["ReportFormula"] is { } formulaRef && reportFormulaName?.Invoke(formulaRef) is { } formulaName)
                    return new PblSummaryGroup { FieldName = formulaName, GroupMode = GroupMode(item.TryGetValue("GroupBy", out var fgb) ? fgb?.ToString() : null) };
                issues.Add(Warning("QBL_UNSUPPORTED_CHART_GROUPING", $"Chart '{report.Name}': its {what} is a report formula that could not be carried; chart skipped.", reportRef));
                return new PblSummaryGroup { FieldName = "" };
            }
            if (!fieldNameByRef.TryGetValue(fieldRef, out var fieldName))
            {
                issues.Add(Warning("QBL_REPORT_FIELD_UNAVAILABLE", $"Chart '{report.Name}' uses field '{InferFieldName(fieldRef, null)}' for its {what}, which could not be found during import. Please verify that field still exists in the source data; this chart was skipped.", reportRef));
                return new PblSummaryGroup { FieldName = "" };
            }
            var groupBy = item.TryGetValue("GroupBy", out var gb) ? gb?.ToString() : null;
            return new PblSummaryGroup { FieldName = fieldName, GroupMode = GroupMode(groupBy) };
        }

        void Aggregate(object? source, string? summarizeBy, bool secondaryAxis = false)
        {
            if ((source as QblRef)?["SummaryFormula"] is { } formulaKey)
            {
                if (report.SummaryFormulas.Any(f => f.Key == formulaKey))
                    AddValue(new PblSummaryAggregation { Function = "Formula", SummaryFormulaKey = formulaKey, SecondaryAxis = secondaryAxis });
                return;
            }
            var fieldRef = (source as QblRef)?["Field"];
            string? fieldName = null;
            if (fieldRef is not null) fieldNameByRef.TryGetValue(fieldRef, out fieldName);
            else if ((source as QblRef)?["ReportFormula"] is { } valueFormulaRef) fieldName = reportFormulaName?.Invoke(valueFormulaRef);
            if (fieldName is null) return; // CountOfRecords (the default) or unavailable
            var function = MapSummarizeBy(summarizeBy);
            if (function is not null)
                AddValue(new PblSummaryAggregation { FieldName = fieldName, Function = function, SecondaryAxis = secondaryAxis });
        }

        // A value is one column of the chart's data: the same field and function cannot be both a line and a bar.
        void AddValue(PblSummaryAggregation value)
        {
            if (report.Aggregations.Any(a => a.FieldName == value.FieldName && a.Function == value.Function && a.SummaryFormulaKey == value.SummaryFormulaKey))
            {
                issues.Add(Warning("QBL_CHART_VALUE_REPEATED", $"Chart '{report.Name}' shows '{(value.SummaryFormulaKey is null ? value.FieldName : "a summary formula")}' ({value.Function}) on both its line and bar axes; PowerBase shows it once, as a line.", reportRef));
                return;
            }
            report.Aggregations.Add(value);
        }

        // Line + Bar: "Count of records" on an axis. PowerBase's record count is a single built-in column that cannot be both a line and a bar, so
        // the count is drawn as the count of a field every record has: Record ID# (Quickbase field 3), else Date Created (1), else Date Modified (2).
        // Counting a field that is never empty gives exactly the record count.
        void CountOfRecords(bool secondaryAxis)
        {
            foreach (var id in new[] { 3, 1, 2 })
            {
                if (fieldNameBySourceId?.GetValueOrDefault(id) is not { } name) continue;
                if (report.Aggregations.Any(a => a.FieldName == name && a.Function == "Count")) continue;
                report.Aggregations.Add(new PblSummaryAggregation { FieldName = name, Function = "Count", SecondaryAxis = secondaryAxis });
                return;
            }
            issues.Add(Warning("QBL_CHART_VALUE_REPEATED", $"Chart '{report.Name}' counts records on its {(secondaryAxis ? "bar" : "line")} axis too; PowerBase shows the record count once.", reportRef));
        }

        switch (node.Type)
        {
            case "QB::Chart::Pie":
            {
                chart.ChartType = "Pie";
                chart.Category = Group(AsMap(details?.GetValueOrDefault("Series")), "slices");
                var summarize = details?.GetValueOrDefault("SummarizeBy")?.ToString();
                if (details is not null && details.TryGetValue("DataSource", out var ds)) Aggregate(ds, summarize);
                chart.DataLabelsVisible = !string.Equals(details?.GetValueOrDefault("DataLabels")?.ToString(), "None", StringComparison.OrdinalIgnoreCase) && details?.GetValueOrDefault("DataLabels") is not null;
                var sorting = Prop(node, "Sorting");
                chart.SortBy = string.Equals(sorting?.GetValueOrDefault("SortBy")?.ToString(), "Category", StringComparison.OrdinalIgnoreCase) ? "Labels" : "Values";
                chart.SortDirection = string.Equals(sorting?.GetValueOrDefault("Order")?.ToString(), "Descending", StringComparison.OrdinalIgnoreCase) ? "Desc" : "Asc";
                break;
            }
            case "QB::Chart::StackedBar":
            case "QB::Chart::Bar":
            {
                chart.ChartType = node.Type == "QB::Chart::Bar" ? "Bar" : "StackedBar";
                chart.Category = Group(AsMap(details?.GetValueOrDefault("CategoryAxis")), "category axis");
                chart.Series = Group(AsMap(details?.GetValueOrDefault("Series")), "series");
                var dataAxis = AsMap(details?.GetValueOrDefault("DataAxis"));
                if (dataAxis?.GetValueOrDefault("Data") is IEnumerable<object?> data && dataAxis.GetValueOrDefault("Data") is not string)
                    foreach (var d in data)
                        if (AsMap(d) is { } dm) Aggregate(dm.GetValueOrDefault("Source"), dm.GetValueOrDefault("SummarizeBy")?.ToString());
                var goal = AsMap(details?.GetValueOrDefault("GoalLine"));
                if (goal is not null && decimal.TryParse(goal.GetValueOrDefault("Goal")?.ToString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var goalValue) && goalValue != 0)
                {
                    chart.GoalValue = goalValue;
                    chart.GoalLabel = NullIfBlank(goal.GetValueOrDefault("Label")?.ToString());
                }
                chart.DataLabelsVisible = !string.Equals(details?.GetValueOrDefault("DataLabels")?.ToString(), "None", StringComparison.OrdinalIgnoreCase) && details?.GetValueOrDefault("DataLabels") is not null;
                var sorting = AsMap(details?.GetValueOrDefault("Sorting"));
                chart.SortBy = string.Equals(sorting?.GetValueOrDefault("SortBy")?.ToString(), "Category", StringComparison.OrdinalIgnoreCase) ? "Labels" : "Values";
                chart.SortDirection = string.Equals(sorting?.GetValueOrDefault("Direction")?.ToString(), "Descending", StringComparison.OrdinalIgnoreCase) ? "Desc" : "Asc";
                break;
            }
            case "QB::Chart::LineBar":
            {
                // Quickbase's line-and-bar chart → PowerBase's Line + Bar (combo): the line axis values are lines, the bar axis values are bars.
                chart.ChartType = "LineBarCombo";
                chart.Category = Group(AsMap(details?.GetValueOrDefault("CategoryAxis")), "category axis");
                foreach (var (axis, isBar) in new[] { ("DataAxisLine", false), ("DataAxisBar", true) })
                {
                    var dataAxis = AsMap(details?.GetValueOrDefault(axis));
                    if (dataAxis?.GetValueOrDefault("Data") is not IEnumerable<object?> data || dataAxis.GetValueOrDefault("Data") is string) continue;
                    foreach (var d in data)
                    {
                        if (AsMap(d) is not { } dm) continue;
                        var source = dm.GetValueOrDefault("Source");
                        if (source is not QblRef && string.Equals(source?.ToString(), "CountOfRecords", StringComparison.Ordinal))
                            CountOfRecords(isBar);
                        else
                            Aggregate(source, dm.GetValueOrDefault("SummarizeBy")?.ToString(), isBar);
                    }
                }
                if (report.Aggregations.Count == 0)
                {
                    issues.Add(Warning("QBL_CHART_WITHOUT_VALUES", $"Line and bar chart '{report.Name}': none of its values could be carried; chart skipped.", reportRef));
                    return false;
                }
                chart.DataLabelsVisible = !string.Equals(details?.GetValueOrDefault("DataLabels")?.ToString(), "None", StringComparison.OrdinalIgnoreCase) && details?.GetValueOrDefault("DataLabels") is not null;
                var sorting = AsMap(details?.GetValueOrDefault("Sorting"));
                chart.SortBy = string.Equals(sorting?.GetValueOrDefault("SortBy")?.ToString(), "Category", StringComparison.OrdinalIgnoreCase) ? "Labels" : "Values";
                chart.SortDirection = string.Equals(sorting?.GetValueOrDefault("Direction")?.ToString(), "Descending", StringComparison.OrdinalIgnoreCase) ? "Desc" : "Asc";
                break;
            }
            default: // Gauge
            {
                chart.ChartType = "Gauge";
                var data = Prop(node, "Data");
                var source = data?.GetValueOrDefault("Source");
                var fieldRef = (source as QblRef)?["Field"];
                if (fieldRef is null)
                {
                    if (!string.Equals(source?.ToString(), "CountOfRecords", StringComparison.Ordinal))
                    {
                        issues.Add(Warning("QBL_UNSUPPORTED_GAUGE_SOURCE", $"Gauge '{report.Name}' measures something other than a field or the record count; it was not created.", reportRef));
                        return false;
                    }
                    // Quickbase's "Count of records" gauge: the needle is the number of records the report's filter matches.
                    chart.GaugeFunction = "Count";
                }
                else
                {
                    if (!fieldNameByRef.TryGetValue(fieldRef, out var gaugeField))
                    {
                        issues.Add(Warning("QBL_REPORT_FIELD_UNAVAILABLE", $"Gauge '{report.Name}' measures field '{InferFieldName(fieldRef, null)}', which could not be found during import. Please verify that field still exists in the source data; this gauge was skipped.", reportRef));
                        return false;
                    }
                    chart.GaugeFieldName = gaugeField;
                    chart.GaugeFunction = data?.GetValueOrDefault("SummarizeBy")?.ToString() switch { "Average" => "Avg", "Maximum" => "Max", "Minimum" => "Min", _ => "Sum" };
                }
                var limits = Prop(node, "GaugeLimits");
                if (decimal.TryParse(limits?.GetValueOrDefault("Goal")?.ToString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var gaugeGoal) && gaugeGoal > 0)
                    chart.GoalValue = gaugeGoal;
                if (decimal.TryParse(limits?.GetValueOrDefault("StartAt")?.ToString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var startAt) && startAt != 0)
                    chart.GaugeStartAt = startAt;
                // Colour bands: Quickbase's thresholds are % of the dial, the same as PowerBase's; the High band has no threshold.
                var colors = Prop(node, "Colors");
                IReadOnlyDictionary<string, object?>? Band(string name) => AsMap(colors?.GetValueOrDefault(name));
                static decimal? Percent(object? v) =>
                    decimal.TryParse(v?.ToString(), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var p) ? Math.Clamp(p, 0, 100) : null;
                static string? HexColor(object? v) =>
                    v?.ToString() is { } c && System.Text.RegularExpressions.Regex.IsMatch(c, "^#[0-9a-fA-F]{6}$") ? c.ToLowerInvariant() : null;
                chart.GaugeLowMaxPercent = Percent(Band("Low")?.GetValueOrDefault("Threshold"));
                chart.GaugeMediumMaxPercent = Percent(Band("Medium")?.GetValueOrDefault("Threshold"));
                if (chart.GaugeLowMaxPercent is { } lowPct && chart.GaugeMediumMaxPercent is { } medPct && medPct < lowPct)
                    chart.GaugeMediumMaxPercent = lowPct;
                chart.GaugeLowColor = HexColor(Band("Low")?.GetValueOrDefault("Color"));
                chart.GaugeMediumColor = HexColor(Band("Medium")?.GetValueOrDefault("Color"));
                chart.GaugeHighColor = HexColor(Band("High")?.GetValueOrDefault("Color"));
                break;
            }
        }

        if (chart.ChartType != "Gauge" && (chart.Category is null || string.IsNullOrEmpty(chart.Category.FieldName)))
        {
            if (chart.Category is null)
                issues.Add(Warning("QBL_CHART_WITHOUT_CATEGORY", $"Chart '{report.Name}' has no field to group by; chart skipped.", reportRef));
            return false;
        }
        if (chart.Series is { FieldName: "" }) return false;

        report.Chart = chart;
        return true;
    }

    private static PblSummaryGroup? SummaryGroup(IReadOnlyDictionary<string, object?> item, Dictionary<string, string> fieldNameByRef, string reportName, List<PblIssue> issues, string reportRef,
        Func<string, string?>? reportFormulaName = null)
    {
        var source = item.TryGetValue("Source", out var s) ? s as QblRef : null;
        // Grouped by one of the report's own report formulas.
        if (source?["ReportFormula"] is { } formulaRef)
            return reportFormulaName?.Invoke(formulaRef) is { } formulaName
                ? new PblSummaryGroup { FieldName = formulaName, GroupMode = GroupMode(item.TryGetValue("GroupBy", out var fgb) ? fgb?.ToString() : null) }
                : null;
        var fieldRef = source?["Field"];
        if (fieldRef is null) return null; // "None" crosstab, or a count source
        if (!fieldNameByRef.TryGetValue(fieldRef, out var fieldName))
        {
            issues.Add(Warning("QBL_REPORT_FIELD_UNAVAILABLE", $"Summary report '{reportName}' groups by field '{InferFieldName(fieldRef, null)}', which could not be found during import. Please verify that field still exists in the source data; this group was skipped.", reportRef));
            return null;
        }

        var groupBy = item.TryGetValue("GroupBy", out var gb) ? gb?.ToString() : null;
        return new PblSummaryGroup { FieldName = fieldName, GroupMode = GroupMode(groupBy) };
    }

    /// <summary>True when a Table report's <c>Columns</c> is the scalar <c>Default</c> (or is missing): Quickbase then shows the table's
    /// default columns — the fields flagged "add to all new reports" — rather than a list of the report's own.</summary>
    private static bool UsesTableDefaultColumns(QblResourceNode reportNode) =>
        !reportNode.Properties.TryGetValue("Columns", out var raw)
        || raw is null
        || (raw is string text && (text.Length == 0 || string.Equals(text, "Default", StringComparison.OrdinalIgnoreCase)));

    private static List<string> ResolveReportColumns(
        QblResourceNode reportNode,
        Dictionary<string, string> fieldNameByRef,
        string reportRef,
        string reportName,
        IReadOnlyDictionary<string, QblResourceNode> tableReportsAndCharts,
        List<PblReportFormula> reportFormulas,
        List<PblIssue> issues)
    {
        var columns = new List<string>();

        if (!reportNode.Properties.TryGetValue("Columns", out var raw))
            return columns;

        if (raw is List<object?> list)
        {
            // "Custom columns" with no field picked (Columns: []): imported the same, so — as in Quickbase — it shows "Report not available"
            // until columns are chosen. The owner is told.
            if (list.Count == 0)
                issues.Add(Warning("QBL_REPORT_CUSTOM_COLUMNS_EMPTY", $"Report '{reportName}' is set to Custom columns in Quickbase but has no column selected. It was imported the same way, so, as in Quickbase, it shows 'Report not available' until columns are chosen.", reportRef));

            foreach (var item in list)
            {
                var fieldRefValue = (item as QblRef)?["Field"];
                if (fieldRefValue is null)
                {
                    if (item is QblBadRef)
                    {
                        issues.Add(Warning("QBL_BAD_REF", $"Report '{reportName}' has a broken column reference and could not include that column. Please check the column's source field in Quickbase and re-import.", reportRef));
                    }
                    else if (item is QblRef { } formulaColumn && formulaColumn.Scopes.TryGetValue("ReportFormula", out var formulaRef))
                    {
                        var formulaName = RegisterReportFormula(formulaRef, reportFormulas, reportNode, tableReportsAndCharts, reportName, "formula column", "QBL_REPORT_FORMULA_COLUMN_NOT_CARRIED", reportRef, issues);
                        if (formulaName is not null)
                            columns.Add(formulaName);
                    }
                    continue;
                }

                if (fieldNameByRef.TryGetValue(fieldRefValue, out var fieldName))
                    columns.Add(fieldName);
                else
                    issues.Add(Warning("QBL_REPORT_FIELD_UNAVAILABLE", $"Report '{reportName}' includes a column for field '{InferFieldName(fieldRefValue, null)}', which could not be found during import. Please verify that field still exists in the source data and re-import.", reportRef));
            }
            return columns;
        }

        // "Default" → leave columns empty; see the summary above.
        return columns;
    }

    /// <summary>A report-level formula column's own definition (<c>QB::Report::Formula::Text/Numeric/NumericPercent/Date/Checkbox/
    /// TimeOfDay</c>) — referenced by a bare ref from the report's Columns list (see <see cref="ResolveReportColumns"/>), never
    /// inline. Tried in two places, since which one real Quickbase exports use is not yet confirmed against a sample file: first
    /// as a child of the report itself (a "Formulas" map, the same convention a Summary report's Columns or a Form's Rules use for
    /// their own per-parent children), then as a sibling resource under the table's own Reports map (the same convention every
    /// other QBL ref in this converter resolves through). Returns null — never guesses — when neither holds a matching, usable
    /// definition, so the caller falls back to the existing "not carried" warning exactly as before this was attempted.</summary>
    private static (string Name, string ResultType, string? DisplayAs, string Expression)? ResolveReportFormulaDefinition(
        string formulaRef, QblResourceNode reportNode, IReadOnlyDictionary<string, QblResourceNode> tableReportsAndCharts)
    {
        // Real exports keep a report's formulas in the report's own "ReportFormulas" map (name in "Label"); the other two places are
        // layouts an earlier version of this importer guessed at and are kept so nothing that worked before stops working.
        if (!reportNode.ChildMap("ReportFormulas").TryGetValue(formulaRef, out var formulaNode) &&
            !reportNode.ChildMap("Formulas").TryGetValue(formulaRef, out formulaNode) &&
            !tableReportsAndCharts.TryGetValue(formulaRef, out formulaNode))
            return null;

        if (!formulaNode.Type.StartsWith("QB::Report::Formula::", StringComparison.Ordinal))
            return null;

        var name = NullIfBlank(ResolveScalar(formulaNode, "Name")) ?? NullIfBlank(ResolveScalar(formulaNode, "Label"));
        var expression = NullIfBlank(ResolveScalar(formulaNode, "Formula")) ?? NullIfBlank(ResolveScalar(formulaNode, "Expression"));
        if (name is null || expression is null)
            return null;

        var qblResultType = formulaNode.Type["QB::Report::Formula::".Length..];
        var (resultType, displayAs) = qblResultType switch
        {
            "Checkbox" => ("Bool", (string?)null),
            "Date" => ("Date", null),
            "DateTime" => ("DateTime", null),
            "TimeOfDay" => ("Time", null),
            "NumericPercent" => ("Number", "Percent"),
            "Numeric" => ("Number", null),
            _ => ("Text", (string?)null),
        };

        return (name, resultType, displayAs, expression);
    }

    /// <summary>Adds the report formula <paramref name="formulaRef"/> to the report's formulas (once, however many places use it) and returns its
    /// name, or null — with a notice saying what was left out and why — when its definition cannot be found or the report already has the
    /// maximum PowerBase allows. <paramref name="usage"/> is what the formula was used for ("formula column", "sort", "filter").</summary>
    private static string? RegisterReportFormula(
        string formulaRef, List<PblReportFormula> reportFormulas, QblResourceNode reportNode,
        IReadOnlyDictionary<string, QblResourceNode> tableReportsAndCharts, string reportName, string usage, string code, string reportRef, List<PblIssue> issues)
    {
        var formula = ResolveReportFormulaDefinition(formulaRef, reportNode, tableReportsAndCharts);
        if (formula is null)
        {
            issues.Add(Warning(code,
                $"Report '{reportName}' uses a report-level formula ('{InferFieldName(formulaRef, null)}') in a {usage}, but its definition was not found in the file, so that {usage} was left out.",
                reportRef));
            return null;
        }

        var existing = reportFormulas.FirstOrDefault(f => string.Equals(f.Name, formula.Value.Name, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
            return existing.Name;

        if (reportFormulas.Count >= ReportFormulaFields.MaxFormulas)
        {
            issues.Add(Warning(code,
                $"Report '{reportName}' already has {ReportFormulaFields.MaxFormulas} report formulas (PowerBase's maximum per report); '{formula.Value.Name}' was left out of the {usage}. Add the calculation as a formula field on the table to use it.",
                reportRef));
            return null;
        }

        reportFormulas.Add(new PblReportFormula
        {
            Name = formula.Value.Name,
            ResultType = formula.Value.ResultType,
            DisplayAs = formula.Value.DisplayAs,
            Expression = formula.Value.Expression,
        });
        return formula.Value.Name;
    }

    /// <summary>The report formulas of a report in the order the file defines them (ReportFormula_1, ReportFormula_2, …).</summary>
    private static List<string> ReportFormulaRefsInOrder(QblResourceNode reportNode) =>
        [.. reportNode.ChildMap("ReportFormulas").Keys
            .OrderBy(k => int.TryParse(Regex.Match(k, @"\d+$").Value, out var n) ? n : int.MaxValue)
            .ThenBy(k => k, StringComparer.Ordinal)];

    /// <summary>Quickbase's filter criteria name a report formula by a negative field id: -1 is the report's first formula and -100 its second
    /// (confirmed on real exports; a different negative id is not guessed at). Returns the formula's ref, or null.</summary>
    private static string? ReportFormulaRefForCriteriaId(int id, QblResourceNode reportNode)
    {
        var index = id switch { -1 => 0, -100 => 1, _ => -1 };
        var refs = ReportFormulaRefsInOrder(reportNode);
        return index >= 0 && index < refs.Count ? refs[index] : null;
    }

    // ── Forms (Pass C) ───────────────────────────────────────────────────────

    /// <summary>Table.Forms is shaped differently from Fields/Relationships/Reports: it has a
    /// <c>Properties</c> child (RoleDefaults/ReportOverrides — no PowerBase equivalent, not
    /// imported) and a <c>Resources</c> child holding the actual form nodes. Only
    /// <c>QB::FormV2</c> nodes are returned — the legacy <c>QB::Form</c> representation
    /// (confirmed to describe the same form, just older) is intentionally skipped.</summary>
    /// <summary>The table's <c>Forms.Properties.RoleDefaults</c>: for Everyone and for each role, the form to view, edit and add with. "Default" and
    /// "UseRoleSettings" are not choices and are left out.</summary>
    private static IEnumerable<PblFormRoleDefault> ConvertFormRoleDefaults(QblResourceNode tableNode, string tableRef)
    {
        if (!tableNode.Children.TryGetValue("Forms", out var formsRaw) || formsRaw is not Dictionary<string, object?> wrapper
            || !wrapper.TryGetValue("Properties", out var propsRaw) || propsRaw is not Dictionary<string, object?> props
            || !props.TryGetValue("RoleDefaults", out var defaultsRaw) || defaultsRaw is not Dictionary<string, object?> defaults)
            yield break;

        foreach (var (roleKey, value) in defaults)
        {
            if (value is not Dictionary<string, object?> choice) continue;
            string? FormRef(string key) => choice.GetValueOrDefault(key) is QblRef r && r["FormV2"] is { } formRef ? Qualify(tableRef, formRef) : null;
            var edit = FormRef("EditForm");
            var add = FormRef("AddForm");
            var view = FormRef("ViewForm");
            if (edit is null && add is null && view is null) continue;
            yield return new PblFormRoleDefault
            {
                TableRef = tableRef,
                RoleRef = string.Equals(roleKey, "Everyone", StringComparison.Ordinal) ? null : roleKey,
                EditFormRef = edit,
                AddFormRef = add,
                ViewFormRef = view,
            };
        }
    }

    /// <summary>A table's <c>ConnectedData</c>: where its records come from (another Quickbase application's table), how often they are
    /// refreshed, and which of this table's fields hold which source column.</summary>
    private static PblConnectedTable? ConvertConnectedTable(
        QblResourceNode tableNode, PblTable table, IReadOnlyDictionary<string, QblResourceNode>? external, Dictionary<string, string> fieldNameByRef, List<PblIssue> issues)
    {
        if (!tableNode.Properties.TryGetValue("ConnectedData", out var raw) || raw is not Dictionary<string, object?> data)
            return null;
        if (!string.Equals(data.GetValueOrDefault("Connected")?.ToString(), "true", StringComparison.OrdinalIgnoreCase))
            return null;

        var source = data.GetValueOrDefault("DataSource") as QblRef;
        var dataSourceRef = source?["DataSource"];
        var recordSetRef = source?["RecordSet"];
        QblResourceNode? recordSet = null;
        if (dataSourceRef is not null && recordSetRef is not null && external is not null && external.TryGetValue(dataSourceRef, out var dataSource))
            dataSource.ChildMap("RecordSets").TryGetValue(recordSetRef, out recordSet);
        if (dataSourceRef is null || recordSet is null)
        {
            issues.Add(Warning("QBL_CONNECTED_TABLE_SOURCE_MISSING", $"Table '{table.Name}' is a connected table whose source definition is not in the file; it is imported as an ordinary table.", table.LogicalRef));
            return null;
        }

        var columns = recordSet.ChildMap("Columns");
        var connected = new PblConnectedTable
        {
            TableRef = table.LogicalRef,
            TableName = table.Name,
            SourceAppName = dataSourceRef.Replace("$DataSource_", "").Replace('_', ' ').Trim(),
            SourceTableName = ResolveScalar(recordSet, "Name") ?? recordSetRef,
            SourceQbTableId = NullIfBlank(ResolveScalar(recordSet, "ExternalSetId"))?.Trim(),
            UpdateMode = data.GetValueOrDefault("UpdateMode")?.ToString() ?? "Destructive",
        };

        // The record set's PrimaryKey is Quickbase's refresh key (Client ID, Program ID…). Only a single-column key can be carried.
        if (recordSet.Properties.TryGetValue("PrimaryKey", out var primaryKey) && primaryKey is List<object?> keyParts && keyParts.Count == 1
            && (keyParts[0] as QblRef)?["ConnectedColumn"] is { } keyColumnRef && columns.TryGetValue(keyColumnRef, out var keyColumn))
            connected.RefreshKeySourceFid = keyColumn.SourceId;

        if (data.GetValueOrDefault("Schedule") is Dictionary<string, object?> schedule)
        {
            connected.CronTab = NullIfBlank(schedule.GetValueOrDefault("CronTab")?.ToString());
            connected.NotifyOnFailure = !string.Equals(schedule.GetValueOrDefault("NotifyOnFailure")?.ToString(), "false", StringComparison.OrdinalIgnoreCase);
        }

        var filter = data.GetValueOrDefault("DataFilter");
        if (filter is Dictionary<string, object?> filterMap)
        {
            var anyOf = filterMap.GetValueOrDefault("AnyOf") is List<object?>;
            connected.FilterLogic = anyOf ? "any" : "all";
            var listed = (filterMap.GetValueOrDefault("AllOf") ?? filterMap.GetValueOrDefault("AnyOf")) as List<object?> ?? [];
            foreach (var item in listed.OfType<Dictionary<string, object?>>())
            {
                var columnRef = (item.GetValueOrDefault("Source") as QblRef)?["ConnectedColumn"];
                var op = item.GetValueOrDefault("Operator")?.ToString();
                var value = item.GetValueOrDefault("Value")?.ToString();
                if (columnRef is null || !columns.TryGetValue(columnRef, out var column))
                {
                    issues.Add(Warning("QBL_CONNECTED_FILTER_UNRESOLVED", $"Connected table '{table.Name}': a filter condition names a column that is not in the source; the filter was not carried.", table.LogicalRef));
                    continue;
                }
                var mapped = op switch
                {
                    "Equals" or "Is" => "eq",
                    "IsTrue" => "eq",
                    // "is false" (a checkbox not checked): = false, which the filter engine also matches on an empty checkbox.
                    "IsFalse" => "eq",
                    "IsNot" or "NotEquals" => "ne",
                    "Contains" => "contains",
                    "DoesNotContain" => "notContains",
                    _ => null,
                };
                if (mapped is null)
                {
                    issues.Add(Warning("QBL_CONNECTED_FILTER_OPERATOR", $"Connected table '{table.Name}': filter operator '{op}' has no PowerBase equivalent; that condition was not carried.", table.LogicalRef));
                    continue;
                }
                connected.FilterConditions.Add(new PblConnectedFilter
                {
                    SourceColumnName = ResolveScalar(column, "Name") ?? columnRef,
                    SourceFid = column.SourceId,
                    Operator = mapped,
                    Value = op == "IsTrue" ? "true" : op == "IsFalse" ? "false" : value,
                });
            }
            connected.DataFilter = string.Join(connected.FilterLogic == "any" ? " or " : " and ", connected.FilterConditions.Select(c => $"{c.SourceColumnName} {c.Operator} {c.Value}"));
        }

        if (data.GetValueOrDefault("FieldMap") is Dictionary<string, object?> fieldMap)
        {
            foreach (var (fieldRef, mapped) in fieldMap)
            {
                var columnRef = (mapped as QblRef)?["ConnectedColumn"];
                if (columnRef is null || !fieldNameByRef.TryGetValue(fieldRef, out var fieldName) || !columns.TryGetValue(columnRef, out var column))
                    continue;
                connected.Fields.Add(new PblConnectedField
                {
                    FieldName = fieldName,
                    SourceColumnName = ResolveScalar(column, "Name") ?? columnRef,
                    SourceFid = column.SourceId,
                });
            }
        }

        return connected;
    }

    /// <summary>Maps Quickbase's <c>TableHomePageSettings</c> (<c>HomepageView</c> and <c>RoleViews</c>) into
    /// <see cref="PblTable.HomePageSettings"/> after the table's reports have been converted.</summary>
    private static void ConvertTableHomePageSettings(
        QblResourceNode tableNode, PblTable table, Dictionary<string, string> roleNameByRef, List<PblIssue> issues)
    {
        if (!tableNode.Properties.TryGetValue("TableHomePageSettings", out var raw) || raw is not IReadOnlyDictionary<string, object?> homeRaw)
            return;

        var homepageView = homeRaw.TryGetValue("HomepageView", out var hv) ? hv?.ToString() : null;
        var mode = string.Equals(homepageView, "BasedOnRole", StringComparison.OrdinalIgnoreCase)
            ? DefaultReportModes.RoleBased
            : DefaultReportModes.Everyone;

        var convertedReportRefs = table.Reports.Select(r => r.LogicalRef).ToHashSet(StringComparer.Ordinal);
        string? everyoneReportRef = null;
        var roleReportRefs = new Dictionary<string, string>(StringComparer.Ordinal);

        string? ResolveViewReportRef(object? entryObj, string who)
        {
            if (entryObj is not IReadOnlyDictionary<string, object?> entry || !entry.TryGetValue("View", out var viewRaw) || viewRaw is null)
                return null;

            if (viewRaw is QblBadRef)
            {
                issues.Add(Warning("QBL_HOMEPAGE_REPORT_UNAVAILABLE",
                    $"Table '{table.Name}': home page report for {who} is a broken reference in the source file; skipped.",
                    table.LogicalRef));
                return null;
            }

            if (viewRaw is not QblRef refVal)
                return null; // "DefaultReport" or "None"

            var rawReportRef = refVal["Report"] ?? refVal["Chart"];
            if (string.IsNullOrWhiteSpace(rawReportRef))
                return null;

            var qualified = Qualify(table.LogicalRef, rawReportRef);
            if (convertedReportRefs.Contains(qualified))
                return qualified;

            issues.Add(Warning("QBL_HOMEPAGE_REPORT_UNAVAILABLE",
                $"Table '{table.Name}': home page report '{InferFieldName(rawReportRef, null)}' for {who} was not imported, so that override was skipped.",
                table.LogicalRef));
            return null;
        }

        if (homeRaw.TryGetValue("RoleViews", out var roleViewsRaw) && roleViewsRaw is IReadOnlyDictionary<string, object?> roleViews)
        {
            if (roleViews.TryGetValue("Everyone", out var everyoneEntry))
                everyoneReportRef = ResolveViewReportRef(everyoneEntry, "Everyone");

            if (mode == DefaultReportModes.RoleBased)
            {
                foreach (var (roleKey, roleEntry) in roleViews)
                {
                    if (string.Equals(roleKey, "Everyone", StringComparison.OrdinalIgnoreCase))
                        continue;

                    var who = $"role '{roleNameByRef.GetValueOrDefault(roleKey, roleKey)}'";
                    if (ResolveViewReportRef(roleEntry, who) is { } reportRef)
                        roleReportRefs[roleKey] = reportRef;
                }
            }
        }

        if (mode == DefaultReportModes.RoleBased || everyoneReportRef is not null || roleReportRefs.Count > 0)
        {
            table.HomePageSettings = new PblTableHomePageSettings
            {
                Mode = mode,
                EveryoneReportRef = everyoneReportRef,
                RoleReportRefs = roleReportRefs,
            };
        }
    }

    private static IReadOnlyDictionary<string, QblResourceNode> GetFormV2Nodes(QblResourceNode tableNode)
    {
        var result = new Dictionary<string, QblResourceNode>(StringComparer.Ordinal);

        if (tableNode.Children.TryGetValue("Forms", out var formsRaw) && formsRaw is Dictionary<string, object?> formsWrapper &&
            formsWrapper.TryGetValue("Resources", out var resourcesRaw) && resourcesRaw is Dictionary<string, object?> resources)
        {
            foreach (var (key, value) in resources)
            {
                if (value is QblResourceNode node && node.Type == "QB::FormV2")
                    result[key] = node;
            }
        }

        return result;
    }

    private static PblForm ConvertForm(string formRef, QblResourceNode formNode, string tableRef, Dictionary<string, string> fieldNameByRef, Dictionary<string, string> roleNameByRef, IReadOnlyDictionary<string, string> fieldTypeByName, IReadOnlyDictionary<string, string> fieldHelpByName, List<PblIssue> issues)
    {
        var qualifiedFormRef = Qualify(tableRef, formRef);
        var form = new PblForm
        {
            LogicalRef = qualifiedFormRef,
            TableRef = tableRef,
            Name = ResolveScalar(formNode, "Name") ?? formRef,
            AutoAddNewFields = formNode.Properties.ContainsKey("ShouldAutoAddFields") ? formNode.PropertyBool("ShouldAutoAddFields") : null,
            ShowBuiltInFields = formNode.Properties.ContainsKey("ShouldShowBuiltInFieldsFooter") ? formNode.PropertyBool("ShouldShowBuiltInFieldsFooter") : null,
            AlwaysTabsOnView = formNode.Properties.ContainsKey("AlwaysTabsForViewRecord") ? formNode.PropertyBool("AlwaysTabsForViewRecord") : null,
            PageNavMode = string.Equals(ResolveScalar(formNode, "DisplayPagesAs"), "Steps", StringComparison.OrdinalIgnoreCase) ? "steps" : "tabs",
            SaveOptions = MapSaveOptions(formNode),
        };

        // Section/Block LogicalRefs are QBL keys scoped to their own owning Sections/Columns
        // map (not globally unique — same collision risk as Fields, see the note above the
        // relationship-qualification loop), so raw-ref-keyed !Ref targets in form rule actions
        // (below) can no longer be checked by simple containment once qualified. These maps
        // record the raw→qualified translation as each level is converted, so rule actions can
        // both validate "does this raw target actually exist on this form" and recover the
        // matching qualified ref to store on the PblFormRuleAction.
        var qualifiedSectionRefByRaw = new Dictionary<string, string>(StringComparer.Ordinal);
        var qualifiedBlockRefByRaw = new Dictionary<string, string>(StringComparer.Ordinal);
        var pageTargetByRaw = new Dictionary<string, PageTarget>(StringComparer.Ordinal);

        // QBL's Page tier has no PowerBase equivalent (PowerBase forms are Section→Block→Element,
        // confirmed no Page level) — flatten each Page's Sections into the form in document order.
        // Confirmed real data: a single form can carry two distinct sections with the identical
        // Title (e.g. two independently-added "Data Import details" sections) - Quickbase never
        // enforces section-name uniqueness, but PowerBase's DUPLICATE_FORM_SECTION_NAME check
        // does. Same class of issue as duplicate report/field names above - skip and flag rather
        // than hard-blocking the whole import.
        var seenSectionNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Pinned section(s) first, then each page's sections. Pages become real pages when there is more than one.
        foreach (var (pinnedRef, pinnedNode) in formNode.ChildMap("PinnedSection"))
        {
            var pinned = ConvertFormSection(pinnedRef, pinnedNode, qualifiedFormRef, fieldNameByRef, qualifiedBlockRefByRaw, issues);
            if (pinned is null) continue;
            pinned.IsPinned = true;
            seenSectionNames.Add(pinned.Name);
            form.Sections.Add(pinned);
            qualifiedSectionRefByRaw[pinnedRef] = pinned.LogicalRef;
        }

        var pageNodes = formNode.ChildMap("Pages").ToList();
        var multiPage = pageNodes.Count > 1;
        var pageOrder = 0;
        foreach (var (pageRef, pageNode) in pageNodes)
        {
            PblFormPage? page = null;
            if (multiPage)
            {
                page = new PblFormPage { LogicalRef = Qualify(qualifiedFormRef, pageRef), Heading = NullIfBlank(ResolveScalar(pageNode, "Name")) ?? InferFieldName(pageRef, null), DisplayOrder = pageOrder++ };
                form.Pages.Add(page);
            }
            var pageTarget = new PageTarget(page?.LogicalRef, []);
            pageTargetByRaw[pageRef] = pageTarget;

            foreach (var (sectionRef, sectionNode) in pageNode.ChildMap("Sections"))
            {
                var section = ConvertFormSection(sectionRef, sectionNode, qualifiedFormRef, fieldNameByRef, qualifiedBlockRefByRaw, issues);
                if (section is null)
                    continue;
                section.PageRef = page?.LogicalRef;

                var uniqueSectionName = NumberedName(seenSectionNames, section.Name);
                if (!string.Equals(uniqueSectionName, section.Name, StringComparison.Ordinal))
                {
                    issues.Add(Warning("QBL_DUPLICATE_FORM_SECTION_NAME", $"Section '{section.Name}' is already used on form '{form.Name}'; imported as '{uniqueSectionName}'.", sectionRef));
                    section.Name = uniqueSectionName;
                }

                form.Sections.Add(section);
                qualifiedSectionRefByRaw[sectionRef] = section.LogicalRef;
                pageTarget.SectionRefs.Add(section.LogicalRef);
            }
        }

        // Rule actions target a field's form ELEMENT (not the raw field) — build a lookup map
        // from the sections just converted so ConvertFormRule can resolve it without re-walking
        // the tree.
        var elementRefByFieldName = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var section in form.Sections)
        {
            foreach (var block in section.Blocks)
            {
                foreach (var element in block.Elements)
                {
                    if (element.FieldName is not null)
                        elementRefByFieldName[element.FieldName] = element.LogicalRef;
                }
            }
        }

        // Every element on the form (fields, static text, embedded reports), for rule actions that name one element.
        var formElementRefs = form.Sections.SelectMany(sec => sec.Blocks).SelectMany(b => b.Elements).Select(e => e.LogicalRef).ToHashSet(StringComparer.Ordinal);

        foreach (var (ruleRef, ruleNode) in formNode.ChildMap("Rules"))
        {
            var rule = ConvertFormRule(ruleRef, ruleNode, qualifiedFormRef, fieldNameByRef, roleNameByRef, fieldTypeByName, elementRefByFieldName, qualifiedSectionRefByRaw, qualifiedBlockRefByRaw, pageTargetByRaw, formElementRefs, issues);
            if (rule is not null)
                form.Rules.Add(rule);
        }

        // A field's own help text shows on every form unless the form's element overrides it; PowerBase keeps the form-level text only,
        // so the field's text becomes the element's text where the element has none.
        foreach (var element in form.Sections.SelectMany(sec => sec.Blocks).SelectMany(b => b.Elements))
            if (element.HelpTextOverride is null && element.FieldName is { } fn && fieldHelpByName.TryGetValue(fn, out var help))
                element.HelpTextOverride = help;

        return form;
    }

    /// <summary>A section needs 1–5 blocks — matches <c>SaveFormLayoutCommandValidator</c>'s own
    /// limit exactly, so an empty or over-full section is flagged here rather than failing at
    /// import time with a less specific error.</summary>
    private static PblFormSection? ConvertFormSection(
        string sectionRef,
        QblResourceNode sectionNode,
        string qualifiedFormRef,
        Dictionary<string, string> fieldNameByRef,
        Dictionary<string, string> qualifiedBlockRefByRaw,
        List<PblIssue> issues)
    {
        var title = ResolveScalar(sectionNode, "Title");
        var qualifiedSectionRef = Qualify(qualifiedFormRef, sectionRef);
        var section = new PblFormSection
        {
            LogicalRef = qualifiedSectionRef,
            Name = string.IsNullOrWhiteSpace(title) ? InferFieldName(sectionRef, null) : title,
            IsCollapsed = sectionNode.PropertyBool("IsCollapsedByDefault"),
            // A section the user never titled gets an inferred name ("Form V2 section 1"); don't display it.
            ShowHeading = !string.IsNullOrWhiteSpace(title),
            ShowDividers = sectionNode.Properties.ContainsKey("ShowColumnDividers") ? sectionNode.PropertyBool("ShowColumnDividers") : null,
        };

        foreach (var (columnRef, columnNode) in sectionNode.ChildMap("Columns"))
        {
            var block = ConvertFormBlock(columnRef, columnNode, qualifiedSectionRef, fieldNameByRef, issues);
            section.Blocks.Add(block);
            qualifiedBlockRefByRaw[columnRef] = block.LogicalRef;
            // Column keys repeat in every section ("FormV2Column_1"), so the bare key only reaches the last section's column.
            qualifiedBlockRefByRaw[ScopedColumnKey(sectionRef, columnRef)] = block.LogicalRef;
        }

        if (section.Blocks.Count == 0)
        {
            issues.Add(Warning("QBL_EMPTY_FORM_SECTION", $"Form section '{section.Name}' has no columns; skipped.", sectionRef));
            return null;
        }

        if (section.Blocks.Count > 5)
        {
            issues.Add(Warning("QBL_TOO_MANY_FORM_BLOCKS", $"Form section '{section.Name}' has {section.Blocks.Count} columns; PowerBase supports at most 5 — extra columns skipped.", sectionRef));
            section.Blocks = section.Blocks.Take(5).ToList();
        }

        return section;
    }

    private static string ScopedColumnKey(string sectionRef, string columnRef) => $"{sectionRef}/{columnRef}";

    private static PblFormBlock ConvertFormBlock(string columnRef, QblResourceNode columnNode, string qualifiedSectionRef, Dictionary<string, string> fieldNameByRef, List<PblIssue> issues)
    {
        var qualifiedColumnRef = Qualify(qualifiedSectionRef, columnRef);
        var block = new PblFormBlock
        {
            LogicalRef = qualifiedColumnRef,
            Heading = NullIfBlank(ResolveScalar(columnNode, "Title")),
            BackgroundColor = columnNode.PropertyBool("ShowBackgroundColor") ? NullIfBlank(ResolveScalar(columnNode, "BackgroundColor")) : null,
            Width = ParseColumnWidth(columnNode),
        };

        foreach (var (elementRef, elementNode) in columnNode.ChildMap("Elements"))
            block.Elements.AddRange(ConvertFormElements(elementRef, elementNode, qualifiedColumnRef, fieldNameByRef, issues));

        return block;
    }

    private static int? ParseColumnWidth(QblResourceNode columnNode)
    {
        if (!columnNode.Properties.TryGetValue("LayoutWidth", out var raw))
            return null;

        return raw switch
        {
            int i => i,
            long l => (int)l,
            string s when int.TryParse(s, out var parsed) => parsed,
            _ => null,
        };
    }

    /// <summary>QBL element nodes can nest arbitrarily via <c>QB::FormV2::Element::Group</c>
    /// (confirmed real shape: a Group carries no Properties of its own, only child Elements) —
    /// PowerBase has no grouping construct, so a Group's children are flattened into the
    /// containing block (every field still imports, only the visual grouping is lost).</summary>
    /// <summary>Quickbase never draws a field's box narrower than about this; a smaller pixel width (Supervisor Initials at "25px" next to a
    /// checkbox) shows as a box of this width there.</summary>
    private const int MIN_FIELD_WIDTH_PX = 115;

    /// <summary>Field elements with a pixel width below <see cref="MIN_FIELD_WIDTH_PX"/> get that width, as Quickbase shows them. A checkbox
    /// keeps its own width (a box needs no room); percentages are left alone.</summary>
    private static void ApplyMinimumFieldWidths(PblForm form, IReadOnlyDictionary<string, string> fieldTypeByName)
    {
        foreach (var element in form.Sections.SelectMany(s => s.Blocks).SelectMany(b => b.Elements)
                     .Where(e => e.ElementType == "Field" && e.FieldName is not null && !IsBooleanFieldType(fieldTypeByName.GetValueOrDefault(e.FieldName))))
        {
            if (element.ContentWidthMode == "custom" && element.ContentWidthUnit == "px" && element.ContentWidthValue is < MIN_FIELD_WIDTH_PX)
                element.ContentWidthValue = MIN_FIELD_WIDTH_PX;
            if (element.WidthMode == "Fixed" && element.WidthValue is < MIN_FIELD_WIDTH_PX && element.ContentWidthUnit != "%")
                element.WidthValue = MIN_FIELD_WIDTH_PX;
        }
    }

    /// <summary>Embedded report elements: the report link they filter by, as that link's ref on the form's table and the name PowerBase
    /// gives its field — a relationship's own link (when it has a name of its own) or a standalone one. A link whose name can't be told
    /// stays without a name; the import then falls back on the relationship between the two tables.</summary>
    private static void ResolveEmbeddedReportLinks(PblForm form, PblTable table, List<PblRelationship> relationships)
    {
        foreach (var element in form.Sections.SelectMany(s => s.Blocks).SelectMany(b => b.Elements)
                     .Where(e => e.ElementType == "Report" && e.EmbeddedReportLinkRef is not null && !e.EmbeddedReportLinkRef.Contains("::")))
        {
            var linkRef = Qualify(table.LogicalRef, element.EmbeddedReportLinkRef!);
            element.EmbeddedReportLinkRef = linkRef;
            var standalone = table.ReportLinks.FirstOrDefault(l => l.LogicalRef == linkRef);
            element.EmbeddedReportLinkName = standalone is not null
                ? (standalone.Label ?? standalone.Name).Trim()
                : NullIfBlank(relationships.FirstOrDefault(r => r.ReportLink?.LogicalRef == linkRef)?.ReportLink?.Label)?.Trim();
        }
    }

    private static List<PblFormElement> ConvertFormElements(string elementRef, QblResourceNode elementNode, string qualifiedParentRef, Dictionary<string, string> fieldNameByRef, List<PblIssue> issues, string? groupRef = null)
    {
        var qualifiedElementRef = Qualify(qualifiedParentRef, elementRef);
        var result = new List<PblFormElement>();

        switch (elementNode.Type)
        {
            case "QB::FormV2::Element::Field":
            {
                var fieldRef = elementNode.PropertyRef("Field")?["Field"];
                if (fieldRef is null || !fieldNameByRef.TryGetValue(fieldRef, out var fieldName))
                {
                    var missingFieldLabel = fieldRef is null ? "no field reference at all" : $"field '{InferFieldName(fieldRef, null)}'";
                    issues.Add(Warning("QBL_FORM_ELEMENT_FIELD_UNAVAILABLE", $"A field element on this form points to {missingFieldLabel}, which could not be found during import (it may be unsupported, deleted, or not converted). This form element was skipped — please verify the field exists and re-add it to the form after import if needed.", elementRef));
                    return result;
                }

                var (widthMode, widthValue) = ParseElementWidth(elementNode);
                var (contentWidthMode, contentWidthValue, contentWidthUnit) = ParseContentWidth(elementNode);
                var (showOnAdd, showOnEdit, showOnView) = ParseModesToShowIn(elementNode);

                result.Add(new PblFormElement
                {
                    LogicalRef = qualifiedElementRef,
                    ElementType = "Field",
                    FieldName = fieldName,
                    LabelMode = ElementLabelMode(elementNode),
                    CustomLabel = NullIfBlank(ResolveScalar(elementNode, "LabelOverride")),
                    ShowOnAdd = showOnAdd,
                    ShowOnEdit = showOnEdit,
                    ShowOnView = showOnView,
                    WidthMode = widthMode,
                    WidthValue = widthValue,
                    ContentWidthMode = contentWidthMode,
                    ContentWidthValue = contentWidthValue,
                    ContentWidthUnit = contentWidthUnit,
                    HelpTextOverride = NullIfBlank(ResolveScalar(elementNode, "HelpText")),
                    IsReadOnly = elementNode.PropertyBool("ForceReadOnlyOnForm"),
                    IsRequired = elementNode.PropertyBool("ForceRequireOnForm"),
                    DisplayAs = NullIfBlank(ResolveScalar(elementNode, "MultipleChoiceDisplayAs")),
                    GroupRef = groupRef,
                    // "Filter choices by" a report of the parent table: the dropdown offers only that report's records.
                    RecordPickerReportRef = elementNode.PropertyRef("FilterChoicesBy") is { } filterChoices
                        && filterChoices["Table"] is { } choicesTableRef && filterChoices["Report"] is { } choicesReportRef
                            ? Qualify(choicesTableRef, choicesReportRef)
                            : null,
                });
                return result;
            }
            case "QB::FormV2::Element::RichText":
            {
                // Direct match to PowerBase's StaticText element type. Inside a Quickbase group (a field next to a rich text block or an
                // empty "Spacer") it must stay in the group like every other member: left out, the field it sat with was left alone in a
                // group of one and the rich text became a separate element below it.
                var (textShowOnAdd, textShowOnEdit, textShowOnView) = ParseModesToShowIn(elementNode);
                var (textContentWidthMode, textContentWidthValue, textContentWidthUnit) = ParseContentWidth(elementNode);
                result.Add(new PblFormElement
                {
                    LogicalRef = qualifiedElementRef,
                    ElementType = "StaticText",
                    ElementContent = ResolveScalar(elementNode, "Content"),
                    // Quickbase names a rich text block through its label override ("Spacer", "Instructions"...); without it the block would be
                    // numbered "Text 5" in the designer.
                    Name = NullIfBlank(ResolveScalar(elementNode, "LabelOverride")),
                    ShowOnAdd = textShowOnAdd,
                    ShowOnEdit = textShowOnEdit,
                    ShowOnView = textShowOnView,
                    ContentWidthMode = textContentWidthMode,
                    ContentWidthValue = textContentWidthValue,
                    ContentWidthUnit = textContentWidthUnit,
                    GroupRef = groupRef,
                });
                return result;
            }
            case "QB::FormV2::Element::Group":
            {
                // PowerBase keeps grouped elements together through a shared group id.
                foreach (var (childRef, childNode) in elementNode.ChildMap("Elements"))
                    result.AddRange(ConvertFormElements(childRef, childNode, qualifiedElementRef, fieldNameByRef, issues, qualifiedElementRef));
                return result;
            }
            case "QB::FormV2::Element::Report":
            {
                var reportRefNode = elementNode.PropertyRef("Report");
                var reportTableRef = reportRefNode?["Table"];
                var reportRef = reportRefNode?["Report"];
                if (reportTableRef is null || reportRef is null)
                {
                    issues.Add(Warning("QBL_FORM_REPORT_ELEMENT_UNRESOLVED", "An embedded report element on this form could not be matched to any report in the source file; it was skipped. Please verify the report still exists in Quickbase and re-add it to the form after import if needed.", elementRef));
                    return result;
                }

                var (reportShowOnAdd, reportShowOnEdit, reportShowOnView) = ParseModesToShowIn(elementNode);
                // The report link that picks the related records. With none — no ReportLinkField, or one Quickbase lost (!BadRef "Referenced
                // field was deleted") — Quickbase shows "Do not filter for related records": every record of the report.
                // The link's own ref is qualified with the form's table once the form is converted (ResolveEmbeddedReportLinks).
                var linkFieldRef = elementNode.PropertyRef("ReportLinkField")?["Field"];
                var unfiltered = linkFieldRef is null;
                result.Add(new PblFormElement
                {
                    LogicalRef = qualifiedElementRef,
                    ElementType = "Report",
                    EmbeddedReportRef = Qualify(reportTableRef, reportRef),
                    EmbeddedReportTableRef = reportTableRef,
                    EmbeddedReportLinkRef = linkFieldRef,
                    EmbeddedReportUnfiltered = unfiltered,
                    LabelMode = ElementLabelMode(elementNode),
                    CustomLabel = NullIfBlank(ResolveScalar(elementNode, "LabelOverride")),
                    ShowOnAdd = reportShowOnAdd,
                    ShowOnEdit = reportShowOnEdit,
                    ShowOnView = reportShowOnView,
                    ShowToolbar = !elementNode.PropertyBool("HideToolbar"),
                    // Quickbase's add button lives in the toolbar: a hidden toolbar shows none, whatever AllowCreateRecords says.
                    // PowerBase shows its "New record" button on its own, so it is on only when Quickbase would show it.
                    AllowCreateRecords = !elementNode.PropertyBool("HideToolbar") && elementNode.PropertyBool("AllowCreateRecords", true),
                    OpenInSubForm = elementNode.PropertyBool("ShouldOpenInEmbedded", true),
                    GroupRef = groupRef,
                });
                return result;
            }
            default:
                issues.Add(Warning("QBL_UNKNOWN_FORM_ELEMENT_TYPE", $"Form element type '{elementNode.Type}' is not recognized by this import phase.", elementRef));
                return result;
        }
    }

    /// <summary>Quickbase save actions → PowerBase's save buttons. An empty list leaves PowerBase's default (all four) — never "no buttons".</summary>
    private static string? MapSaveOptions(QblResourceNode formNode)
    {
        if (!formNode.Properties.TryGetValue("AllowedSaveActions", out var raw) || raw is not IEnumerable<object?> list || raw is string)
            return null;

        var mapped = list.Select(x => x?.ToString() switch
        {
            "SaveAndNew" => "SaveNew",
            "SaveAndNext" => "SaveNext",
            "SaveAndKeepWorking" => "SaveKeepWorking",
            "SaveAndView" => "SaveView",
            _ => null,
        }).Where(x => x is not null).Distinct().ToList();

        return mapped.Count == 0 ? null : string.Join(",", mapped);
    }

    /// <summary>A Quickbase element width like "28%" (of the row) or "400px" becomes a custom width, which is what lets a group's members
    /// keep their different widths ("Default" stays automatic and shares the row equally with its neighbours).</summary>
    private static (string? Mode, int? Value, string? Unit) ParseContentWidth(QblResourceNode elementNode)
    {
        var raw = ResolveScalar(elementNode, "Width")?.Trim();
        if (string.IsNullOrEmpty(raw)) return (null, null, null);

        string? unit = raw.EndsWith('%') ? "%" : raw.EndsWith("px", StringComparison.OrdinalIgnoreCase) ? "px" : null;
        if (unit is null) return (null, null, null);

        var number = raw[..^unit.Length].Trim();
        return int.TryParse(number, out var value) && value > 0 ? ("custom", value, unit) : (null, null, null);
    }

    private static (string WidthMode, int? WidthValue) ParseElementWidth(QblResourceNode elementNode)
    {
        var raw = ResolveScalar(elementNode, "Width");
        if (string.IsNullOrWhiteSpace(raw) || string.Equals(raw, "Default", StringComparison.OrdinalIgnoreCase))
            return ("Auto", null);

        var numeric = raw.TrimEnd('p', 'x');
        return int.TryParse(numeric, out var value) ? ("Fixed", value) : ("Auto", null);
    }

    /// <summary>QBL's LabelMode value "Hidden" maps to PowerBase's "Hide" — the only name
    /// mismatch between the two vocabularies; Default/Custom match as-is.</summary>
    /// <summary>An element's label mode. A custom label left empty shows no label in Quickbase, so it is hidden: PowerBase would show the
    /// field's own name for a custom label with no text.</summary>
    private static string ElementLabelMode(QblResourceNode elementNode)
    {
        var mode = MapLabelMode(ResolveScalar(elementNode, "LabelMode"));
        return mode == "Custom" && string.IsNullOrWhiteSpace(ResolveScalar(elementNode, "LabelOverride")) ? "Hide" : mode;
    }

    private static string MapLabelMode(string? qblLabelMode) => qblLabelMode switch
    {
        "Hidden" => "Hide",
        "Custom" => "Custom",
        _ => "Default",
    };

    private static (bool ShowOnAdd, bool ShowOnEdit, bool ShowOnView) ParseModesToShowIn(QblResourceNode elementNode)
    {
        if (!elementNode.Properties.TryGetValue("ModesToShowIn", out var raw) || raw is not List<object?> modes)
            return (true, true, true);

        var set = modes.Select(m => m?.ToString()).Where(m => m is not null).ToHashSet(StringComparer.OrdinalIgnoreCase);
        return (set.Contains("Create"), set.Contains("Edit"), set.Contains("View"));
    }

    // ── Form Rules ────────────────────────────────────────────────────────────

    /// <summary>Confirmed real shape: a rule's conditions are always wrapped in exactly one
    /// top-level <c>Condition::Group</c> inside <c>When</c> (a plain list, not a ref-keyed map —
    /// unlike everything else this parser handles); that group's own <c>Properties.TrueWhen</c>
    /// becomes the rule's single ConditionLogic. <c>Actions</c> is a sibling list, same shape.</summary>
    private static PblFormRule? ConvertFormRule(
        string ruleRef,
        QblResourceNode ruleNode,
        string qualifiedFormRef,
        Dictionary<string, string> fieldNameByRef,
        Dictionary<string, string> roleNameByRef,
        IReadOnlyDictionary<string, string> fieldTypeByName,
        Dictionary<string, string> elementRefByFieldName,
        Dictionary<string, string> qualifiedSectionRefByRaw,
        Dictionary<string, string> qualifiedBlockRefByRaw,
        IReadOnlyDictionary<string, PageTarget> pageTargetByRaw,
        IReadOnlySet<string> formElementRefs,
        List<PblIssue> issues)
    {
        var name = ResolveScalar(ruleNode, "Name") ?? ruleRef;

        var runTrigger = MapRunTrigger(ResolveScalar(ruleNode, "RunOn"));
        if (runTrigger is null)
        {
            issues.Add(Warning("QBL_UNSUPPORTED_FORM_RULE_TRIGGER", $"Form rule '{name}' uses a RunOn value with no PowerBase equivalent; skipped.", ruleRef));
            return null;
        }

        var rule = new PblFormRule
        {
            LogicalRef = Qualify(qualifiedFormRef, ruleRef),
            Name = name,
            Description = NullIfBlank(ResolveScalar(ruleNode, "Description")),
            IsActive = !ruleNode.PropertyBool("Disabled"),
            RunTrigger = runTrigger,
        };

        if (!ruleNode.Children.TryGetValue("When", out var whenRaw) || whenRaw is not List<object?> whenList || whenList.Count == 0)
        {
            issues.Add(Warning("QBL_FORM_RULE_MISSING_CONDITIONS", $"Form rule '{name}' has no conditions; skipped.", ruleRef));
            return null;
        }

        // The usual shape is one top-level Group. A rule can also list its conditions directly (a single formula condition is the common
        // case — the "Prevent Save" / "Warning" rules); several listed conditions must all hold, so they are an All group.
        RuleGroup tree;
        if (whenList.Count == 1 && whenList[0] is QblResourceNode topGroup && IsType(topGroup, GROUP_CONDITION))
            tree = ReadRuleGroup(topGroup);
        else if (whenList.All(w => w is QblResourceNode))
        {
            tree = new RuleGroup { Logic = "all" };
            foreach (var item in whenList.Cast<QblResourceNode>())
                tree.Items.Add(IsType(item, GROUP_CONDITION) ? ReadRuleGroup(item) : item);
        }
        else
        {
            issues.Add(Warning("QBL_UNSUPPORTED_FORM_RULE_CONDITION_STRUCTURE", $"Form rule '{name}' has a condition structure with no PowerBase equivalent; skipped.", ruleRef));
            return null;
        }

        // The conditions are a tree: nested groups with their own All/Any. A nested group with the same logic as its parent (or a single
        // member) is the same thing as listing its conditions in the parent, so it is flattened. A genuinely mixed tree (an OR inside an AND…)
        // and a formula condition next to other conditions cannot be written as PowerBase's flat list, so they become the rule's
        // formula (PowerBase's expression mode), built from the same conditions.
        rule.ConditionLogic = tree.Logic;

        var flat = TryFlatten(tree, out var leaves);
        var soleFormula = flat && leaves.Count == 1 && IsType(leaves[0], FORMULA_CONDITION);
        var onlyFieldOrRole = flat && leaves.All(l => IsType(l, FIELD_CONDITION) || IsType(l, ROLE_CONDITION) || IsType(l, DAYS_AGO_CONDITION) || IsType(l, RELATIVE_CONDITION) || IsType(l, RANGE_CONDITION));
        var hasUnexpressibleLeaf = flat && leaves.Any(l => !IsType(l, FIELD_CONDITION) && !IsType(l, ROLE_CONDITION) && !IsType(l, FORMULA_CONDITION)
            && !IsType(l, DAYS_AGO_CONDITION) && !IsType(l, RELATIVE_CONDITION) && !IsType(l, RANGE_CONDITION));

        if (soleFormula)
        {
            var formula = ResolveScalar(leaves[0], "Formula");
            if (string.IsNullOrWhiteSpace(formula))
            {
                issues.Add(Warning("QBL_FORM_RULE_EMPTY_FORMULA_CONDITION", $"Form rule '{name}' has an empty formula condition; skipped.", ruleRef));
                return null;
            }

            rule.IsExpressionMode = true;
            rule.ExpressionText = formula;
        }
        else if (flat && (onlyFieldOrRole || hasUnexpressibleLeaf))
        {
            // A flat list: convert each condition; one with no PowerBase operator (days ago, relative date, range…) is reported.
            var order = 0;
            var issuesBefore = issues.Count;
            var dropped = false;
            foreach (var conditionNode in leaves)
            {
                var condition = ConvertFormRuleCondition(conditionNode, fieldNameByRef, roleNameByRef, fieldTypeByName, order, name, ruleRef, issues);
                if (condition is null)
                {
                    dropped = true;
                    continue;
                }

                rule.Conditions.Add(condition);
                order++;
            }

            // Comparisons the condition list has no operator for (Before / After / HasTrueValue …) can still be written as the rule's
            // formula. A role condition cannot, so those rules keep the list.
            if (dropped && BuildRuleExpression(tree, fieldNameByRef, roleNameByRef, fieldTypeByName, out _) is { } asFormula)
            {
                issues.RemoveRange(issuesBefore, issues.Count - issuesBefore);
                rule.Conditions.Clear();
                rule.IsExpressionMode = true;
                rule.ExpressionText = asFormula;
            }
            else if (rule.Conditions.Count == 0)
            {
                issues.Add(Warning("QBL_FORM_RULE_NO_SUPPORTED_CONDITIONS", $"Form rule '{name}' has no conditions PowerBase can represent; skipped.", ruleRef));
                return null;
            }
        }
        else if (TryConvertNestedGroups(tree, rule, fieldNameByRef, roleNameByRef, fieldTypeByName, name, ruleRef, issues))
        {
            // Nested groups with their own All/Any, at most two levels below the top: kept as condition subsets.
        }
        else
        {
            var expression = BuildRuleExpression(tree, fieldNameByRef, roleNameByRef, fieldTypeByName, out var problem);
            if (expression is null)
            {
                issues.Add(Warning("QBL_UNSUPPORTED_FORM_RULE_CONDITION_STRUCTURE", $"Form rule '{name}' has a condition structure with no PowerBase equivalent ({problem}); skipped.", ruleRef));
                return null;
            }

            rule.IsExpressionMode = true;
            rule.ExpressionText = expression;
        }

        var actionsRaw = ruleNode.Children.TryGetValue("Actions", out var a) && a is List<object?> actionsList ? actionsList : [];
        var actionOrder = 0;
        foreach (var actionRaw in actionsRaw)
        {
            if (actionRaw is not QblResourceNode actionNode)
                continue;

            // A page target: the page itself on a multi-page form, otherwise (PowerBase has no page tier on a single-page form) each
            // section of that page.
            if (PageTargetActions(actionNode, pageTargetByRaw) is { } pageActions)
            {
                foreach (var pageAction in pageActions)
                {
                    pageAction.DisplayOrder = actionOrder++;
                    rule.Actions.Add(pageAction);
                }
                continue;
            }

            var action = ConvertFormRuleAction(actionNode, fieldNameByRef, fieldTypeByName, elementRefByFieldName, qualifiedSectionRefByRaw, qualifiedBlockRefByRaw, formElementRefs, actionOrder, name, ruleRef, issues);
            if (action is null)
                continue;

            // Quickbase's "Run change actions when a condition changes from false to true" is one tick for the whole rule; PowerBase
            // keeps it on each Change value action.
            if (action.ActionType == "ChangeValue")
                action.RunOnceOnActivation = ruleNode.PropertyBool("FireOnlyOnChange");

            rule.Actions.Add(action);
            actionOrder++;
        }

        if (rule.Actions.Count == 0)
        {
            issues.Add(Warning("QBL_FORM_RULE_NO_SUPPORTED_ACTIONS", $"Form rule '{name}' has no actions PowerBase can represent; skipped.", ruleRef));
            return null;
        }

        return rule;
    }

    private const string GROUP_CONDITION = "QB::FormV2::Rule::Condition::Group";
    private const string FIELD_CONDITION = "QB::FormV2::Rule::Condition::Field";
    private const string ROLE_CONDITION = "QB::FormV2::Rule::Condition::Role";
    private const string FORMULA_CONDITION = "QB::FormV2::Rule::Condition::FormulaIsTrue";
    private const string DAYS_AGO_CONDITION = "QB::FormV2::Rule::Condition::DaysAgo";
    private const string RELATIVE_CONDITION = "QB::FormV2::Rule::Condition::Relative";
    private const string RANGE_CONDITION = "QB::FormV2::Rule::Condition::Range";

    /// <summary>Quickbase's type names are compared without regard to case: the file spells "MakeReadonly" where the documentation says "MakeReadOnly".</summary>
    private static bool IsType(QblResourceNode node, string type) => string.Equals(node.Type, type, StringComparison.OrdinalIgnoreCase);

    private static string? MapRunTrigger(string? qblRunOn) => RunTriggers.GetValueOrDefault(qblRunOn ?? "");

    private static readonly Dictionary<string, string> RunTriggers = new(StringComparer.OrdinalIgnoreCase)
    {
        ["RecordOpenForEdit"] = "EditOrAdd",
        ["RecordSave"] = "Save",
        ["RecordSaveAfterValidating"] = "SaveAfterValidating",
        ["RecordOpenSaveOrChange"] = "AnyChange",
    };

    // ── Rule condition tree ─────────────────────────────────────────────────

    private sealed class RuleGroup
    {
        public string Logic { get; init; } = "all";
        public List<object> Items { get; } = [];   // RuleGroup | QblResourceNode (a leaf condition)
    }

    private static RuleGroup ReadRuleGroup(QblResourceNode group)
    {
        var result = new RuleGroup { Logic = string.Equals(ResolveScalar(group, "TrueWhen"), "Any", StringComparison.OrdinalIgnoreCase) ? "any" : "all" };
        if (!group.Children.TryGetValue("When", out var raw) || raw is not List<object?> list)
            return result;

        foreach (var item in list)
        {
            if (item is not QblResourceNode node) continue;
            if (IsType(node, GROUP_CONDITION)) result.Items.Add(ReadRuleGroup(node));
            else result.Items.Add(node);
        }
        return result;
    }

    /// <summary>The same tree with every group that adds nothing merged into its parent: an empty group goes, a group with one
    /// member or with its parent's All/Any is listed in the parent. A top level that is one group becomes that group.</summary>
    private static RuleGroup SimplifyRuleGroup(RuleGroup group)
    {
        var result = new RuleGroup { Logic = group.Logic };
        foreach (var item in group.Items) AddSimplified(result, item);
        while (result.Items.Count == 1 && result.Items[0] is RuleGroup only)
            result = only;
        return result;

        static void AddSimplified(RuleGroup into, object item)
        {
            if (item is not RuleGroup sub)
            {
                into.Items.Add(item);
                return;
            }
            var simple = SimplifyRuleGroup(sub);
            if (simple.Items.Count == 0) return;
            if (simple.Items.Count == 1 || simple.Logic == into.Logic)
            {
                foreach (var inner in simple.Items) AddSimplified(into, inner);
                return;
            }
            into.Items.Add(simple);
        }
    }

    private static int RuleGroupDepth(RuleGroup group) =>
        1 + group.Items.OfType<RuleGroup>().Select(RuleGroupDepth).DefaultIfEmpty(0).Max();

    /// <summary>A mixed All/Any tree as condition subsets, like Quickbase's "and any of these conditions are true": at most two levels
    /// below the top-level list, every condition one the list can hold (no formula condition). False leaves the rule untouched,
    /// so the caller writes it as a formula instead.</summary>
    private static bool TryConvertNestedGroups(
        RuleGroup tree,
        PblFormRule rule,
        Dictionary<string, string> fieldNameByRef,
        Dictionary<string, string> roleNameByRef,
        IReadOnlyDictionary<string, string> fieldTypeByName,
        string name,
        string ruleRef,
        List<PblIssue> issues)
    {
        var root = SimplifyRuleGroup(tree);
        if (RuleGroupDepth(root) > FormRuleConditionTree.MaxDepth)
            return false;

        var conditions = new List<PblFormRuleCondition>();
        var groups = new List<PblFormRuleConditionGroup>();
        var scratch = new List<PblIssue>();
        if (!AddGroupItems(root, null))
            return false;

        rule.ConditionLogic = root.Logic;
        rule.Conditions.AddRange(conditions);
        rule.ConditionGroups.AddRange(groups);
        issues.AddRange(scratch);
        return true;

        bool AddGroupItems(RuleGroup group, string? key)
        {
            var order = 0;
            foreach (var item in group.Items)
            {
                if (item is RuleGroup sub)
                {
                    var subKey = $"g{groups.Count + 1}";
                    groups.Add(new PblFormRuleConditionGroup { Key = subKey, ParentKey = key, Logic = sub.Logic, DisplayOrder = order++ });
                    if (!AddGroupItems(sub, subKey)) return false;
                    continue;
                }

                var leaf = (QblResourceNode)item;
                if (!IsType(leaf, FIELD_CONDITION) && !IsType(leaf, ROLE_CONDITION) && !IsType(leaf, DAYS_AGO_CONDITION)
                    && !IsType(leaf, RELATIVE_CONDITION) && !IsType(leaf, RANGE_CONDITION))
                    return false;
                // A condition the list has no operator for makes the whole rule a formula, as for a flat list.
                var condition = ConvertFormRuleCondition(leaf, fieldNameByRef, roleNameByRef, fieldTypeByName, order, name, ruleRef, scratch);
                if (condition is null) return false;
                condition.GroupKey = key;
                conditions.Add(condition);
                order++;
            }
            return true;
        }
    }

    /// <summary>True when every nested group can be merged into its parent (same All/Any, or a single member).</summary>
    private static bool TryFlatten(RuleGroup group, out List<QblResourceNode> leaves)
    {
        leaves = [];
        foreach (var item in group.Items)
        {
            if (item is QblResourceNode leaf) { leaves.Add(leaf); continue; }

            var sub = (RuleGroup)item;
            if (sub.Items.Count == 0) continue;
            if (sub.Items.Count > 1 && sub.Logic != group.Logic) return false;
            if (!TryFlatten(sub, out var inner)) return false;
            leaves.AddRange(inner);
        }
        return true;
    }

    private static IReadOnlyDictionary<string, string> FieldHelpByName(PblTable table) =>
        table.Fields.Where(f => !string.IsNullOrWhiteSpace(f.HelpText)).ToDictionary(f => f.Name, f => f.HelpText!, StringComparer.OrdinalIgnoreCase);

    /// <summary>The value type of each of PowerBase's built-in fields, which are not in a table's own field list.</summary>
    private static readonly IReadOnlyDictionary<string, string> SystemFieldValueTypes = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
    {
        ["Record ID#"] = "Number",
        ["Date Created"] = "DateTime",
        ["Date Modified"] = "DateTime",
        ["Record Owner"] = "User",
        ["Last Modified By"] = "User",
    };

    private static IReadOnlyDictionary<string, string> FieldTypesByName(PblTable table, IReadOnlyList<PblTable> tables, IReadOnlyList<PblRelationship> relationships)
    {
        // Built-in fields first, so a rule on "Date Created" compares dates; the table's own fields come after.
        var map = new Dictionary<string, string>(SystemFieldValueTypes, StringComparer.OrdinalIgnoreCase);
        foreach (var f in table.Fields)
        {
            map[f.Name] = RuleValueTypeOf(f);
        }

        // The reference, lookup and summary fields a relationship adds to this table: a rule's condition on one is written for the type it shows.
        foreach (var rel in relationships.Where(r => r.ChildTableRef == table.LogicalRef))
        {
            map[rel.ReferenceFieldName] = "Reference";
            foreach (var lookup in rel.Lookups)
                if (TypeOfFieldIn(rel.ParentTableRef, lookup.SourceFieldName, tables, relationships, 0) is { } lookupType)
                    map[lookup.Name] = lookupType;
        }
        foreach (var rel in relationships.Where(r => r.ParentTableRef == table.LogicalRef))
            foreach (var summary in rel.Summaries)
            {
                var summaryType = summary.Function switch
                {
                    "Count" or "DistinctCount" => "Number",
                    "Exists" => "Boolean",
                    "CombinedText" => "Text",
                    _ => summary.TargetFieldName is null ? null : TypeOfFieldIn(rel.ChildTableRef, summary.TargetFieldName, tables, relationships, 0),
                };
                if (summaryType is not null) map[summary.Name] = summaryType == "Reference" ? "Number" : summaryType;
            }
        return map;
    }

    /// <summary>The type of value a field holds, as rule conditions compare it: a formula as its result type (a generic Formula's
    /// ResultType, or the X of Formula_X — so a date formula is a "Date", not "Formula_Date"), anything else as its own type code.</summary>
    private static string RuleValueTypeOf(PblField field)
    {
        if (string.Equals(field.TypeCode, "Formula", StringComparison.OrdinalIgnoreCase)) return field.ResultType ?? "Text";
        return field.TypeCode.StartsWith("Formula_", StringComparison.OrdinalIgnoreCase) ? field.TypeCode["Formula_".Length..] : field.TypeCode;
    }

    /// <summary>The type of a field on a table as a rule condition sees it, following lookups of lookups; null when unknown.</summary>
    private static string? TypeOfFieldIn(string tableRef, string fieldName, IReadOnlyList<PblTable> tables, IReadOnlyList<PblRelationship> relationships, int depth)
    {
        if (depth > 6) return null;
        var table = tables.FirstOrDefault(t => t.LogicalRef == tableRef);
        if (table is null) return null;
        if (table.Fields.FirstOrDefault(f => string.Equals(f.Name, fieldName, StringComparison.OrdinalIgnoreCase)) is { } field)
            return RuleValueTypeOf(field);
        if (SystemFieldValueTypes.TryGetValue(fieldName, out var systemType))
            return systemType;
        foreach (var rel in relationships)
        {
            if (rel.ChildTableRef == tableRef)
            {
                if (string.Equals(rel.ReferenceFieldName, fieldName, StringComparison.OrdinalIgnoreCase)) return "Reference";
                if (rel.Lookups.FirstOrDefault(l => string.Equals(l.Name, fieldName, StringComparison.OrdinalIgnoreCase)) is { } lookup)
                    return TypeOfFieldIn(rel.ParentTableRef, lookup.SourceFieldName, tables, relationships, depth + 1);
            }
            if (rel.ParentTableRef == tableRef && rel.Summaries.FirstOrDefault(s => string.Equals(s.Name, fieldName, StringComparison.OrdinalIgnoreCase)) is { } summary)
                return summary.Function switch
                {
                    "Count" or "DistinctCount" => "Number",
                    "Exists" => "Boolean",
                    "CombinedText" => "Text",
                    _ => summary.TargetFieldName is null ? null : TypeOfFieldIn(rel.ChildTableRef, summary.TargetFieldName, tables, relationships, depth + 1) is { } t ? (t == "Reference" ? "Number" : t) : null,
                };
        }
        return null;
    }

    /// <summary>The whole condition tree as one PowerBase formula (expression mode). Returns null, with the reason, when a part of it has no
    /// formula form — a role condition, an unknown comparison, a value that cannot be written as a literal for the field's type.</summary>
    private static string? BuildRuleExpression(RuleGroup group, Dictionary<string, string> fieldNameByRef, Dictionary<string, string> roleNameByRef, IReadOnlyDictionary<string, string> fieldTypeByName, out string? problem)
    {
        problem = null;
        var parts = new List<string>();
        foreach (var item in group.Items)
        {
            string? part;
            if (item is RuleGroup sub)
            {
                if (sub.Items.Count == 0) continue;
                part = BuildRuleExpression(sub, fieldNameByRef, roleNameByRef, fieldTypeByName, out problem);
                if (part is null) return null;
                part = "(" + part + ")";
            }
            else
            {
                part = RuleLeafExpression((QblResourceNode)item, fieldNameByRef, roleNameByRef, fieldTypeByName, out problem);
                if (part is null) return null;
            }
            parts.Add(part);
        }

        if (parts.Count == 0) { problem = "no conditions"; return null; }
        return string.Join(group.Logic == "any" ? " or " : " and ", parts);
    }

    private static string? RuleLeafExpression(QblResourceNode node, Dictionary<string, string> fieldNameByRef, Dictionary<string, string> roleNameByRef, IReadOnlyDictionary<string, string> fieldTypeByName, out string? problem)
    {
        problem = null;
        if (IsType(node, FORMULA_CONDITION))
        {
            var formula = ResolveScalar(node, "Formula");
            if (string.IsNullOrWhiteSpace(formula)) { problem = "an empty formula condition"; return null; }
            return "(" + formula.Trim() + ")";
        }
        if (IsType(node, ROLE_CONDITION))
        {
            // The current user's roles joined with ";" on both ends, so "Admin" cannot match inside "Administrator".
            var roleRef = node.PropertyRef("Role")?["Role"];
            var roleComparison = ResolveScalar(node, "Comparison");
            if (roleRef is null || !roleNameByRef.TryGetValue(roleRef, out var roleName) || roleComparison is not ("IsInRole" or "IsNotInRole"))
            {
                problem = "a role that was not imported";
                return null;
            }
            if (roleName.Contains('"') || roleName.Contains(';')) { problem = "a role name with a quote or semicolon"; return null; }
            var hasRole = $"Contains(\";\" & Join(UserRoles(\"Name\"), \";\") & \";\", \";{roleName};\")";
            return roleComparison == "IsInRole" ? $"({hasRole})" : $"(not {hasRole})";
        }
        if (IsType(node, DAYS_AGO_CONDITION) || IsType(node, RELATIVE_CONDITION) || IsType(node, RANGE_CONDITION))
            return DateConditionExpression(node, fieldNameByRef, fieldTypeByName, out problem);
        if (!IsType(node, FIELD_CONDITION)) { problem = $"condition type '{node.Type}'"; return null; }

        var fieldRef = node.PropertyRef("Field")?["Field"];
        if (fieldRef is null || !fieldNameByRef.TryGetValue(fieldRef, out var fieldName)) { problem = "a field that was not created"; return null; }
        var comparison = ResolveScalar(node, "Comparison") ?? "";
        var value = ResolveScalar(node, "Value") ?? "";
        if (value.Contains('"')) { problem = "a value containing a double quote"; return null; }

        fieldTypeByName.TryGetValue(fieldName, out var type);
        var f = $"[{fieldName}]";
        var kind = type switch
        {
            "Number" or "Currency" or "Percent" or "Rating" => "number",
            "Boolean" or "Bool" => "bool",
            "Date" => "date",
            // A Date & Time (a date-time field, formula or lookup) compared with a day is compared by its day, as Quickbase
            // does: ToDate([f]) against ToDate("…") — never as text, which orders "10/1" before "9/30".
            "DateTime" => "datetime",
            // A time of day is compared as a time ("3:00 PM" is after "7:00 AM"), never as text, where "15:00:00" sorts before "7:00 AM".
            "Time" => "time",
            "Text" or "TextMultiLine" or "RichText" or "SingleSelect" or "Email" or "Phone" or "Url" => "text",
            _ => "other",
        };

        string? Literal()
        {
            switch (kind)
            {
                case "number":
                    return double.TryParse(value, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out _) ? value : null;
                case "bool":
                    return value.ToLowerInvariant() switch { "true" or "1" or "checked" => "true", "false" or "0" or "unchecked" or "" => "false", _ => null };
                case "date" or "datetime":
                    return DateTime.TryParse(value, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var d)
                        ? $"ToDate(\"{d:yyyy-MM-dd}\")"
                        : null;
                case "time":
                    // Kept as Quickbase wrote it ("7:00 AM"); ToTimeOfDay reads AM/PM and 24-hour text alike.
                    return DateTime.TryParseExact(value.Trim(), TimeLiteralFormats, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out _)
                        ? $"ToTimeOfDay(\"{value.Trim()}\")"
                        : null;
                default:
                    return $"\"{value}\"";
            }
        }

        // For anything but a known number/date/checkbox field the comparison is made on the text of the value, which compiles for every type —
        // except against another field, whose own type the comparison needs.
        var comparesWithField = node.PropertyRef("Value")?["Field"] is not null;
        var lhs = kind == "other" && !comparesWithField ? $"ToText({f})" : f;

        // Compared with another field: its value, not a literal.
        var otherFieldRef = node.PropertyRef("Value")?["Field"];
        string? otherName = null;
        var otherField = otherFieldRef is not null && fieldNameByRef.TryGetValue(otherFieldRef, out otherName) ? $"[{otherName}]" : null;
        var otherType = otherName is not null ? fieldTypeByName.GetValueOrDefault(otherName) : null;

        // A date-time against a day (a literal, or a Date field): both sides by their day. Two date-times stay as they are.
        if (kind == "datetime" && (!comparesWithField || otherType == "Date")) lhs = $"ToDate({f})";
        if (kind == "date" && otherField is not null && otherType == "DateTime") otherField = $"ToDate({otherField})";

        string Compare(string symbol)
        {
            var lit = otherField ?? Literal();
            return lit is null ? "" : $"{lhs} {symbol} {lit}";
        }

        var isTextLike = kind is "text" or "other";
        string? result = comparison.ToLowerInvariant() switch
        {
            // No value to compare with: the test is whether the field is blank (for a checkbox, "no value" is not a blank).
            "isequalto" => value.Length == 0 && !comparesWithField && kind != "bool" ? $"ToText({f}) = \"\"" : Compare("="),
            "isnotequalto" => value.Length == 0 && !comparesWithField && kind != "bool" ? $"ToText({f}) <> \"\"" : Compare("<>"),
            "contains" or "includes" => $"Contains(ToText({f}), \"{value}\")",
            "doesnotcontain" or "doesnotinclude" => $"not Contains(ToText({f}), \"{value}\")",
            "isgreaterthan" or "after" => Compare(">"),
            "isgreaterthanorequalto" or "onorafter" => Compare(">="),
            "islessthan" or "before" => Compare("<"),
            "islessthanorequalto" or "onorbefore" => Compare("<="),
            // A checkbox is tested as it is; any other field "has a true value" when it holds something.
            "hastruevalue" => kind == "bool" ? $"{f} = true" : $"ToText({f}) <> \"\"",
            "doesnothavetruevalue" => kind == "bool" ? $"{f} = false" : $"ToText({f}) = \"\"",
            "isempty" => $"ToText({f}) = \"\"",
            "isnotempty" => $"ToText({f}) <> \"\"",
            _ => null,
        };

        if (string.IsNullOrEmpty(result))
        {
            problem = $"comparison '{comparison}' on field '{fieldName}'";
            return null;
        }
        return "(" + result + ")";
    }

    /// <summary>A days-ago / relative-to-today / during-this-period condition as part of a rule formula (used when the rule also holds
    /// a condition the list cannot take).</summary>
    private static string? DateConditionExpression(QblResourceNode node, Dictionary<string, string> fieldNameByRef, IReadOnlyDictionary<string, string> fieldTypeByName, out string? problem)
    {
        problem = null;
        var fieldRef = node.PropertyRef("Field")?["Field"];
        if (fieldRef is null || !fieldNameByRef.TryGetValue(fieldRef, out var fieldName)) { problem = "a field that was not created"; return null; }
        fieldTypeByName.TryGetValue(fieldName, out var type);
        var date = type == "Date" ? $"[{fieldName}]" : $"ToDate([{fieldName}])";
        var comparison = ResolveScalar(node, "Comparison") ?? "";

        if (IsType(node, RANGE_CONDITION))
        {
            var (first, last) = ResolveScalar(node, "TimeFrame")?.ToLowerInvariant() switch
            {
                "week" => ("FirstDayOfWeek(Today())", "LastDayOfWeek(Today())"),
                "month" => ("FirstDayOfMonth(Today())", "LastDayOfMonth(Today())"),
                "year" => ("FirstDayOfYear(Today())", "LastDayOfYear(Today())"),
                "day" => ("Today()", "Today()"),
                _ => ((string?)null, (string?)null),
            };
            if (first is null || !string.Equals(ResolveScalar(node, "RelativeTo"), "This", StringComparison.OrdinalIgnoreCase)
                || comparison is not ("IsDuring" or "IsNotDuring"))
            {
                problem = $"comparison '{comparison}' on field '{fieldName}'";
                return null;
            }
            var inRange = $"({date} >= {first} and {date} <= {last})";
            return comparison == "IsDuring" ? inRange : $"(not {inRange})";
        }

        string? anchor;
        if (IsType(node, DAYS_AGO_CONDITION))
        {
            anchor = int.TryParse(ResolveScalar(node, "DaysAgo"), out var days)
                ? $"DateAdd(Today(), \"days\", {(-days).ToString(System.Globalization.CultureInfo.InvariantCulture)})"
                : null;
        }
        else
        {
            anchor = ResolveScalar(node, "RelativeTo")?.ToLowerInvariant() switch
            {
                "today" => "Today()",
                "yesterday" => "DateAdd(Today(), \"days\", -1)",
                "tomorrow" => "DateAdd(Today(), \"days\", 1)",
                _ => null,
            };
        }
        var symbol = comparison.ToLowerInvariant() switch
        {
            "before" => "<", "after" => ">", "onorbefore" => "<=", "onorafter" => ">=", "isequalto" => "=", "isnotequalto" => "<>", _ => null,
        };
        if (anchor is null || symbol is null)
        {
            problem = $"comparison '{comparison}' on field '{fieldName}'";
            return null;
        }
        return $"({date} {symbol} {anchor})";
    }

    /// <summary>Only <c>QB::FormV2::Rule::Condition::Field</c> maps to PowerBase — confirmed
    /// real occurrences of <c>Condition::Role</c> (e.g. "IsInRole") have no equivalent, since
    /// PowerBase's real operator vocabulary (below) has no role-membership or date-relative
    /// operators at all.</summary>
    private static PblFormRuleCondition? ConvertFormRuleCondition(
        QblResourceNode conditionNode, Dictionary<string, string> fieldNameByRef, Dictionary<string, string> roleNameByRef, IReadOnlyDictionary<string, string> fieldTypeByName, int order, string ruleName, string ruleRef, List<PblIssue> issues)
    {
        if (IsType(conditionNode, ROLE_CONDITION))
        {
            var roleRef = conditionNode.PropertyRef("Role")?["Role"];
            var comparison = ResolveScalar(conditionNode, "Comparison");
            if (roleRef is null || !roleNameByRef.TryGetValue(roleRef, out var roleName) || comparison is not ("IsInRole" or "IsNotInRole"))
            {
                issues.Add(Warning("QBL_FORM_RULE_ROLE_CONDITION_UNRESOLVED", $"Form rule '{ruleName}' has a role condition that cannot be resolved; skipped.", ruleRef));
                return null;
            }

            return new PblFormRuleCondition { Kind = "role", Operator = comparison == "IsInRole" ? "includes" : "notIncludes", Value = roleName, DisplayOrder = order };
        }

        if (!IsType(conditionNode, FIELD_CONDITION) && !IsType(conditionNode, DAYS_AGO_CONDITION) && !IsType(conditionNode, RELATIVE_CONDITION) && !IsType(conditionNode, RANGE_CONDITION))
        {
            issues.Add(Warning("QBL_UNSUPPORTED_FORM_RULE_CONDITION", $"Form rule '{ruleName}' uses condition type '{conditionNode.Type}', which has no PowerBase equivalent.", ruleRef));
            return null;
        }

        var fieldRef = conditionNode.PropertyRef("Field")?["Field"];
        if (fieldRef is null || !fieldNameByRef.TryGetValue(fieldRef, out var fieldName))
        {
            var missingConditionField = fieldRef is null ? "no field reference at all" : $"field '{InferFieldName(fieldRef, null)}'";
            issues.Add(Warning("QBL_FORM_RULE_CONDITION_FIELD_UNAVAILABLE", $"Form rule '{ruleName}' has a condition that checks {missingConditionField}, which could not be found during import. Please verify that field exists in the source data; this rule was skipped.", ruleRef));
            return null;
        }

        var qblComparison = ResolveScalar(conditionNode, "Comparison");
        var value = ResolveScalar(conditionNode, "Value");
        string? valueType = null, valueFieldName = null;
        string? op;

        if (IsType(conditionNode, DAYS_AGO_CONDITION))
        {
            // "Before 365 days ago": PowerBase compares with the date that many days back (or ahead, for a negative count).
            op = DateComparisonOperators.GetValueOrDefault(qblComparison ?? "");
            if (op is not null && int.TryParse(ResolveScalar(conditionNode, "DaysAgo"), out var daysAgo))
            {
                valueType = daysAgo >= 0 ? "pastDays" : "futureDays";
                value = Math.Abs(daysAgo).ToString(System.Globalization.CultureInfo.InvariantCulture);
            }
            else op = null;
        }
        else if (IsType(conditionNode, RELATIVE_CONDITION))
        {
            op = DateComparisonOperators.GetValueOrDefault(qblComparison ?? "") ?? (string.Equals(qblComparison, "IsEqualTo", StringComparison.OrdinalIgnoreCase) ? "eq" : null);
            valueType = ResolveScalar(conditionNode, "RelativeTo")?.ToLowerInvariant() switch { "today" => "today", "yesterday" => "yesterday", "tomorrow" => "tomorrow", _ => null };
            value = null;
            if (valueType is null) op = null;
        }
        else if (IsType(conditionNode, RANGE_CONDITION))
        {
            // "is during this week / month": PowerBase's own "during" comparison, counted from the current period.
            op = qblComparison switch { "IsDuring" => "during", "IsNotDuring" => "notDuring", _ => null };
            var unit = ResolveScalar(conditionNode, "TimeFrame")?.ToLowerInvariant();
            if (op is not null && string.Equals(ResolveScalar(conditionNode, "RelativeTo"), "This", StringComparison.OrdinalIgnoreCase) && unit is "day" or "week" or "month" or "quarter" or "year")
            {
                valueType = "duringCurrent";
                value = "1:" + unit;
            }
            else op = null;
        }
        else
        {
            // Compared with another field's live value (a reference, not a literal).
            if (conditionNode.PropertyRef("Value")?["Field"] is { } valueFieldRef && fieldNameByRef.TryGetValue(valueFieldRef, out var otherName))
            {
                valueType = "field";
                valueFieldName = otherName;
                value = null;
            }
            op = MapComparisonOperator(qblComparison);
            var fieldValueType = fieldTypeByName.GetValueOrDefault(fieldName);
            if (op is null && DateComparisonOperators.TryGetValue(qblComparison ?? "", out var dateOp))
            {
                if (valueFieldName is not null)
                    op = dateOp;
                // Before / After / On or before a literal date (or time): PowerBase's own date comparison with "the date", so the rule stays
                // in the visual builder instead of becoming a formula. A Date & Time is compared by its day, as Quickbase does.
                else if (fieldValueType is "Date" or "DateTime"
                         && DateTime.TryParse(value, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var day))
                {
                    op = dateOp;
                    valueType = "date";
                    value = day.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
                }
                else if (fieldValueType is "Time" && TimeRuleValue(value) is { } time && time != value)
                {
                    op = dateOp;
                    valueType = "date";
                    value = time;
                }
            }
            // "has a true value": a checkbox that is checked, any other field that is not blank — "is checked" / "is not empty" in the
            // list. Quickbase ignores a field attached to it, so does this.
            if (op is null && qblComparison is "HasTrueValue" or "DoesNotHaveTrueValue")
            {
                var positive = qblComparison == "HasTrueValue";
                valueFieldName = null;
                valueType = null;
                if (IsBooleanFieldType(fieldValueType)) { op = "eq"; value = positive ? "true" : "false"; }
                else { op = positive ? "isNotEmpty" : "isEmpty"; value = null; }
            }
        }

        if (op is null)
        {
            issues.Add(Warning("QBL_UNSUPPORTED_FORM_RULE_OPERATOR", $"Form rule '{ruleName}' uses comparison '{qblComparison}', which has no PowerBase equivalent.", ruleRef));
            return null;
        }

        // "is equal to" / "is not equal to" with nothing in the value stays as Quickbase shows it (an empty value, "<other>" with
        // an empty box on a choice field): PowerBase's rule check compares a blank field with a blank value as equal, so it
        // still means blank / not blank.

        // Quickbase writes a checked box as 1 (and Yes/No for a yes/no field); PowerBase's rule editor and form read true/false.
        if (valueType is null)
            value = RuleLiteralFor(fieldTypeByName.GetValueOrDefault(fieldName), value);

        return new PblFormRuleCondition
        {
            FieldName = fieldName,
            Operator = op,
            Value = value,
            ValueType = valueType,
            ValueFieldName = valueFieldName,
            DisplayOrder = order,
        };
    }

    /// <summary>A literal a rule compares with or writes, spelled the way PowerBase keeps the field's value: a checkbox as true/false, a time as
    /// HH:mm:ss. Any other type, and anything not recognised, is returned unchanged.</summary>
    private static string? RuleLiteralFor(string? fieldType, string? value)
    {
        if (IsBooleanFieldType(fieldType)) return BooleanRuleValue(value);
        if (string.Equals(fieldType, "Time", StringComparison.OrdinalIgnoreCase)) return TimeRuleValue(value);
        return value;
    }

    private static readonly string[] TimeLiteralFormats = ["h:mm tt", "h:mm:ss tt", "hh:mm tt", "hh:mm:ss tt", "H:mm", "HH:mm", "H:mm:ss", "HH:mm:ss"];

    /// <summary>A time of day as <c>HH:mm:ss</c> ("12:00 AM" gives "00:00:00"); null or unrecognised text is returned unchanged.</summary>
    private static string? TimeRuleValue(string? value) =>
        value is not null && DateTime.TryParseExact(value.Trim(), TimeLiteralFormats, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var time)
            ? time.ToString("HH:mm:ss", System.Globalization.CultureInfo.InvariantCulture)
            : value;

    /// <summary>A checkbox, or a formula that gives yes/no (its result type is Bool).</summary>
    private static bool IsBooleanFieldType(string? typeCode) =>
        string.Equals(typeCode, "Boolean", StringComparison.OrdinalIgnoreCase) || string.Equals(typeCode, "Bool", StringComparison.OrdinalIgnoreCase);

    /// <summary>A checkbox value as PowerBase keeps it: <c>true</c> or <c>false</c>. Anything that is not one of Quickbase's spellings of those
    /// (blank = "is empty" stays blank) is returned unchanged.</summary>
    private static string? BooleanRuleValue(string? value) => value?.Trim().ToLowerInvariant() switch
    {
        "1" or "true" or "yes" or "checked" => "true",
        "0" or "false" or "no" or "unchecked" => "false",
        _ => value,
    };

    private static readonly Dictionary<string, string> DateComparisonOperators = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Before"] = "lt",
        ["After"] = "gt",
        ["OnOrBefore"] = "lte",
        ["OnOrAfter"] = "gte",
    };

    /// <summary>Confirmed real values: IsEqualTo, IsNotEqualTo, Contains (a second real export
    /// uses "Contains", not "Includes" - both accepted since neither sample contradicts the
    /// other). The rest of Quickbase's documented comparison vocabulary is mapped defensively but
    /// unverified against a real sample.</summary>
    private static string? MapComparisonOperator(string? qblComparison) => ComparisonOperators.GetValueOrDefault(qblComparison ?? "");

    private static readonly Dictionary<string, string> ComparisonOperators = new(StringComparer.OrdinalIgnoreCase)
    {
        ["IsEqualTo"] = "eq",
        ["IsNotEqualTo"] = "ne",
        ["Includes"] = "contains",
        ["Contains"] = "contains",
        ["DoesNotInclude"] = "notContains",
        ["DoesNotContain"] = "notContains",
        ["StartsWith"] = "startsWith",
        ["EndsWith"] = "endsWith",
        ["IsEmpty"] = "isEmpty",
        ["IsNotEmpty"] = "isNotEmpty",
        ["IsGreaterThan"] = "gt",
        ["IsGreaterThanOrEqualTo"] = "gte",
        ["IsLessThan"] = "lt",
        ["IsLessThanOrEqualTo"] = "lte",
    };

    /// <summary>The form's pages as rule actions see them: the page's own ref on a multi-page form (null on a single-page one), and the
    /// sections on it.</summary>
    private sealed record PageTarget(string? PageRef, List<string> SectionRefs);

    /// <summary>The actions for a rule action aimed at a form page, or null when the action does not target a page (or the page is unknown).</summary>
    private static List<PblFormRuleAction>? PageTargetActions(QblResourceNode actionNode, IReadOnlyDictionary<string, PageTarget> pageTargetByRaw)
    {
        var actionType = MapActionType(actionNode.Type);
        if (actionType is null or "DisplayMessage" or "PreventSave") return null;
        var target = actionNode.PropertyRef(actionType == "ChangeValue" ? "Field" : "Target");
        if (target?["FormV2Page"] is not { } pageRef || !pageTargetByRaw.TryGetValue(pageRef, out var page)) return null;

        var value = ActionLiteral(actionNode, actionType);
        if (page.PageRef is not null)
            return [new PblFormRuleAction { ActionType = actionType, TargetType = "Page", TargetPageRef = page.PageRef, ActionValue = value }];
        return page.SectionRefs.Select(s => new PblFormRuleAction { ActionType = actionType, TargetType = "Section", TargetSectionRef = s, ActionValue = value }).ToList();
    }

    /// <summary>Confirmed real action types: Show, Require, and Change all map cleanly. Change
    /// sets a field's value — PowerBase's <c>FormRuleActionType.ChangeValue</c> covers the same
    /// case <c>ChangeLabel</c>/<c>SetColor</c> already do (a static <c>ActionValue</c> string
    /// applied at evaluation time); see <see cref="ConvertFormRuleAction"/> for the one real
    /// Change case that can't be represented (its value pointing at another field, not a
    /// literal). The rest of PowerBase's <c>FormRuleActionType</c> enum is mapped defensively.</summary>
    private static string? MapActionType(string qblActionType) => ActionTypes.GetValueOrDefault(qblActionType);

    /// <summary>The fixed text an action applies. Quickbase keeps a new label under <c>Label:</c> (and a colour under <c>Color:</c>);
    /// a change of value, and anything else, under <c>Value:</c>.</summary>
    private static string? ActionLiteral(QblResourceNode actionNode, string? actionType) => actionType switch
    {
        "ChangeLabel" => ResolveScalar(actionNode, "Label") ?? ResolveScalar(actionNode, "Value"),
        "SetColor" => ResolveScalar(actionNode, "Color") ?? ResolveScalar(actionNode, "Value"),
        _ => ResolveScalar(actionNode, "Value"),
    };

    // Compared without regard to case: the file spells it "MakeReadonly", the documentation "MakeReadOnly".
    private static readonly Dictionary<string, string> ActionTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        ["QB::FormV2::Rule::Action::Show"] = "Show",
        ["QB::FormV2::Rule::Action::Hide"] = "Hide",
        ["QB::FormV2::Rule::Action::MakeEditable"] = "Enable",
        ["QB::FormV2::Rule::Action::MakeReadOnly"] = "Disable",
        ["QB::FormV2::Rule::Action::Require"] = "Require",
        ["QB::FormV2::Rule::Action::Unrequire"] = "NotRequired",
        ["QB::FormV2::Rule::Action::SetLabel"] = "ChangeLabel",
        ["QB::FormV2::Rule::Action::Change"] = "ChangeValue",
        ["QB::FormV2::Rule::Action::SetColor"] = "SetColor",
        ["QB::FormV2::Rule::Action::DisplayMessage"] = "DisplayMessage",
        ["QB::FormV2::Rule::Action::AbortSave"] = "PreventSave",
    };

    /// <summary>Real actions target via <c>Target: !Ref{...}</c> with varying scope keys
    /// (<c>Field</c>, <c>FormV2Section</c>, <c>FormV2Column</c>) — a Field target resolves to
    /// the form ELEMENT displaying that field on *this* form (PowerBase actions target form
    /// elements, not raw fields), a Section target maps 1:1, and a Column target maps to
    /// PowerBase's Block (the closest structural analog, per the compatibility matrix).
    /// <c>Change</c> is shaped differently from every other action (confirmed real): its target
    /// field ref lives directly under <c>Field:</c>, not nested inside a <c>Target:</c> ref, and
    /// it always targets a Field (never a Section/Column). Its <c>Value:</c> is usually a literal
    /// (maps straight onto PowerBase's static <c>ActionValue</c>, same as ChangeLabel/SetColor)
    /// but a real, confirmed second shape sets it to <c>!Ref{Field: ...}</c> — "copy that other
    /// field's live value in" — which PowerBase's static ActionValue string can't represent
    /// (it would need to re-resolve at evaluation time, not just hold a fixed string); flagged
    /// rather than silently turned into the wrong, frozen-at-import-time value.</summary>
    private static PblFormRuleAction? ConvertFormRuleAction(
        QblResourceNode actionNode,
        Dictionary<string, string> fieldNameByRef,
        IReadOnlyDictionary<string, string> fieldTypeByName,
        Dictionary<string, string> elementRefByFieldName,
        Dictionary<string, string> qualifiedSectionRefByRaw,
        Dictionary<string, string> qualifiedBlockRefByRaw,
        IReadOnlySet<string> formElementRefs,
        int order,
        string ruleName,
        string ruleRef,
        List<PblIssue> issues)
    {
        var actionType = MapActionType(actionNode.Type);
        if (actionType is null)
        {
            issues.Add(Warning("QBL_UNSUPPORTED_FORM_RULE_ACTION", $"Form rule '{ruleName}' uses action type '{actionNode.Type}', which has no PowerBase equivalent.", ruleRef));
            return null;
        }

        var isChangeValue = actionType == "ChangeValue";

        // Messages and "block the save" need no target: the message is the point.
        if (actionType is "DisplayMessage" or "PreventSave")
        {
            var message = ResolveScalar(actionNode, "Message");
            var messageAction = new PblFormRuleAction { ActionType = actionType, TargetType = "Field", ActionValue = message, DisplayOrder = order };
            if (actionType == "DisplayMessage")
            {
                messageAction.MessageType = ResolveScalar(actionNode, "MessageType") switch { "Modal" => "modal", "Field" => "field", _ => "notification" };
                messageAction.MessageSeverity = ResolveScalar(actionNode, "MessageLevel") switch { "Success" => "success", "Warning" => "warning", "Error" => "error", _ => "info" };

                if (messageAction.MessageType == "field")
                {
                    var fieldTarget = actionNode.PropertyRef("FieldTarget")?["Field"];
                    if (fieldTarget is not null && fieldNameByRef.TryGetValue(fieldTarget, out var targetName) && elementRefByFieldName.TryGetValue(targetName, out var targetElement))
                    {
                        messageAction.TargetElementRef = targetElement;
                    }
                    else
                    {
                        messageAction.MessageType = "notification";
                        issues.Add(Warning("QBL_FORM_RULE_MESSAGE_FIELD_UNAVAILABLE", $"Form rule '{ruleName}': the message's field is not on this form; shown as a notification instead.", ruleRef));
                    }
                }
            }
            return messageAction;
        }

        // "Set field to another field's live value" where Quickbase lost that field (Value: !BadRef "Referenced field was deleted"):
        // the action is broken in Quickbase and copies nothing. Read as a plain value it came out empty and became "Clear value",
        // which wiped the target every time the rule ran.
        if (isChangeValue && actionNode.Properties.TryGetValue("Value", out var rawLostValue) && rawLostValue is QblBadRef)
        {
            issues.Add(Warning("QBL_FORM_RULE_ACTION_VALUE_UNRESOLVABLE", $"Form rule '{ruleName}' action copies a field that was deleted in Quickbase; skipped.", ruleRef));
            return null;
        }

        // "Set field to another field's live value" — PowerBase copies it at run time.
        string? sourceFieldName = null;
        if (isChangeValue && actionNode.Properties.TryGetValue("Value", out var rawChangeValue) && rawChangeValue is QblRef changeValueRef)
        {
            var sourceRef = changeValueRef["Field"];
            if (sourceRef is null || !fieldNameByRef.TryGetValue(sourceRef, out sourceFieldName))
            {
                issues.Add(Warning("QBL_FORM_RULE_ACTION_VALUE_UNRESOLVABLE", $"Form rule '{ruleName}' action copies another field's value, but that field is not available; skipped.", ruleRef));
                return null;
            }
        }

        var target = actionNode.PropertyRef(isChangeValue ? "Field" : "Target");
        if (target is null)
        {
            issues.Add(Warning("QBL_FORM_RULE_ACTION_MISSING_TARGET", $"Form rule '{ruleName}' action has no resolvable target; skipped.", ruleRef));
            return null;
        }

        string targetType;
        string? targetElementRef = null, targetSectionRef = null, targetBlockRef = null, targetFieldName = null;

        if (target["Field"] is { } fieldRef)
        {
            // elementRefByFieldName is keyed by resolved field Name, not the raw QBL ref.
            if (!fieldNameByRef.TryGetValue(fieldRef, out var fieldName))
            {
                issues.Add(Warning("QBL_FORM_RULE_ACTION_TARGET_UNAVAILABLE", $"Form rule '{ruleName}' action targets a field that does not exist; skipped.", ruleRef));
                return null;
            }
            if (!elementRefByFieldName.TryGetValue(fieldName, out targetElementRef))
            {
                // The field exists but is not on this form. Quickbase keeps the rule and flags "Missing field"; so do we, rather than
                // dropping the action (and with it, often, the whole rule).
                issues.Add(Warning("QBL_FORM_RULE_TARGET_FIELD_NOT_ON_FORM", $"Form rule '{ruleName}' action targets the field '{fieldName}', which is not on this form; kept, shown as a missing target.", ruleRef));
            }
            targetFieldName = fieldName;
            targetType = "Field";
        }
        // Quickbase lists a target's whole address: an element comes with its column and section, a column with its section. The narrowest
        // reference is the target; the wider ones only say where it sits. Reading the wider one would show/lock/require the whole section.
        else if (target["FormV2Element"] is { } elementKey)
        {
            if (target["FormV2Section"] is not { } elSection || target["FormV2Column"] is not { } elColumn
                || !qualifiedBlockRefByRaw.TryGetValue(ScopedColumnKey(elSection, elColumn), out var elBlockRef)
                || Qualify(elBlockRef, elementKey) is not { } candidate || !formElementRefs.Contains(candidate))
            {
                issues.Add(Warning("QBL_FORM_RULE_ACTION_TARGET_UNAVAILABLE", $"Form rule '{ruleName}' action targets a form element that was not imported (for example an unsupported element type); skipped.", ruleRef));
                return null;
            }
            targetElementRef = candidate;
            targetType = "Field";
        }
        else if (target["FormV2Column"] is { } columnRef)
        {
            var found = target["FormV2Section"] is { } colSection
                ? qualifiedBlockRefByRaw.TryGetValue(ScopedColumnKey(colSection, columnRef), out targetBlockRef)
                : qualifiedBlockRefByRaw.TryGetValue(columnRef, out targetBlockRef);
            if (!found)
            {
                issues.Add(Warning("QBL_FORM_RULE_ACTION_TARGET_UNAVAILABLE", $"Form rule '{ruleName}' action targets a column not on this form; skipped.", ruleRef));
                return null;
            }
            targetType = "Block";
        }
        else if (target["FormV2Section"] is { } sectionRef)
        {
            if (!qualifiedSectionRefByRaw.TryGetValue(sectionRef, out targetSectionRef))
            {
                issues.Add(Warning("QBL_FORM_RULE_ACTION_TARGET_UNAVAILABLE", $"Form rule '{ruleName}' action targets a section not on this form; skipped.", ruleRef));
                return null;
            }
            targetType = "Section";
        }
        else
        {
            issues.Add(Warning("QBL_FORM_RULE_ACTION_TARGET_UNAVAILABLE", $"Form rule '{ruleName}' action target scope has no PowerBase equivalent; skipped.", ruleRef));
            return null;
        }

        // "Change value to …" can also be a formula (Value: { Formula: … }) or "the current user / date / date & time"
        // (Value: { Current: true }). Both become a formula value — the current one as User() / Today() / Now() for the target's
        // type. Read as a plain value they used to show as "System.Collections.Generic.Dictionary…" in a static value box.
        string? formulaValue = null;
        if (isChangeValue && actionNode.Properties.TryGetValue("Value", out var rawValueMap) && rawValueMap is IReadOnlyDictionary<string, object?> valueMap)
        {
            var targetValueType = targetFieldName is null ? null : fieldTypeByName.GetValueOrDefault(targetFieldName);
            if (valueMap.GetValueOrDefault("Formula")?.ToString() is { } formulaText && !string.IsNullOrWhiteSpace(formulaText))
                formulaValue = formulaText.Trim();
            else if (string.Equals(valueMap.GetValueOrDefault("Current")?.ToString(), "true", StringComparison.OrdinalIgnoreCase))
                formulaValue = CurrentValueFormula(targetValueType);
            if (formulaValue is null)
            {
                issues.Add(Warning("QBL_FORM_RULE_ACTION_VALUE_UNSUPPORTED", $"Form rule '{ruleName}' action sets a value PowerBase can't represent ({string.Join(", ", valueMap.Keys)} for a {targetValueType ?? "non-field"} target); skipped.", ruleRef));
                return null;
            }
        }

        // Setting a checkbox: Quickbase says 1 / 0, PowerBase's rule editor and server read true / false (anything else cannot be saved).
        var literalValue = formulaValue is null ? ActionLiteral(actionNode, actionType) : null;
        if (isChangeValue && targetFieldName is not null && formulaValue is null)
            literalValue = RuleLiteralFor(fieldTypeByName.GetValueOrDefault(targetFieldName), literalValue);

        // "Change value … to clear value in the field": Quickbase writes it as an empty Value:. PowerBase has its own "Clear value";
        // read as a static value it was an empty box ("no value set").
        var clears = isChangeValue && sourceFieldName is null && formulaValue is null && string.IsNullOrWhiteSpace(literalValue);

        return new PblFormRuleAction
        {
            ActionType = actionType,
            TargetType = targetType,
            TargetElementRef = targetElementRef,
            TargetFieldName = targetType == "Field" ? targetFieldName : null,
            TargetSectionRef = targetSectionRef,
            TargetBlockRef = targetBlockRef,
            ActionValue = sourceFieldName is not null || clears ? null : formulaValue ?? literalValue,
            ValueSource = sourceFieldName is not null ? "field" : formulaValue is not null ? "formula" : clears ? "clear" : null,
            SourceFieldName = sourceFieldName,
            DisplayOrder = order,
        };
    }

    /// <summary>Quickbase's "the current user" / "today" / "now" for a Change value action, as the formula that gives it for a
    /// target of that type; null for any other type.</summary>
    public static string? CurrentValueFormula(string? targetValueType) => targetValueType switch
    {
        "User" => "User()",
        "Date" => "Today()",
        "DateTime" => "Now()",
        _ => null,
    };

    // ── Shared helpers ────────────────────────────────────────────────────

    /// <summary>meta.AppField.Name / Label are NVARCHAR(200).</summary>
    private const int FIELD_NAME_MAX = 200;

    /// <summary>A shortened name stops here, leaving room for the " (n)" a duplicate gets from <see cref="NumberedName"/>.</summary>
    private const int FIELD_NAME_FIT = 190;

    /// <summary><paramref name="text"/> unchanged when it fits a field name/label column, otherwise cut to <see cref="FIELD_NAME_FIT"/> characters ending in "...".</summary>
    private static string FitFieldText(string text) =>
        text.Length <= FIELD_NAME_MAX ? text : text[..(FIELD_NAME_FIT - 3)].TrimEnd() + "...";

    /// <summary>A Quickbase formula can name a field by its full label (<c>[label]</c>); when that label was too long and the field got a
    /// shortened name, the reference is rewritten to the new name so the formula still resolves.</summary>
    private static void RewriteShortenedFieldRefs(IEnumerable<(string TableRef, Func<string?> Get, Action<string> Set)> expressions, Dictionary<string, Dictionary<string, string>> shortenedByTableRef)
    {
        if (shortenedByTableRef.Count == 0) return;
        foreach (var (tableRef, get, set) in expressions)
        {
            if (!shortenedByTableRef.TryGetValue(tableRef, out var map) || get() is not { Length: > 0 } text) continue;
            var updated = text;
            foreach (var (fullLabel, shortName) in map)
                updated = updated.Replace($"[{fullLabel}]", $"[{shortName}]", StringComparison.Ordinal);
            if (!ReferenceEquals(updated, text) && updated != text) set(updated);
        }
    }

    private static string InferFieldName(string logicalRef, string? label)
    {
        if (!string.IsNullOrWhiteSpace(label))
            return FitFieldText(label);

        var stripped = logicalRef.StartsWith("$Field_", StringComparison.Ordinal) ? logicalRef["$Field_".Length..] : logicalRef.TrimStart('$');
        return stripped.Replace('_', ' ');
    }

    private static string? ResolveScalar(QblResourceNode node, string propertyName)
    {
        if (!node.Properties.TryGetValue(propertyName, out var raw))
            return null;

        return raw switch
        {
            null => null,
            QblBadRef or QblRef => null,
            _ => raw.ToString(),
        };
    }

    private static string? NullIfBlank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value;

    /// <summary>QBL resource keys (e.g. <c>$Field_Name</c>) are only unique within their own
    /// immediate parent's map — Quickbase auto-names them from the label, so the same local key
    /// legitimately recurs across different tables/forms/sections in real exports (confirmed: a
    /// real production export produced the exact same local field key across dozens of unrelated
    /// tables). PBL's LogicalRef, by contrast, must be unique across the *entire* document
    /// (<c>PblValidator</c> checks this with one shared set for every construct). Qualifying by
    /// the already-qualified parent ref at each level guarantees that.</summary>
    /// <summary>An expression of the given result type that evaluates to blank; null when no such constant exists.</summary>
    /// <summary>True for a formula that is only comment lines, or only "var ...;" declarations with nothing after them:
    /// Quickbase evaluates these to blank, and they cannot compile.</summary>
    public static bool HasNoResultLine(string formula)
    {
        var lines = formula.Split((char)10)
            .Select(l => l.Trim())
            .Where(l => l.Length > 0 && !l.StartsWith("//", StringComparison.Ordinal))
            .ToList();
        if (lines.Count == 0) return true;
        var code = string.Join(" ", lines);
        return code.StartsWith("var ", StringComparison.OrdinalIgnoreCase) && code.EndsWith(';');
    }

    internal static string? BlankFormulaFor(string resultType) => resultType switch
    {
        "Text" => "\"\"",
        "Number" => "ToNumber(\"\")",
        "Bool" => "false",
        "Date" => "ToDate(\"\")",
        "Time" => "ToTimeOfDay(\"\")",
        "DateTime" => "ToTimestamp(\"\")",
        "User" => "ToUser(\"\")",
        _ => null,
    };

    private static string Qualify(string parentRef, string localRef) => $"{parentRef}::{localRef}";

    private static PblIssue Warning(string code, string message, string? elementRef) =>
        new() { Severity = PblIssueSeverity.Warning, Code = code, Message = message, ElementRef = elementRef };
}
