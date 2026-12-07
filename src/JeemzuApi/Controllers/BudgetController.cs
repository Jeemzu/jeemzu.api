using System.Security.Claims;
using System.Text.Json;
using JeemzuApi.Data;
using JeemzuApi.DTOs;
using JeemzuApi.Models;
using JeemzuApi.Services;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.SemanticKernel;

namespace JeemzuApi.Controllers;

/// <summary>
/// Load and save the authenticated user's personal budget. Each user has their
/// own budget — the owner is always taken from the JWT, never from the request.
/// </summary>
[ApiController]
[Route("api/budget")]
[Authorize]
public class BudgetController : ControllerBase
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    private readonly AppDbContext _db;
    private readonly IBudgetAssistantService _assistant;
    private readonly ILogger<BudgetController> _logger;

    public BudgetController(
        AppDbContext db,
        IBudgetAssistantService assistant,
        ILogger<BudgetController> logger)
    {
        _db = db;
        _assistant = assistant;
        _logger = logger;
    }

    /// <summary>Indicates that workbook snapshots are supported by this API.</summary>
    [HttpGet("workbook-format")]
    public IActionResult WorkbookFormat() => Ok(new { version = 2 });

    /// <summary>Returns the saved budget, or 404 when the user has not saved one yet.</summary>
    [HttpGet]
    public async Task<ActionResult<BudgetSnapshotResponse>> GetBudget(CancellationToken ct)
    {
        var userId = await ResolveUserIdAsync(ct);
        if (userId is null) return Unauthorized();

        var snapshot = await _db.BudgetSnapshots
            .AsNoTracking()
            .FirstOrDefaultAsync(b => b.UserId == userId.Value, ct);

        if (snapshot is null) return NotFound();

        var data = JsonSerializer.Deserialize<BudgetDataDto>(snapshot.DataJson, JsonOptions) ?? new BudgetDataDto();
        return Ok(new BudgetSnapshotResponse
        {
            Data = data,
            Revision = snapshot.Revision,
            UpdatedAt = snapshot.UpdatedAt,
        });
    }

    /// <summary>
    /// Saves the budget. Send the revision from the last load or save; a null
    /// revision creates the first budget. A mismatch means another device saved
    /// in the meantime, so the save is rejected instead of overwriting it.
    /// </summary>
    [HttpPut]
    [RequestSizeLimit(1_000_000)]
    public async Task<ActionResult<BudgetSnapshotResponse>> SaveBudget(
        [FromBody] SaveBudgetRequest request,
        CancellationToken ct)
    {
        var userId = await ResolveUserIdAsync(ct);
        if (userId is null) return Unauthorized();

        // Re-serialize the validated DTO so only known fields are ever stored.
        var json = JsonSerializer.Serialize(request.Data, JsonOptions);
        var revision = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;

        if (request.Revision is null)
        {
            _db.BudgetSnapshots.Add(new BudgetSnapshot
            {
                UserId = userId.Value,
                DataJson = json,
                Revision = revision,
                CreatedAt = now,
                UpdatedAt = now,
            });

            try
            {
                await _db.SaveChangesAsync(ct);
            }
            catch (DbUpdateException)
            {
                return Conflict(new { message = "A budget already exists. Reload it before saving." });
            }
        }
        else
        {
            var rows = await _db.BudgetSnapshots
                .Where(b => b.UserId == userId.Value && b.Revision == request.Revision.Value)
                .ExecuteUpdateAsync(setters => setters
                    .SetProperty(b => b.DataJson, json)
                    .SetProperty(b => b.Revision, revision)
                    .SetProperty(b => b.UpdatedAt, now), ct);

            if (rows == 0)
            {
                return Conflict(new { message = "This budget was changed elsewhere. Reload before saving." });
            }
        }

        return Ok(new BudgetSnapshotResponse
        {
            Data = request.Data,
            Revision = revision,
            UpdatedAt = now,
        });
    }

    /// <summary>Permanently deletes the saved budget. Idempotent: 204 even when none exists.</summary>
    [HttpDelete]
    public async Task<IActionResult> DeleteBudget(CancellationToken ct)
    {
        var userId = await ResolveUserIdAsync(ct);
        if (userId is null) return Unauthorized();

        await _db.BudgetSnapshots
            .Where(b => b.UserId == userId.Value)
            .ExecuteDeleteAsync(ct);

        return NoContent();
    }

    /// <summary>Computes a deterministic server-side daily forecast for the submitted budget.</summary>
    [HttpPost("forecast")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    [ProducesResponseType<BudgetForecastResponse>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<BudgetForecastResponse>> Forecast(
        [FromBody] BudgetForecastRequest request, CancellationToken ct)
    {
        var userId = await ResolveUserIdAsync(ct);
        if (userId is null) return Unauthorized();
        if (!BudgetAssistantContext.IsDate(request.Today))
            return Problem(statusCode: 400, detail: "Today must be a real yyyy-mm-dd calendar date.");
        if (BudgetAssistantContext.ValidateBudget(request.Budget) is { } invalid)
            return Problem(statusCode: 400, detail: invalid);
        try
        {
            var start = BudgetForecastEngine.TryDate(request.Budget.ProjectionStartISO, out var projectionStart)
                ? projectionStart
                : DateOnly.ParseExact(request.Today, "yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture);
            return Ok(BudgetForecastEngine.Calculate(request.Budget, start));
        }
        catch (OverflowException)
        {
            return Problem(statusCode: 400, detail: "The budget is too large to calculate safely.");
        }
    }

    /// <summary>
    /// Asks the assistant about the budget. The budget travels in the request rather
    /// than being read from the database, so unsaved edits are visible; the assistant
    /// only ever proposes changes, it never writes anything here. Requires an
    /// Admin token and a current Admin role on the account.
    /// </summary>
    [HttpPost("chat")]
    [Authorize(Roles = "Admin")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    [ProducesResponseType<BudgetChatResult>(StatusCodes.Status200OK)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status502BadGateway)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status503ServiceUnavailable)]
    [ProducesResponseType<ProblemDetails>(StatusCodes.Status504GatewayTimeout)]
    public Task<ActionResult<BudgetChatResult>> Chat([FromBody] BudgetChatRequest request, CancellationToken ct) =>
        RunAssistant(BudgetAssistantContext.Validate(request), (userId, token) => _assistant.ChatAsync(userId, request, token),
            "chat", logDetails: true, ct);

    /// <summary>Drafts dated life events from free-text notes for the user to review and save.</summary>
    [HttpPost("timeline")]
    [Authorize(Roles = "Admin")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    [ProducesResponseType<BudgetTimelineResult>(StatusCodes.Status200OK)]
    public Task<ActionResult<BudgetTimelineResult>> Timeline([FromBody] BudgetTimelineRequest request, CancellationToken ct) =>
        RunAssistant(
            BudgetAssistantContext.IsDate(request.Today) ? BudgetAssistantContext.ValidateBudget(request.Budget) : "Today must be a real yyyy-mm-dd calendar date.",
            (userId, token) => _assistant.TimelineAsync(userId, request, token), "timeline", logDetails: false, ct);

    /// <summary>
    /// Labels recurring statement series already detected and redacted in the browser. Amounts,
    /// dates, cadence and status stay as computed in code; the result is only a suggestion.
    /// </summary>
    [HttpPost("statements/label")]
    [Authorize(Roles = "Admin")]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    [ProducesResponseType<BudgetSeriesLabelResult>(StatusCodes.Status200OK)]
    public Task<ActionResult<BudgetSeriesLabelResult>> LabelSeries([FromBody] BudgetSeriesLabelRequest request, CancellationToken ct)
    {
        var error = !BudgetAssistantContext.IsDate(request.Today) ? "Today must be a real yyyy-mm-dd calendar date."
            : request.Series.Any(series => series is null) ? "Series cannot contain null entries."
            : request.Series.Select(series => series.Id).Distinct(StringComparer.Ordinal).Count() != request.Series.Count ? "Series IDs must be unique."
            : request.Series.Any(series => !BudgetAssistantContext.IsDate(series.FirstISO) || !BudgetAssistantContext.IsDate(series.LastISO) ||
                string.CompareOrdinal(series.FirstISO, series.LastISO) > 0) ? "Series dates must be real and in order."
            : BudgetAssistantContext.ValidateBudget(request.Budget);
        return RunAssistant(error, (userId, token) => _assistant.LabelSeriesAsync(userId, request, token),
            "statement labeling", logDetails: false, ct, TimeSpan.FromMinutes(3));
    }

    /// <summary>
    /// Deterministically validates a proposal built in the browser (no AI). Unlike model output,
    /// it may carry the user's explicit confirmation of overlapping bills.
    /// </summary>
    [HttpPost("proposal/validate")]
    [Authorize(Roles = "Admin")]
    [ProducesResponseType<BudgetProposalCheck>(StatusCodes.Status200OK)]
    public async Task<ActionResult<BudgetProposalCheck>> ValidateProposal(
        [FromBody] BudgetProposalValidateRequest request, CancellationToken ct)
    {
        var user = await ResolveUserAsync(ct);
        if (user is null) return Unauthorized();
        if (user.Role != "Admin") return Forbid();
        var error = BudgetAssistantContext.ValidateBudget(request.Budget);
        if (error is not null) return Problem(statusCode: 400, detail: error);
        return Ok(BudgetProposalValidator.Check(request.Proposal, request.Budget, userConfirmed: true));
    }

    private async Task<ActionResult<T>> RunAssistant<T>(
        string? validationError, Func<Guid, CancellationToken, Task<T>> run, string feature, bool logDetails,
        CancellationToken ct, TimeSpan? deadline = null)
    {
        var user = await ResolveUserAsync(ct);
        if (user is null) return Unauthorized();
        if (user.Role != "Admin") return Forbid();
        if (validationError is not null) return Problem(statusCode: 400, detail: validationError);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(deadline ?? TimeSpan.FromSeconds(90));
        try
        {
            return Ok(await run(user.Id, timeout.Token));
        }
        catch (BudgetAssistantUnavailableException)
        {
            _logger.LogWarning("Budgetize assistant is not configured (BudgetAssistant:OpenAIApiKey).");
            return Problem(statusCode: 503, title: "Assistant not configured",
                detail: "The Budgetize assistant is not configured. Set BudgetAssistant:OpenAIApiKey on the server.");
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            _logger.LogWarning("Budget assistant {Feature} request timed out.", feature);
            return Problem(statusCode: 504, detail: "The Budgetize assistant timed out. Your budget is unchanged; try again.");
        }
        catch (Exception ex) when (ex is HttpOperationException or HttpRequestException or InvalidDataException)
        {
            // Statement and note content is personal; log only the failure type for those features.
            if (logDetails) _logger.LogWarning(ex, "Budget assistant {Feature} failed.", feature);
            else _logger.LogWarning("Budget assistant {Feature} failed ({ErrorType}).", feature, ex.GetType().Name);
            return Problem(statusCode: 502, detail: "The Budgetize assistant could not produce a valid response. Your budget is unchanged; try again.");
        }
    }
    /// <summary>
    /// Records something the assistant could not do, so unmet demand becomes a
    /// backlog instead of vanishing into a chat transcript.
    /// </summary>
    [HttpPost("gaps")]
    public async Task<IActionResult> LogGap([FromBody] LogBudgetGapRequest request, CancellationToken ct)
    {
        var userId = await ResolveUserIdAsync(ct);
        if (userId is null) return Unauthorized();

        _db.BudgetCapabilityGaps.Add(new BudgetCapabilityGap
        {
            UserId = userId.Value,
            RequestText = request.Request,
            Reason = request.Reason,
            SuggestedFeature = request.SuggestedFeature.Trim().ToLowerInvariant(),
        });
        await _db.SaveChangesAsync(ct);

        return NoContent();
    }

    private async Task<Guid?> ResolveUserIdAsync(CancellationToken ct)
        => (await ResolveUserAsync(ct))?.Id;

    private async Task<User?> ResolveUserAsync(CancellationToken ct)
    {
        var username = User.FindFirstValue(ClaimTypes.Name);
        if (username is null) return null;

        return await _db.Users.FirstOrDefaultAsync(u => u.Username == username, ct);
    }
}
