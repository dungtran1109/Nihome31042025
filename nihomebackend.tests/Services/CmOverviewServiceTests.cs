using Moq;
using NihomeBackend.Data;
using NihomeBackend.Models;
using NihomeBackend.Services;
using nihomebackend.tests.Helpers;

namespace nihomebackend.tests.Services;

public sealed class CmOverviewServiceTests : IDisposable
{
    private readonly AppDbContext db = DbContextFactory.Create();
    private readonly Mock<IProjectAccessService> access = new();
    private readonly Mock<IPermissionService> permissions = new();
    private readonly CmOverviewService service;

    public CmOverviewServiceTests()
    {
        access.Setup(a => a.GetAccessibleOperationalProjectIdsAsync(7, default))
            .ReturnsAsync(new HashSet<int> { 1, 2 });
        service = new CmOverviewService(db, access.Object, permissions.Object);
        db.OperationalProjects.AddRange(
            new OperationalProject { Id = 1, Code = "A", Name = "West", ProjectManagerUserId = 7 },
            new OperationalProject { Id = 2, Code = "B", Name = "East" },
            new OperationalProject { Id = 3, Code = "C", Name = "Private" });
        for (var i = 1; i <= 24; i++)
            db.ConstructionResourceRequests.Add(new ConstructionResourceRequest
            {
                Id = i,
                OperationalProjectId = i % 3 + 1,
                Code = $"RR-{i}"
            });
        db.SaveChanges();
    }

    [Fact]
    public async Task Pages_are_disjoint_and_exclude_inaccessible_rows_from_totals()
    {
        var first = await service.ListAsync("resources", new(1, 10), 7, default);
        var last = await service.ListAsync("resources", new(2, 10), 7, default);
        Assert.Equal(16, first.Total);
        Assert.Equal(10, first.Items.Count);
        Assert.Equal(6, last.Items.Count);
        Assert.Equal(Enumerable.Range(1, 24).Reverse().Where(i => i % 3 != 2),
            first.Items.Concat(last.Items).Select(r => r.Id));
    }

    [Fact]
    public async Task Search_precedes_pagination_and_clamps_stale_pages()
    {
        var result = await service.ListAsync("resources", new(99, 5, " East "), 7, default);
        Assert.Equal(8, result.Total);
        Assert.Equal(2, result.Page);
        Assert.Equal(3, result.Items.Count);
        Assert.All(result.Items, row => Assert.Equal(2, row.OperationalProjectId));
        var hidden = await service.ListAsync("resources", new(1, 200, "Private"), 7, default);
        Assert.Equal(0, hidden.Total);
        Assert.Equal(100, hidden.PageSize);
        Assert.Empty(hidden.Items);
    }

    [Fact]
    public async Task Schedule_respects_manager_and_published_visibility()
    {
        db.CmScheduleBaselines.AddRange(
            new CmScheduleBaseline { Id = 1, OperationalProjectId = 1 },
            new CmScheduleBaseline { Id = 2, OperationalProjectId = 2 },
            new CmScheduleBaseline { Id = 3, OperationalProjectId = 2, Status = "Published" },
            new CmScheduleBaseline { Id = 4, OperationalProjectId = 3, Status = "Published" });
        await db.SaveChangesAsync();
        var result = await service.ListAsync("plan", new(), 7, default);
        Assert.Equal(new[] { 3, 1 }, result.Items.Select(x => x.Id));
    }

    public void Dispose() => db.Dispose();
}
