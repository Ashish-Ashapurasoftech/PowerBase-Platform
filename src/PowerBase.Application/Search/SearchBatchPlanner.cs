using System;
using System.Collections.Generic;
using PowerBase.Application.Common.Models;

namespace PowerBase.Application.Search;

/// <summary>
/// Sorts a received batch of search messages by weight, so a few heavy pages cannot hold up the single-record changes around them.
/// A heavy page (<see cref="IndexAction.BackfillField"/>, <see cref="IndexAction.NullifyField"/>, <see cref="IndexAction.ReindexTable"/>)
/// reads and rewrites up to a page of whole records; every other message is one record.
/// </summary>
public static class SearchBatchPlanner
{
    public static bool IsHeavy(IndexAction action) =>
        action is IndexAction.BackfillField or IndexAction.NullifyField or IndexAction.ReindexTable;

    /// <param name="Light">Everything that is not a heavy page, in the order received.</param>
    /// <param name="Heavy">The heavy pages this batch works on, in the order received (at most the budget).</param>
    /// <param name="Deferred">The heavy pages past the budget: they go back to the end of the queue.</param>
    public sealed record Plan<T>(IReadOnlyList<T> Light, IReadOnlyList<T> Heavy, IReadOnlyList<T> Deferred);

    /// <summary>At least one heavy page is always taken (a budget under 1 would make no progress); the first ones received are the ones kept.</summary>
    public static Plan<T> Split<T>(IReadOnlyList<T> items, Func<T, bool> isHeavy, int heavyBudget)
    {
        var budget = Math.Max(1, heavyBudget);
        var light = new List<T>();
        var heavy = new List<T>();
        var deferred = new List<T>();
        foreach (var item in items)
        {
            if (!isHeavy(item)) light.Add(item);
            else if (heavy.Count < budget) heavy.Add(item);
            else deferred.Add(item);
        }
        return new Plan<T>(light, heavy, deferred);
    }
}
