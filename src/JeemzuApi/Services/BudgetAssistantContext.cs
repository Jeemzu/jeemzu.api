using System.Globalization;
using System.Text.Json;
using JeemzuApi.DTOs;

namespace JeemzuApi.Services;

public static class BudgetAssistantContext
{
    internal static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    internal static bool IsDate(string? value) => value is { Length: 10 } &&
        DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out _);

    /// <summary>Checks collection shape so operations can be validated by id.</summary>
    public static string? ValidateBudget(BudgetDataDto budget)
    {
        if (budget.People.Any(person => person is null || person.PayPeriods is null || person.PayPeriods.Any(period => period is null || period.PayDays is null)) ||
            budget.Bills.Any(item => item is null) || budget.Debts.Any(item => item is null) ||
            budget.Overrides.Any(item => item is null) || budget.OneOffs.Any(item => item is null) ||
            budget.PersonalExpenses.Any(item => item is null) || budget.LifeEvents is null || budget.LifeEvents.Any(item => item is null))
            return "Budget collections cannot contain null entries.";
        if (budget.CheckIns is null || budget.CheckIns.Any(item => item is null) ||
            budget.CheckIns.Any(item => !IsDate(item.CheckedISO) || item.People is null || item.People.Any(person => person is null)) ||
            budget.CheckIns.Select(item => item.Id).Distinct(StringComparer.Ordinal).Count() != budget.CheckIns.Count)
            return "Budget check-ins cannot contain invalid or null entries.";
        if (budget.ActionAlertsEnabledOnISO is not null && !IsDate(budget.ActionAlertsEnabledOnISO))
            return "The Budgetize alert start date must be a real yyyy-mm-dd calendar date.";
        IEnumerable<string>[] collections = [
            budget.People.Select(item => item.Id), budget.Bills.Select(item => item.Id),
            budget.Debts.Select(item => item.Id), budget.Overrides.Select(item => item.Id),
            budget.OneOffs.Select(item => item.Id), budget.PersonalExpenses.Select(item => item.Id),
            budget.LifeEvents.Select(item => item.Id),
            .. budget.People.Select(person => person.PayPeriods.Select(item => item.Id)),
        ];
        if (collections.Any(ids => ids.Distinct(StringComparer.Ordinal).Count() != ids.Count()))
            return "IDs must be unique within each budget collection before requesting assistance.";
        return null;
    }

    public static string? Validate(BudgetChatRequest request)
    {
        if (!IsDate(request.Today)) return "Today must be a real yyyy-mm-dd calendar date.";
        if (request.History is null || request.History.Any(message => message is null ||
            message.Role is not ("user" or "assistant") || string.IsNullOrWhiteSpace(message.Content)))
            return "History may contain only non-empty user and assistant messages.";
        var budget = request.Budget;
        if (ValidateBudget(budget) is { } invalid) return invalid;
        if (request.Projection.ValueKind != JsonValueKind.Object ||
            !request.Projection.TryGetProperty("weeks", out var weeks) || weeks.ValueKind != JsonValueKind.Array ||
            !request.Projection.TryGetProperty("people", out var people) || people.ValueKind != JsonValueKind.Array ||
            people.GetArrayLength() != budget.People.Count)
            return "Provide the current client projection with people and weeks.";
        var personIds = new HashSet<string>();
        foreach (var person in people.EnumerateArray())
        {
            if (person.ValueKind != JsonValueKind.Object || !person.TryGetProperty("id", out var id) ||
                id.ValueKind != JsonValueKind.String || !personIds.Add(id.GetString()!) ||
                !budget.People.Any(entry => entry.Id == id.GetString()))
                return "Projection people must match the budget's people.";
        }
        foreach (var week in weeks.EnumerateArray())
        {
            if (week.ValueKind != JsonValueKind.Object ||
                !week.TryGetProperty("startISO", out var start) || start.ValueKind != JsonValueKind.String || !IsDate(start.GetString()) ||
                !week.TryGetProperty("endISO", out var end) || end.ValueKind != JsonValueKind.String || !IsDate(end.GetString()) ||
                string.CompareOrdinal(start.GetString(), end.GetString()) > 0 ||
                !week.TryGetProperty("essentials", out var essentials) || essentials.ValueKind != JsonValueKind.Object ||
                !week.TryGetProperty("autopay", out var autopay) || autopay.ValueKind != JsonValueKind.Object ||
                !week.TryGetProperty("personal", out var personal) || personal.ValueKind != JsonValueKind.Array ||
                personal.GetArrayLength() != people.GetArrayLength())
                return "The client projection contains an invalid week.";
        }
        return null;
    }

    internal static string Build(BudgetChatRequest request) => JsonSerializer.Serialize(new
    {
        request.Today,
        request.Strategy,
        Budget = WithoutPrivateCheckInData(request.Budget),
        // Weekly totals retain all flows, balances, contribution/unknown-income flags, without duplicating daily ledgers.
        Projection = new
        {
            People = request.Projection.GetProperty("people"),
            Weeks = request.Projection.GetProperty("weeks").EnumerateArray().Select(week =>
                week.EnumerateObject().Where(property => property.Name != "days")
                    .ToDictionary(property => property.Name, property => property.Value)),
        },
        History = request.History.TakeLast(6),
        request.Question,
    }, JsonOptions);

    private static BudgetDataDto WithoutPrivateCheckInData(BudgetDataDto budget)
    {
        var copy = JsonSerializer.Deserialize<BudgetDataDto>(JsonSerializer.Serialize(budget, JsonOptions), JsonOptions)
            ?? throw new InvalidDataException("Budget data could not be copied for assistant context.");
        copy.CheckIns = [];
        copy.ActionAlertsEnabled = false;
        copy.ActionAlertsEnabledOnISO = null;
        return copy;
    }
}
