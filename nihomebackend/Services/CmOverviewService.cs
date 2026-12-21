using Microsoft.EntityFrameworkCore;
using NihomeBackend.Data;

namespace NihomeBackend.Services;

public sealed record CmPageQuery(int Page = 1, int PageSize = 20, string? Search = null);
public sealed record CmRow(int Id, int OperationalProjectId, string OperationalProjectCode,
    string OperationalProjectName, string Code, string? Title, string Status);
public sealed record CmPage(int Page, int PageSize, int Total, List<CmRow> Items);

public interface ICmOverviewService
{
    Task<CmPage> ListAsync(string section, CmPageQuery query, int actor, CancellationToken ct);
}

public sealed class CmOverviewService(AppDbContext db, IProjectAccessService access,
    IPermissionService permissions) : ICmOverviewService
{
    private sealed class Entry
    {
        public int Id { get; init; }
        public int ProjectId { get; init; }
        public required string Code { get; init; }
        public string? Title { get; init; }
        public required string Status { get; init; }
    }

    public async Task<CmPage> ListAsync(string section, CmPageQuery query, int actor, CancellationToken ct)
    {
        var ids = await access.GetAccessibleOperationalProjectIdsAsync(actor, ct);
        var manage = section == "plan" && await permissions.HasAsync(actor, "construction.cm-preparation.manage", ct);
        var entries = section switch
        {
            "plan" => db.CmScheduleBaselines
                .Where(x => manage || x.Status == "Published" || x.OperationalProject.ProjectManagerUserId == actor)
                .Select(x => new Entry { Id = x.Id, ProjectId = x.OperationalProjectId, Code = x.Version.ToString(), Title = x.ChangeReason, Status = x.Status }),
            "resources" => db.ConstructionResourceRequests
                .Select(x => new Entry { Id = x.Id, ProjectId = x.OperationalProjectId, Code = x.Code, Title = x.Reason, Status = x.Status.ToString() }),
            "qs" => db.ConstructionQsBatches
                .Select(x => new Entry { Id = x.Id, ProjectId = x.OperationalProjectId, Code = x.Code, Title = x.Description, Status = x.Status.ToString() }),
            "dossiers" => db.QaQcDossiers
                .Select(x => new Entry { Id = x.Id, ProjectId = x.OperationalProjectId, Code = x.Code, Title = x.Title, Status = x.Status.ToString() }),
            "safety" => db.HseViolations
                .Select(x => new Entry { Id = x.Id, ProjectId = x.OperationalProjectId, Code = x.Code, Title = x.Description, Status = x.Status.ToString() }),
            "contracts" => db.Contracts.Where(x => x.OperationalProjectId != null)
                .Select(x => new Entry { Id = x.Id, ProjectId = x.OperationalProjectId!.Value, Code = x.ContractNumber, Title = x.Vendor != null ? x.Vendor.CompanyName : x.Customer.Name, Status = x.Status.ToString() }),
            _ => throw new ArgumentOutOfRangeException(nameof(section))
        };

        var rows = from entry in entries
                   join project in db.OperationalProjects on entry.ProjectId equals project.Id
                   where ids.Contains(project.Id)
                   select new { entry, project.Code, project.Name };
        if (query.Search?.Trim() is { Length: > 0 } term)
            rows = rows.Where(r => r.Code.Contains(term) || r.Name.Contains(term) ||
                r.entry.Code.Contains(term) || (r.entry.Title != null && r.entry.Title.Contains(term)));

        var size = Math.Clamp(query.PageSize, 1, 100);
        var total = await rows.CountAsync(ct);
        var page = Math.Clamp(query.Page, 1, Math.Max(1, (int)Math.Ceiling(total / (double)size)));
        var items = await rows.OrderByDescending(r => r.entry.Id)
            .Skip((page - 1) * size).Take(size)
            .Select(r => new CmRow(r.entry.Id, r.entry.ProjectId, r.Code, r.Name,
                r.entry.Code, r.entry.Title, r.entry.Status)).ToListAsync(ct);
        return new CmPage(page, size, total, items);
    }
}
