using JeemzuApi.DTOs;
using JeemzuApi.Services;

namespace JeemzuApi.Tests;

public sealed class BudgetForecastEngineTests
{
    [Fact]
    public void ForecastKeepsFixedTransfersAndBillTimingAlignedByDay()
    {
        var budget = new BudgetDataDto
        {
            People =
            [
                new BudgetPersonDto
                {
                    Id = "person-1",
                    Name = "Alex",
                    PersonalBalanceCents = 0,
                    PayPeriods =
                    [
                        new BudgetPayPeriodDto
                        {
                            Id = "period-1",
                            Cadence = "weekly",
                            AnchorISO = "2026-01-05",
                            PerPaycheckCents = 100_000,
                        },
                    ],
                },
            ],
            Bills =
            [
                new BudgetBillDto
                {
                    Id = "rent",
                    Name = "Rent",
                    AmountCents = 5_000,
                    DueDay = 10,
                    PaidFrom = "shared",
                    Frequency = "monthly",
                },
            ],
            EssentialsBalanceCents = 10_000,
            AutopayBalanceCents = 20_000,
            DebtStrategy = "minimum",
            PlanSettings = new BudgetPlanSettingsDto
            {
                EssentialsCushionCents = 0,
                AutopayCushionCents = 0,
                PersonalCushionCents = 0,
                Smoothing = "top-up",
            },
            ConfirmedPlan = new BudgetConfirmedPlanDto
            {
                ConfirmedISO = "2026-01-01",
                Transfers =
                [
                    new BudgetPersonTransferDto
                    {
                        PersonId = "person-1",
                        EssentialsPerPaycheckCents = 20_000,
                        AutopayPerPaycheckCents = 30_000,
                    },
                ],
            },
        };

        var forecast = BudgetForecastEngine.Calculate(budget, new DateOnly(2026, 1, 5));

        var payday = forecast.Days.Single(day => day.DateISO == "2026-01-05");
        Assert.Equal(30_000, payday.EssentialsBalanceCents);
        Assert.Equal(50_000, payday.AutopayBalanceCents);
        Assert.Equal(50_000, payday.People[0].BalanceCents);
        var rentDay = forecast.Days.Single(day => day.DateISO == "2026-01-10");
        Assert.Equal(5_000, rentDay.EssentialsOutflowCents);
        Assert.Equal(25_000, rentDay.EssentialsBalanceCents);
        var nextPayday = forecast.Days.Single(day => day.DateISO == "2026-01-12");
        Assert.Equal(45_000, nextPayday.EssentialsBalanceCents);
    }

    [Fact]
    public void RecommendedTransfersUseTheTwelveMonthRecurringCost()
    {
        var budget = new BudgetDataDto
        {
            People =
            [
                new BudgetPersonDto
                {
                    Id = "person-1",
                    Name = "Alex",
                    PayPeriods =
                    [
                        new BudgetPayPeriodDto
                        {
                            Id = "period-1",
                            Cadence = "weekly",
                            AnchorISO = "2026-01-05",
                            PerPaycheckCents = 100_000,
                        },
                    ],
                },
            ],
            Bills =
            [
                new BudgetBillDto
                {
                    Id = "rent",
                    Name = "Rent",
                    AmountCents = 10_000,
                    DueDay = 10,
                    PaidFrom = "shared",
                    Frequency = "monthly",
                },
            ],
            DebtStrategy = "minimum",
            PlanSettings = new BudgetPlanSettingsDto
            {
                EssentialsCushionCents = 0,
                AutopayCushionCents = 0,
                PersonalCushionCents = 0,
                Smoothing = "top-up",
            },
        };

        var forecast = BudgetForecastEngine.Calculate(budget, new DateOnly(2026, 1, 1));

        Assert.Equal(2_400, forecast.RecommendedTransfers.Single().EssentialsPerPaycheckCents);
    }

