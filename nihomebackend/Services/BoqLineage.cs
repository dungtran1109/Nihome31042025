using Microsoft.EntityFrameworkCore;
using NihomeBackend.Data;
using NihomeBackend.Models;

namespace NihomeBackend.Services;

/// <summary>
/// A BOQ item keeps its commitments across revisions (M-10): an approved VO creates a new
/// revision with new line ids, and material requests already raised against the previous
/// revision must still count against the same item. Lines are the same item when they share
/// the project and item code (unique within a revision).
/// </summary>
public static class BoqLineage
{
    /// <summary>The approved BOQ revision of the project that is in force now, or null when none is approved.</summary>
    public static async Task<int?> CurrentApprovedRevisionIdAsync(AppDbContext db, int projectId, CancellationToken ct) =>
        await db.ProjectBoqRevisions.AsNoTracking().Where(item => item.OperationalProjectId == projectId &&
                item.Status == ProjectBoqRevisionStatus.Approved)
            .OrderByDescending(item => item.ApprovedAt).ThenByDescending(item => item.RevisionNumber)
            .Select(item => (int?)item.Id).FirstOrDefaultAsync(ct);

    /// <summary>
    /// Maps every line of the same project and item code, in any revision, to the requested
    /// line it belongs to. Each requested line maps to itself.
    /// </summary>
    public static async Task<Dictionary<int, int>> SameItemLinesAsync(
        AppDbContext db, IReadOnlyCollection<int> lineIds, CancellationToken ct)
    {
        if (lineIds.Count == 0) return [];
        var requested = await db.ProjectBoqLines.AsNoTracking()
            .Where(line => lineIds.Contains(line.Id))
            .Select(line => new { line.Id, line.ItemCode, ProjectId = line.ProjectBoqRevision.OperationalProjectId })
            .ToListAsync(ct);
        var projectIds = requested.Select(line => line.ProjectId).Distinct().ToList();
        var codes = requested.Select(line => line.ItemCode).Distinct().ToList();
        var siblings = await db.ProjectBoqLines.AsNoTracking()
            .Where(line => projectIds.Contains(line.ProjectBoqRevision.OperationalProjectId) && codes.Contains(line.ItemCode))
            .Select(line => new { line.Id, line.ItemCode, ProjectId = line.ProjectBoqRevision.OperationalProjectId })
            .ToListAsync(ct);
        var owners = requested.GroupBy(line => (line.ProjectId, line.ItemCode))
            .ToDictionary(group => group.Key, group => group.Select(line => line.Id).ToList());
        var map = new Dictionary<int, int>();
        foreach (var line in siblings)
        {
            if (!owners.TryGetValue((line.ProjectId, line.ItemCode), out var ids)) continue;
            // A requested line always counts as itself; other revisions count for the first requested line.
            map[line.Id] = ids.Contains(line.Id) ? line.Id : ids[0];
        }
        return map;
    }

    // NICON answer 9: usage = approved + pending MRs on the line. Pending means material requests
    // submitted to procurement and BCH material requests waiting for CM; drafts don't count.
    public static async Task<Dictionary<int, (decimal Approved, decimal Used)>> UsageAsync(
        AppDbContext db, List<int> lineIds, CancellationToken ct)
    {
        // M-10: requests raised on an earlier BOQ revision still count for the same item.
        if (lineIds.Count == 0) return [];
        var lineage = await SameItemLinesAsync(db, lineIds, ct);
        var sameItemIds = lineage.Keys.ToList();
        var procurement = await db.MaterialRequestLines.AsNoTracking()
            .Where(x => sameItemIds.Contains(x.ProjectBoqLineId) &&
                (x.MaterialRequest.Status == MaterialRequestStatus.Submitted ||
                 x.MaterialRequest.Status == MaterialRequestStatus.Approved ||
                 x.MaterialRequest.Status == MaterialRequestStatus.PartiallyFulfilled ||
                 x.MaterialRequest.Status == MaterialRequestStatus.Fulfilled))
            .GroupBy(x => new { x.ProjectBoqLineId, x.MaterialRequest.Status })
            .Select(group => new { group.Key.ProjectBoqLineId, group.Key.Status, Quantity = group.Sum(x => x.RequestedQuantity) })
            .ToListAsync(ct);
        var site = await db.ConstructionResourceRequests.AsNoTracking()
            .Where(x => x.Type == ConstructionResourceType.Material && x.ProjectBoqLineId.HasValue &&
                sameItemIds.Contains(x.ProjectBoqLineId.Value) && x.Status == ConstructionReviewStatus.PendingCmReview)
            .GroupBy(x => x.ProjectBoqLineId!.Value)
            .Select(group => new { ProjectBoqLineId = group.Key, Quantity = group.Sum(x => x.Quantity) })
            .ToListAsync(ct);
        var approved = Fold(procurement.Where(x => x.Status != MaterialRequestStatus.Submitted)
            .Select(x => (x.ProjectBoqLineId, x.Quantity)), lineage);
        var used = Fold(procurement.Select(x => (x.ProjectBoqLineId, x.Quantity))
            .Concat(site.Select(x => (x.ProjectBoqLineId, x.Quantity))), lineage);
        return used.ToDictionary(x => x.Key, x => (approved.GetValueOrDefault(x.Key), x.Value));
    }

    /// <summary>Sums quantities recorded per line into the requested line of the same item.</summary>
    public static Dictionary<int, decimal> Fold(IEnumerable<(int LineId, decimal Quantity)> rows, Dictionary<int, int> map)
    {
        var result = new Dictionary<int, decimal>();
        foreach (var (lineId, quantity) in rows)
        {
            if (!map.TryGetValue(lineId, out var owner)) continue;
            result[owner] = result.GetValueOrDefault(owner) + quantity;
        }
        return result;
    }
}
