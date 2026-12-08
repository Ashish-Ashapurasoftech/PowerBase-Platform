using PowerBase.Application.Common.Interfaces;
using PowerBase.Application.Compute;
using PowerBase.Domain.Entities;
using PowerBase.Domain.Exceptions;

namespace PowerBase.Application.Fields.Common;

/// <summary>
/// A unique formula that reads a Reference sees the parent's key value (ReferenceFormulaValue). Changing which field is that key (Set Key on
/// the parent, or the relationship's display key) would change every such value at once, so it is refused while a unique formula reads the
/// Reference (PLAN_Unique_Formula_Reference_Key.md Q2 = refuse).
/// </summary>
public static class UniqueFormulaKeyGuard
{
    /// <summary>Throws a ValidationException on <paramref name="errorKey"/> when a unique formula on the child table of one of
    /// <paramref name="relationships"/> reads that relationship's Reference.</summary>
    public static async Task EnsureKeyChangeAllowedAsync(IEnumerable<Relationship> relationships, IAppFieldRepository fieldRepo,
        string errorKey, CancellationToken ct)
    {
        foreach (var rel in relationships.Where(r => !r.IsDeleted))
        {
            var childFields = await fieldRepo.ListByTableAsync(rel.ChildTableId, ct);
            var reference = childFields.FirstOrDefault(f => f.Fid == rel.ReferenceFid);
            foreach (var formula in childFields.Where(f => f.IsUnique && UniqueFormulaGuard.IsFormula(f.TypeCode)))
            {
                if (FormulaAnalysis.Analyze(formula, childFields) is not { } info || !info.Reads.Contains(rel.ReferenceFid)) continue;
                var label = string.IsNullOrWhiteSpace(formula.Label) ? formula.Name : formula.Label;
                var refLabel = reference is null ? $"field {rel.ReferenceFid}" : (string.IsNullOrWhiteSpace(reference.Label) ? reference.Name : reference.Label);
                throw new ValidationException(new Dictionary<string, string[]>
                {
                    [errorKey] = [$"'{label}' is a unique formula that reads '{refLabel}', which shows this table's key: changing the key would change its values. Turn Unique off on '{label}' first."],
                });
            }
        }
    }
}
