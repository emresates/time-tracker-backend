using System.ComponentModel.DataAnnotations;
using LifeTracker.Api.Common;
using LifeTracker.Api.DTOs;
using LifeTracker.Api.Models;
using LifeTracker.Api.Services;
using Microsoft.AspNetCore.Mvc;

namespace LifeTracker.Api.Controllers;

[Route("api/v1/categories")]
public sealed class CategoriesController(WorkService work) : ApiControllerBase
{
    [HttpGet]
    public async Task<ApiResponse<Page<CategoryView>>> List([FromQuery] ListQuery query, CancellationToken ct) =>
        ApiResponse<Page<CategoryView>>.Ok(await work.CategoriesAsync(UserId, query, ct));

    [HttpGet("{id:guid}")]
    public async Task<ApiResponse<CategoryView>> Get(Guid id, CancellationToken ct) =>
        ApiResponse<CategoryView>.Ok(await work.GetAsync<Category, CategoryView>(UserId, id, CategoryView.From, ct));

    [HttpPost]
    public async Task<ActionResult<ApiResponse<CategoryView>>> Create(CreateResource<CategoryInput> request, CancellationToken ct)
    {
        var id = request.Id ?? Guid.CreateVersion7();
        var result = await work.SaveCategoryAsync(UserId, id, 0, request.Data, ct);
        return CreatedAtAction(nameof(Get), new { id }, ApiResponse<CategoryView>.Ok(result));
    }

    [HttpPut("{id:guid}")]
    public async Task<ApiResponse<CategoryView>> Update(Guid id, UpdateResource<CategoryInput> request, CancellationToken ct) =>
        ApiResponse<CategoryView>.Ok(await work.SaveCategoryAsync(UserId, id, request.Version, request.Data, ct));

    [HttpDelete("{id:guid}")]
    public async Task<IActionResult> Delete(Guid id, [FromQuery, Range(1, long.MaxValue)] long version, CancellationToken ct)
    {
        await work.DeleteAsync(UserId, nameof(Category), id, version, ct);
        return NoContent();
    }
}
