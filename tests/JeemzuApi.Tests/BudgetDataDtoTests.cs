using System.Text.Json;
using JeemzuApi.DTOs;

namespace JeemzuApi.Tests;

public sealed class BudgetDataDtoTests
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    [Fact]
    public void PassesLegacyScheduleThroughForClientMigration()
    {
        const string legacy = """
            {"people":[{"id":"p","name":"You","schedule":[{"year":2026,"month":0,"paycheckCount":4,"perPaycheckCents":100000}],"personalBalanceCents":0}],
             "bills":[],"debts":[],"overrides":[],"oneOffs":[],"personalExpenses":[],"essentialsBalanceCents":0,"autopayBalanceCents":0}
            """;
        var json = JsonSerializer.Serialize(JsonSerializer.Deserialize<BudgetDataDto>(legacy, Web), Web);
        using var doc = JsonDocument.Parse(json);
        var person = doc.RootElement.GetProperty("people")[0];
        Assert.Equal(100000, person.GetProperty("schedule")[0].GetProperty("perPaycheckCents").GetInt32());
        Assert.False(doc.RootElement.TryGetProperty("planSettings", out _));
    }

    [Fact]
    public void RoundTripsPayPeriodsAndPlanWithoutLegacySchedule()
    {
        var data = new BudgetDataDto
        {
            People = [new() { Id = "p", Name = "You", PayPeriods = [new() { Id = "pay", Label = "Acme", Cadence = "semimonthly", AnchorISO = "2026-01-15", PayDays = [15, 31], PerPaycheckCents = 200000 }] }],
            PlanSettings = new() { EssentialsCushionCents = 25000, AutopayCushionCents = 25000, PersonalCushionCents = 0, Smoothing = "raise" },
            ConfirmedPlan = new() { ConfirmedISO = "2026-01-10", Smoothing = "raise", Transfers = [new() { PersonId = "p", EssentialsPerPaycheckCents = 50000, AutopayPerPaycheckCents = 30000 }] },
        };
        var json = JsonSerializer.Serialize(data, Web);
        Assert.DoesNotContain("\"schedule\"", json);
        var back = JsonSerializer.Deserialize<BudgetDataDto>(json, Web)!;
        Assert.Equal([15, 31], back.People[0].PayPeriods[0].PayDays);
        Assert.Equal("raise", back.PlanSettings!.Smoothing);
        Assert.Equal(30000, back.ConfirmedPlan!.Transfers[0].AutopayPerPaycheckCents);
    }
}
