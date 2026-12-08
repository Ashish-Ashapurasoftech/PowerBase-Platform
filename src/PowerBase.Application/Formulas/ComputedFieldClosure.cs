using System.Text.RegularExpressions;
using PowerBase.Domain.Constants;
using PowerBase.Domain.Entities;

namespace PowerBase.Application.Formulas;

/// <summary>
/// Which fields one record read has to project when the caller names the fields it wants (2026-12-08). Stored fields are
/// always kept (they are plain columns). A computed field (Formula / Lookup / Summary / button / report link) is kept only
/// when it was asked for or a kept formula reads it, directly or through other formulas. When a formula's references
/// cannot be known (a dynamic field reference), every field is kept — the old, always-correct behaviour.
/// </summary>
public static class ComputedFieldClosure
{
    private static readonly Regex BracketRef = new(@"\[([^\[\]]+)\]", RegexOptions.Compiled);

    public static IReadOnlyList<AppField> FieldsToProject(IReadOnlyList<AppField> fields, IEnumerable<long> wanted, Formula.FormulaEngine? engine)
    {
        var byFid = fields.Where(f => f.Fid.HasValue).GroupBy(f => (long)f.Fid!.Value).ToDictionary(g => g.Key, g => g.First());
        bool IsComputed(AppField f) => PhysicalNaming.IsComputedTypeCode(f.TypeCode);
        var schema = new AppFieldSchema(fields);

        var needed = new HashSet<long>();
        var pending = new Stack<long>(wanted.Where(fid => byFid.TryGetValue(fid, out var f) && IsComputed(f)).Distinct());
        while (pending.Count > 0)
        {
            var fid = pending.Pop();
            if (!needed.Add(fid)) continue;
            var field = byFid[fid];
            if (FormulaTypeMap.ExpressionAndType(field.TypeCode, field.Settings) is not { } et) continue;

            var refs = new HashSet<long>();
            if (engine is not null)
            {
                var compiled = engine.Compile(et.Expression, schema, et.Type);
                if (compiled.UsesDynamicFieldReference) return fields;   // reads fields chosen at run time: keep everything
                refs.UnionWith(compiled.ReferencedFieldIds);
            }
            // Also read the [Field] references from the text itself, so a formula that does not compile here (e.g. it uses
            // app variables, which are not given to this compile) still keeps what it reads.
            foreach (Match m in BracketRef.Matches(et.Expression))
                if (schema.TryResolve(m.Groups[1].Value.Trim(), out var r)) refs.Add(r.Fid);

            foreach (var dep in refs)
                if (byFid.TryGetValue(dep, out var d) && IsComputed(d) && !needed.Contains(dep)) pending.Push(dep);
        }

        return fields.Where(f => !f.Fid.HasValue || !IsComputed(f) || needed.Contains(f.Fid.Value)).ToList();
    }
}
