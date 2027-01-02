using FinanceTracker.Application.Features.Accruals;
using FinanceTracker.Application.Features.Dashboard;
using FinanceTracker.Application.Features.Projects;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace FinanceTracker.Api.Controllers;

[ApiController]
[Authorize]
[Route("api/v1/projects")]
public sealed class ProjectsController : ControllerBase
{
    [HttpGet]
    public Task<PagedResult<ProjectDto>> GetPaged([FromQuery] ProjectFilterRequest filter,
        [FromServices] ProjectService service, CancellationToken ct) => service.GetPagedAsync(filter, ct);

    [HttpGet("{id:guid}")]
    public Task<ProjectDto> GetById(Guid id, [FromServices] ProjectService service, CancellationToken ct) => service.GetByIdAsync(id, ct);

    [HttpGet("{id:guid}/summary")]
    public Task<ProjectSummaryDto> GetSummary(Guid id, [FromServices] DashboardService service, CancellationToken ct) =>
        service.GetProjectSummaryAsync(id, ct);

    [HttpPost]
    public async Task<ActionResult<ProjectDto>> Create([FromBody] CreateProjectRequest request,
        [FromServices] ProjectService service, CancellationToken ct)
    {
        var project = await service.CreateAsync(request, ct);
        return CreatedAtAction(nameof(GetById), new { id = project.Id }, project);
    }

    [HttpPut("{id:guid}")]
    public Task<ProjectDto> Update(Guid id, [FromBody] UpdateProjectRequest request,
        [FromServices] ProjectService service, CancellationToken ct) => service.UpdateAsync(id, request, ct);

    [HttpPut("{id:guid}/archive")]
    public Task<ProjectDto> Archive(Guid id, [FromServices] ProjectService service, CancellationToken ct) => service.ArchiveAsync(id, ct);

    [HttpPut("{id:guid}/restore")]
    public Task<ProjectDto> Restore(Guid id, [FromServices] ProjectService service, CancellationToken ct) => service.RestoreAsync(id, ct);

    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> Delete(Guid id, [FromServices] ProjectService service, CancellationToken ct)
    {
        await service.DeleteAsync(id, ct);
        return NoContent();
    }
}