    [Fact]
    public void ActionAlertsIncludeUpcomingShortfallsAndOverdueCheckInsOnly()
    {
        var budget = new BudgetDataDto
        {
            Bills =
            [
                new BudgetBillDto
                {
                    Id = "rent",
                    Name = "Rent",
                    AmountCents = 50_000,
                    DueDay = 15,
                    PaidFrom = "shared",
                    Frequency = "monthly",
                },
            ],
            PlanSettings = new BudgetPlanSettingsDto
            {
                EssentialsCushionCents = 25_000,
                AutopayCushionCents = 25_000,
                PersonalCushionCents = 25_000,
                Smoothing = "top-up",
            },
            ActionAlertsEnabledOnISO = "2026-01-01",
        };

        var shortfall = BudgetAlertEngine.FindActions(budget, new DateOnly(2026, 1, 1));
        var overdue = BudgetAlertEngine.FindActions(budget, new DateOnly(2026, 2, 2));

        Assert.Contains(shortfall, item => item.StartsWith("Essentials may fall below", StringComparison.Ordinal));
        Assert.Contains(overdue, item => item == "Your monthly balance check-in is overdue.");
    }

    [Fact]
    public void ForecastShiftsSemimonthlyWeekendPayAndIncludesPersonalEvents()
    {
        var budget = new BudgetDataDto
        {
            People =
            [
                new BudgetPersonDto
                {
                    Id = "person-1",
                    Name = "Alex",
                    PayPeriods =
                    [
                        new BudgetPayPeriodDto
                        {
                            Id = "period-1",
                            Cadence = "semimonthly",
                            AnchorISO = "2026-01-01",
                            PayDays = [15, 31],
                            PerPaycheckCents = 100_000,
                        },
                    ],
                },
            ],
            OneOffs =
            [
                new BudgetOneOffDto
                {
                    Id = "refund",
                    Kind = "income",
                    Name = "Refund",
                    AmountCents = 20_000,
                    DateISO = "2026-01-20",
                    Account = "personal",
                    PersonId = "person-1",
                },
            ],
            PersonalExpenses =
            [
                new BudgetPersonalExpenseDto
                {
                    Id = "groceries",
                    Name = "Groceries",
                    AmountCents = 5_000,
                    DateISO = "2026-01-20",
                    Frequency = "once",
                    PersonId = "person-1",
                },
            ],
            DebtStrategy = "minimum",
            PlanSettings = new BudgetPlanSettingsDto
            {
                EssentialsCushionCents = 0,
                AutopayCushionCents = 0,
                PersonalCushionCents = 0,
                Smoothing = "top-up",
            },
            ConfirmedPlan = new BudgetConfirmedPlanDto
            {
                ConfirmedISO = "2026-01-01",
                Transfers =
                [
                    new BudgetPersonTransferDto
                    {
                        PersonId = "person-1",
                        EssentialsPerPaycheckCents = 10_000,
                        AutopayPerPaycheckCents = 5_000,
                    },
                ],
            },
        };

        var forecast = BudgetForecastEngine.Calculate(budget, new DateOnly(2026, 1, 1));

        var firstPayday = forecast.Days.Single(day => day.DateISO == "2026-01-15");
        Assert.Equal(10_000, firstPayday.EssentialsDepositCents);
        Assert.Equal(5_000, firstPayday.AutopayDepositCents);
        Assert.Equal(85_000, firstPayday.People[0].BalanceCents);
        var shiftedPayday = forecast.Days.Single(day => day.DateISO == "2026-01-30");
        Assert.Equal(85_000, shiftedPayday.People[0].DepositCents);
        var eventDay = forecast.Days.Single(day => day.DateISO == "2026-01-20");
        Assert.Equal(20_000, eventDay.People[0].DepositCents);
        Assert.Equal(5_000, eventDay.People[0].OutflowCents);
        Assert.Equal(100_000, eventDay.People[0].BalanceCents);
    }

    [Fact]
    public void ForecastHorizonMatchesClientCalendarOverflowOnLeapDay()
    {
        var forecast = BudgetForecastEngine.Calculate(new BudgetDataDto(), new DateOnly(2024, 2, 29));

        Assert.Equal("2025-02-28", forecast.EndISO);
    }
}
