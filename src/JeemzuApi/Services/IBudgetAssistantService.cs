using JeemzuApi.DTOs;

namespace JeemzuApi.Services;

public interface IBudgetAssistantService
{
    Task<BudgetChatResult> ChatAsync(Guid userId, BudgetChatRequest request, CancellationToken ct);
    Task<BudgetTimelineResult> TimelineAsync(Guid userId, BudgetTimelineRequest request, CancellationToken ct);
    Task<BudgetSeriesLabelResult> LabelSeriesAsync(Guid userId, BudgetSeriesLabelRequest request, CancellationToken ct);
}