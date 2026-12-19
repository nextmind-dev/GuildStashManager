using System.Globalization;

namespace GuildStash.Core.Analysis;

public enum OwnerRelation { NotApplicable, Own, Other, Unknown }

/// <summary>
/// InternalMove: the op is half of a remove+add pair by the same account for the same item within a short window
/// (i.e. repositioning inside the guild stash, not a deposit/withdrawal).
/// Relation/PriorAdd (removals only): who put that item on that exact stash slot before - the same player (Own),
/// somebody else (Other), or nobody inside the imported history (Unknown).
/// </summary>
public sealed record FlowInfo(bool InternalMove, OwnerRelation Relation, GuildOp? PriorAdd);

/// <summary>
/// The log has no stack counts for withdrawals, so "who took what from whom" is reconstructed from slot history:
/// (stash, X, Y, item) is occupied by the last add; the next removal from that slot took that player's item.
/// Run over the full league history, not just the visible date range, so adds before the range are still found.
/// </summary>
public static class FlowAnalyzer
{
    public static Dictionary<string, FlowInfo> Analyze(IReadOnlyList<GuildOp> all, TimeSpan moveWindow)
    {
        var ordered = all.OrderBy(o => o.TimeUtc ?? DateTime.MinValue).ThenBy(NumId).ThenBy(o => o.Key, StringComparer.Ordinal).ToList();

        // Pass 1: pair removals with adds of the same item by the same account (nearest in time, quantity compatible).
        var pairOf = new Dictionary<string, int>(); int nextPair = 1;
        foreach (var g in ordered.Where(o => o.HasExactTime && o.Action is OpAction.Added or OpAction.Removed)
                                 .GroupBy(o => (o.Account.ToLowerInvariant(), o.Item.ToLowerInvariant(), o.League)))
        {
            var adds = g.Where(o => o.Action == OpAction.Added).ToList(); var used = new HashSet<string>();
            foreach (var rem in g.Where(o => o.Action == OpAction.Removed))
            {
                var best = adds.Where(a => !used.Contains(a.Key) && QtyCompatible(a, rem) && (a.TimeUtc - rem.TimeUtc)!.Value.Duration() <= moveWindow)
                               .OrderBy(a => (a.TimeUtc - rem.TimeUtc)!.Value.Duration()).FirstOrDefault();
                if (best == null) continue;
                used.Add(best.Key); pairOf[best.Key] = pairOf[rem.Key] = nextPair++;
            }
        }

        // Pass 2: slot occupancy in chronological order.
        var slots = new Dictionary<string, (GuildOp Op, int Pair)>(); var pairOrigin = new Dictionary<int, GuildOp?>();
        var result = new Dictionary<string, FlowInfo>();
        foreach (var o in ordered)
        {
            pairOf.TryGetValue(o.Key, out var pair); bool internalMove = pair != 0;
            var slot = SlotKey(o);
            if (o.Action == OpAction.Added)
            {
                if (slot != null) slots[slot] = (o, pair);
                result[o.Key] = new FlowInfo(internalMove, OwnerRelation.NotApplicable, null);
            }
            else if (o.Action == OpAction.Removed)
            {
                GuildOp? origin = null;
                if (slot != null && slots.Remove(slot, out var held))
                    origin = held.Pair != 0 ? pairOrigin.GetValueOrDefault(held.Pair) : held.Op;   // item previously moved: keep the original depositor
                if (pair != 0) pairOrigin[pair] = origin;
                var rel = slot == null || origin == null ? OwnerRelation.Unknown
                        : string.Equals(origin.Account, o.Account, StringComparison.OrdinalIgnoreCase) ? OwnerRelation.Own : OwnerRelation.Other;
                result[o.Key] = new FlowInfo(internalMove, rel, origin);
            }
            else result[o.Key] = new FlowInfo(false, OwnerRelation.NotApplicable, null);
        }
        return result;
    }

    private static string? SlotKey(GuildOp o) => o.X is { } x && o.Y is { } y ? $"{o.League}|{o.Stash}|{x},{y}|{o.Item}".ToLowerInvariant() : null;
    private static bool QtyCompatible(GuildOp a, GuildOp b) => a.Quantity == null || b.Quantity == null || a.Quantity == b.Quantity;
    private static long NumId(GuildOp o) => long.TryParse(o.SourceId, NumberStyles.None, CultureInfo.InvariantCulture, out var v) ? v : 0;
}
