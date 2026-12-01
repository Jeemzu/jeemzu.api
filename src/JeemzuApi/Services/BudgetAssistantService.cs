using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using JeemzuApi.DTOs;
using Microsoft.SemanticKernel;
using Microsoft.SemanticKernel.ChatCompletion;
using Microsoft.SemanticKernel.Connectors.OpenAI;

namespace JeemzuApi.Services;

internal sealed record BudgetRouterDecision(string Intent, string Reasoning);
internal sealed record BudgetAnalystAnswer(string Answer);

public sealed class BudgetAssistantUnavailableException : Exception
{
    public BudgetAssistantUnavailableException() : base("The Budgetize assistant is not configured.") { }
}

public sealed class BudgetAssistantService(IAiClientProvider clients) : IBudgetAssistantService
{
    /// <summary>Series per labeling call; larger statements are split into parallel calls.</summary>
    public const int LabelBatchSize = 80;

    private static readonly JsonSerializerOptions ModelJson = new(JsonSerializerDefaults.Web)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };

    private static readonly Regex Category = new("^[a-z][a-z0-9 &/-]{0,59}$", RegexOptions.CultureInvariant);
    private static readonly HashSet<string> LifeEventKinds =
        ["job_start", "job_end", "move", "bill_start", "bill_end", "income_change", "other"];
    private static readonly HashSet<string> SeriesKinds = ["bill", "subscription", "income", "transfer", "ignore"];

    private async Task<AiClient> Client(Guid userId, CancellationToken ct) =>
        await clients.GetClientAsync(userId, ct) ?? throw new BudgetAssistantUnavailableException();

    public async Task<BudgetChatResult> ChatAsync(Guid userId, BudgetChatRequest request, CancellationToken ct)
    {
        var client = await Client(userId, ct);
        var context = BudgetAssistantContext.Build(request);
        var route = await Complete<BudgetRouterDecision>(client, BudgetAssistantPrompts.Router, context, ct);
        if (!BudgetProposalValidator.Text(route.Reasoning, 2000))
            throw new InvalidDataException("The model returned invalid routing metadata.");
        switch (route.Intent)
        {
            case "question":
                var answer = await Complete<BudgetAnalystAnswer>(client, BudgetAssistantPrompts.Analyst, context, ct);
                if (string.IsNullOrWhiteSpace(answer.Answer)) throw new InvalidDataException("The model returned an empty answer.");
                return new(answer.Answer, route.Intent, null, null);
            case "change_request":
                var proposal = await Complete<BudgetProposal>(client, BudgetAssistantPrompts.Planner, context, ct);
                return BudgetProposalValidator.Compose(proposal, request.Budget);
            case "unsupported":
                var gap = await Complete<BudgetCapabilityGapResponse>(client, BudgetAssistantPrompts.Gap, context, ct);
                if (!BudgetProposalValidator.Text(gap.Request, 2000) || !BudgetProposalValidator.Text(gap.Reason, 2000) ||
                    !BudgetProposalValidator.Text(gap.SuggestedFeature, 120))
                    throw new InvalidDataException("The model returned an invalid capability gap.");
                gap = gap with { SuggestedFeature = gap.SuggestedFeature.Trim().ToLowerInvariant() };
                return new(gap.Reason, route.Intent, null, gap);
            default:
                throw new InvalidDataException("The model returned an unsupported route.");
        }
    }

    public async Task<BudgetTimelineResult> TimelineAsync(Guid userId, BudgetTimelineRequest request, CancellationToken ct)
    {
        var client = await Client(userId, ct);
        var context = JsonSerializer.Serialize(new
        {
            request.Today,
            People = request.Budget.People.Select(person => new { person.Id, person.Name }),
            ExistingEvents = request.Budget.LifeEvents,
            Notes = request.Notes,
        }, BudgetAssistantContext.JsonOptions);
        var draft = await Complete<BudgetTimelineDraft>(client, BudgetAssistantPrompts.Timeline, context, ct, capabilities: false);
        var kept = new List<BudgetLifeEventDraft>();
        var dropped = new List<string>();
        foreach (var item in draft.Events ?? [])
        {
            var reason = item is null ? "the event was null"
                : !BudgetAssistantContext.IsDate(item.DateISO) ? "it has no real date"
                : !LifeEventKinds.Contains(item.Kind) ? "its kind is not supported"
                : !BudgetProposalValidator.Text(item.Note, 500) ? "its note is empty or too long"
                : item.PersonId is not null && !request.Budget.People.Any(person => person.Id == item.PersonId) ? "it names an unknown person"
                : null;
            if (reason is null) kept.Add(item! with { Note = item!.Note.Trim() });
            else dropped.Add($"Skipped \"{Snippet(item?.Note)}\": {reason}.");
        }
        return new(kept.OrderBy(item => item.DateISO, StringComparer.Ordinal).ToArray(), dropped.ToArray());
    }

    public async Task<BudgetSeriesLabelResult> LabelSeriesAsync(Guid userId, BudgetSeriesLabelRequest request, CancellationToken ct)
    {
        var client = await Client(userId, ct);
        var budget = request.Budget;
        var batches = request.Series.Chunk(LabelBatchSize).Select(async batch =>
        {
            var context = JsonSerializer.Serialize(new
            {
                request.Today,
                People = budget.People.Select(person => new
                {
                    person.Id,
                    person.Name,
                    PayPeriods = person.PayPeriods.Select(period => new
                    {
                        period.Id, period.Label, period.Cadence, period.AnchorISO, period.EndISO, period.PerPaycheckCents,
                    }),
                }),
                Bills = budget.Bills.Select(bill => new
                {
                    bill.Id, bill.Name, bill.Category, bill.AmountCents, bill.Frequency, bill.StartISO, bill.EndISO,
                }),
                budget.LifeEvents,
                Series = batch,
            }, BudgetAssistantContext.JsonOptions);
            var draft = await Complete<BudgetSeriesLabelDraft>(client, BudgetAssistantPrompts.SeriesLabels, context, ct, capabilities: false);
            return (batch, draft.Labels ?? []);
        });
        var labels = new List<BudgetSeriesLabel>();
        var dropped = new List<string>();
        foreach (var (batch, drafts) in await Task.WhenAll(batches))
        {
            var ids = batch.Select(series => series.Id).ToHashSet(StringComparer.Ordinal);
            foreach (var label in drafts)
            {
                var reason = label is null ? "the label was null" : ValidateLabel(label, ids, budget);
                if (reason is not null)
                {
                    dropped.Add($"Series {(label?.SeriesId is { } id && ids.Contains(id) ? id : "unknown")}: {reason}.");
                    continue;
                }
                ids.Remove(label!.SeriesId);
                var kind = label.Kind;
                labels.Add(label with
                {
                    Label = label.Label.Trim(),
                    Note = label.Note.Trim(),
                    Category = kind is "bill" or "subscription" ? label.Category?.Trim().ToLowerInvariant() : null,
                    PersonId = kind == "income" ? label.PersonId : null,
                    Employer = kind == "income" ? label.Employer?.Trim() : null,
                    MatchBillId = kind is "bill" or "subscription" ? label.MatchBillId : null,
                    MatchPayPeriodId = kind == "income" ? label.MatchPayPeriodId : null,
                });
            }
        }
        return new(labels.ToArray(), dropped.ToArray());
    }

    private static string? ValidateLabel(BudgetSeriesLabel label, HashSet<string> pending, BudgetDataDto budget)
    {
        if (label.SeriesId is null || !pending.Contains(label.SeriesId)) return "it names an unknown or repeated series";
        if (!SeriesKinds.Contains(label.Kind)) return "its kind is not supported";
        if (!BudgetProposalValidator.Text(label.Label, 200)) return "its label is empty or too long";
        if ((label.Note?.Length ?? 0) > 500 || label.Note is null) return "its note is too long";
        if (label.Category is not null && !Category.IsMatch(label.Category.Trim().ToLowerInvariant()))
            return "its category is invalid";
        if (label.Employer is not null && !BudgetProposalValidator.Text(label.Employer, 200)) return "its employer is invalid";
        var person = label.PersonId is null ? null : budget.People.Find(item => item.Id == label.PersonId);
        if (label.PersonId is not null && person is null) return "it names an unknown person";
        if (label.MatchBillId is not null && !budget.Bills.Any(bill => bill.Id == label.MatchBillId))
            return "it matches an unknown bill";
        if (label.MatchPayPeriodId is not null &&
            !(person?.PayPeriods ?? budget.People.SelectMany(item => item.PayPeriods).ToList()).Any(period => period.Id == label.MatchPayPeriodId))
            return "it matches an unknown pay period";
        if (label.LifeEventId is not null && !budget.LifeEvents.Any(item => item.Id == label.LifeEventId))
            return "it names an unknown life event";
        return null;
    }

    private static string Snippet(string? text) =>
        string.IsNullOrWhiteSpace(text) ? "event" : text.Length <= 40 ? text.Trim() : text[..40].Trim() + "…";

    private static async Task<T> Complete<T>(AiClient client, string instructions, string context, CancellationToken ct, bool capabilities = true)
    {
        var history = new ChatHistory();
        history.AddSystemMessage(capabilities
            ? $"{BudgetAssistantPrompts.Safety}\n{BudgetAssistantPrompts.Capabilities}\n{instructions}"
            : $"{BudgetAssistantPrompts.Safety}\n{instructions}");
        history.AddUserMessage(context);
        var settings = new OpenAIPromptExecutionSettings { ResponseFormat = typeof(T), MaxTokens = client.MaxOutputTokens };
        if (client.ModelId.StartsWith("gpt-6", StringComparison.Ordinal))
        {
#pragma warning disable OPENAI001 // The SDK's extensible reasoning value supports "none"; SK's string allowlist predates it.
            settings.ReasoningEffort = new OpenAI.Chat.ChatReasoningEffortLevel("none");
#pragma warning restore OPENAI001
        }
        var response = await client.Chat.GetChatMessageContentAsync(history, settings, cancellationToken: ct);
        try
        {
            return JsonSerializer.Deserialize<T>(response.Content ?? "", ModelJson)
                ?? throw new InvalidDataException("The budget model returned no structured response.");
        }
        catch (JsonException exception)
        {
            throw new InvalidDataException("The budget model returned invalid structured output.", exception);
        }
    }
}

public static class BudgetAssistantRegistration
{
    /// <summary>
    /// Registers Budgetize AI with its own <c>BudgetAssistant:*</c> settings. A missing key is not a startup
    /// error: endpoints return "not configured" instead, and the site chat key is never used.
    /// </summary>
    public static IServiceCollection AddBudgetAssistant(this IServiceCollection services, IConfiguration configuration)
    {
        var options = configuration.GetSection(BudgetAssistantOptions.Section).Get<BudgetAssistantOptions>() ?? new();
        services.AddSingleton(options);
        services.AddSingleton<IAiClientProvider>(new OwnerAiClientProvider(options));
        return services.AddScoped<IBudgetAssistantService, BudgetAssistantService>();
    }
}