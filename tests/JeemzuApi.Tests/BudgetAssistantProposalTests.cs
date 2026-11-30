using System.Text.Json;
using JeemzuApi.DTOs;
using JeemzuApi.Services;

namespace JeemzuApi.Tests;

public sealed class BudgetAssistantProposalTests
{
    private static BudgetOp Op(string name) => new() { Op = name, Rationale = "You requested this change." };

    public static IEnumerable<object[]> ValidOperations()
    {
        yield return [Op("add_override") with { TargetKind = "bill", TargetId = "rent", FromISO = "2026-10-01", ToISO = "2026-11-30", Mode = "skip" }];
        yield return [Op("add_override") with { TargetKind = "debt", TargetId = "card", FromISO = "2026-10-01", ToISO = "2026-10-01", Mode = "amount", AmountCents = 0 }];
        yield return [Op("remove_override") with { TargetId = "override" }];
        yield return [Op("add_one_off") with { Kind = "income", Name = "Bonus", AmountCents = 50000, DateISO = "2026-10-15", Account = "personal", PersonId = "person" }];
        yield return [Op("remove_one_off") with { TargetId = "bonus" }];
        yield return [Op("add_bill") with { Name = "New bill", AmountCents = 1000, DueDay = 31, PaidFrom = "autopay", Frequency = "weekly", AnchorISO = "2026-10-01" }];
        yield return [Op("update_bill") with { TargetId = "rent", AmountCents = 130000 }];
        yield return [Op("remove_bill") with { TargetId = "rent" }];
        yield return [Op("update_debt") with { TargetId = "card", AmountCents = 2000 }];
        yield return [Op("update_person") with { TargetId = "person", Name = "New name" }];
        yield return [Op("set_month_income") with { TargetId = "person", Year = 2027, Month = 0, PerPaycheckCents = 100000 }];
        yield return [Op("set_balance") with { BalanceTarget = "personal", TargetId = "person", AmountCents = -1234 }];
        yield return [Op("set_balance") with { BalanceTarget = "essentials", AmountCents = int.MinValue }];
        yield return [Op("add_bill") with { Name = "Fiber", AmountCents = 6000, DueDay = 12, PaidFrom = "shared", Category = "internet", StartISO = "2026-11-01" }];
        yield return [Op("add_pay_period") with { TargetId = "person", Name = "Old job", Cadence = "semimonthly", AnchorISO = "2026-01-15", EndISO = "2026-09-30", PayDays = [15, 31], PerPaycheckCents = 90000 }];
        yield return [Op("end_pay_period") with { TargetId = "person", PeriodId = "pay", EndISO = "2026-12-31" }];
    }

    [Theory]
    [MemberData(nameof(ValidOperations))]
    public void PreservesEverySupportedOperationAndDoesNotMutateInput(BudgetOp op)
    {
        var budget = BudgetAssistantServiceTests.Request().Budget;
        var original = JsonSerializer.Serialize(budget);
        Assert.Null(BudgetProposalValidator.Validate(op, budget));
        var result = BudgetProposalValidator.Compose(new("Review your change.", [op]), budget);
        Assert.Equal(op, Assert.Single(result.Proposal!.Ops));
        Assert.Equal(original, JsonSerializer.Serialize(budget));
    }

    public static IEnumerable<object[]> InvalidOperations()
    {
        yield return [Op("invented")];
        yield return [Op("remove_bill") with { TargetId = "missing" }];
        yield return [Op("update_bill") with { TargetId = "rent" }];
        yield return [Op("update_bill") with { TargetId = "rent", AmountCents = -1 }];
        yield return [Op("update_bill") with { TargetId = "rent", DueDay = 32 }];
        yield return [Op("update_bill") with { TargetId = "rent", Name = " " }];
        yield return [Op("update_bill") with { TargetId = "rent", Name = new string('x', 201) }];
        yield return [Op("update_bill") with { TargetId = "rent", PaidFrom = "personal" }];
        yield return [Op("update_bill") with { TargetId = "rent", Frequency = "daily" }];
        yield return [Op("update_bill") with { TargetId = "rent", Frequency = "annual" }];
        yield return [Op("update_bill") with { TargetId = "rent", AnchorISO = "2026-02-30" }];
        yield return [Op("update_bill") with { TargetId = "rent", StartISO = "2026-11-01", EndISO = "2026-10-01" }];
        yield return [Op("update_bill") with { TargetId = "rent", BalanceTarget = "essentials", AmountCents = 10 }];
        yield return [Op("update_debt") with { TargetId = "rent", Name = "Wrong kind" }];
        yield return [Op("update_person") with { TargetId = "missing", Name = "Name" }];
        yield return [Op("remove_override") with { TargetId = "rent" }];
        yield return [Op("remove_one_off") with { TargetId = "missing" }];
        yield return [Op("set_month_income") with { TargetId = "person", Year = 2027, Month = 12, PerPaycheckCents = 1 }];
        yield return [Op("set_month_income") with { TargetId = "person", Year = 2027, Month = 0, PerPaycheckCents = 1, PaycheckCount = 0 }];
        yield return [Op("set_month_income") with { TargetId = "person", Year = 2027, Month = 0, PerPaycheckCents = -1 }];
        yield return [Op("set_balance") with { BalanceTarget = "personal", TargetId = "missing", AmountCents = -10 }];
        yield return [Op("set_balance") with { BalanceTarget = "autopay", TargetId = "person", AmountCents = 10 }];
        yield return [Op("set_balance") with { BalanceTarget = "shared", AmountCents = 10 }];
        yield return [Op("add_override") with { TargetKind = "bill", TargetId = "rent", FromISO = "2026-11-01", ToISO = "2026-10-01", Mode = "skip" }];
        yield return [Op("add_override") with { TargetKind = "bill", TargetId = "rent", FromISO = "2026-10-01", ToISO = "2026-11-01", Mode = "amount" }];
        yield return [Op("add_one_off") with { Name = "Expense", AmountCents = 10, DateISO = "2026-10-01", Kind = "expense", Account = "personal" }];
        yield return [Op("add_one_off") with { Name = "Expense", AmountCents = 10, DateISO = "2026-10-01", Kind = "expense", Account = "shared", Note = new string('x', 501) }];
        yield return [Op("add_bill") with { Name = "Fiber", AmountCents = 1, DueDay = 1, PaidFrom = "shared", Category = "Internet!" }];
        yield return [Op("add_pay_period") with { TargetId = "person", Name = "New job", Cadence = "weekly", AnchorISO = "2026-11-06", PerPaycheckCents = 1 }];
        yield return [Op("add_pay_period") with { TargetId = "person", Cadence = "semimonthly", AnchorISO = "2026-01-15", EndISO = "2026-02-28", PayDays = [15], PerPaycheckCents = 1 }];
        yield return [Op("add_pay_period") with { TargetId = "person", Cadence = "weekly", AnchorISO = "2026-01-02", EndISO = "2026-02-28", PayDays = [5], PerPaycheckCents = 1 }];
        yield return [Op("add_pay_period") with { TargetId = "ghost", Cadence = "weekly", AnchorISO = "2026-01-02", PerPaycheckCents = 1 }];
        yield return [Op("end_pay_period") with { TargetId = "person", PeriodId = "pay", EndISO = "2026-10-01" }];
        yield return [Op("end_pay_period") with { TargetId = "person", PeriodId = "missing", EndISO = "2026-12-01" }];
        yield return [Op("update_bill") with { TargetId = "rent", ConfirmedConcurrent = true, AmountCents = 1 }];
    }

    [Theory]
    [MemberData(nameof(InvalidOperations))]
    public void DropsInvalidOperationsWithUserVisibleReasons(BudgetOp invalid)
    {
        var result = BudgetProposalValidator.Compose(new("Requested change.", [invalid]), BudgetAssistantServiceTests.Request().Budget);
        Assert.Null(result.Proposal);
        Assert.Contains("Dropped", result.Answer);
    }

    [Fact]
    public void ValidatesMergedAndSequentialRecurrenceWithoutErasingOmittedValues()
    {
        var budget = BudgetAssistantServiceTests.Request().Budget;
        budget.Bills[0].EndISO = "2026-11-01";
        var invalid = Op("update_bill") with { TargetId = "rent", StartISO = "2026-12-01" };
        Assert.NotNull(BudgetProposalValidator.Validate(invalid, budget));
        var result = BudgetProposalValidator.Compose(new("Change recurrence.", [
            Op("update_bill") with { TargetId = "rent", Frequency = "weekly", AnchorISO = "2026-10-01" },
            Op("update_bill") with { TargetId = "rent", AmountCents = 1000 },
            Op("remove_bill") with { TargetId = "rent" },
            Op("update_bill") with { TargetId = "rent", Name = "Removed" },
            Op("remove_override") with { TargetId = "override" },
        ]), budget);
        Assert.Equal(3, result.Proposal!.Ops.Length);
        Assert.Contains("Dropped \"update_bill\"", result.Answer);
        Assert.Contains("Dropped \"remove_override\"", result.Answer);
        Assert.Equal("monthly", budget.Bills[0].Frequency);
        Assert.Single(budget.Overrides);
    }

    [Fact]
    public void ClarificationsAreAnswersWithoutProposalsAndLargeProposalsAreAllowed()
    {
        var budget = BudgetAssistantServiceTests.Request().Budget;
        Assert.Null(BudgetProposalValidator.Compose(new("Which bill do you mean?", []), budget).Proposal);
        var many = Enumerable.Range(1, 40).Select(day => Op("add_one_off") with
        {
            Kind = "expense", Name = $"Item {day}", AmountCents = day, DateISO = $"2026-11-{(day % 28) + 1:00}", Account = "shared",
        }).ToArray();
        Assert.Equal(40, BudgetProposalValidator.Compose(new("Many.", many), budget).Proposal!.Ops.Length);
    }

    [Fact]
    public void OnlyOneActiveBillPerCategoryUnlessUserConfirms()
    {
        var budget = BudgetAssistantServiceTests.Request().Budget;
        budget.Bills[0].Category = "rent";
        var replacement = Op("add_bill") with { Name = "New rent", AmountCents = 1, DueDay = 1, PaidFrom = "shared", Category = "rent", StartISO = "2026-11-01" };
        Assert.Contains("already active", BudgetProposalValidator.Validate(replacement, budget));
        var replaced = BudgetProposalValidator.Check(new("Move.", [
            Op("update_bill") with { TargetId = "rent", EndISO = "2026-10-31" },
            replacement,
        ]), budget, userConfirmed: false);
        Assert.Equal(2, replaced.Proposal!.Ops.Length);
        Assert.Empty(replaced.Dropped);
        Assert.Null(budget.Bills[0].EndISO);
        var second = BudgetProposalValidator.Check(new("Two.", [replacement, replacement with { Name = "Third rent" }]), budget, userConfirmed: false);
        Assert.Equal(2, second.Dropped.Length);
        var confirmed = BudgetProposalValidator.Check(new("Both.", [replacement with { ConfirmedConcurrent = true }]), budget, userConfirmed: true);
        Assert.Single(confirmed.Proposal!.Ops);
        var fromModel = BudgetProposalValidator.Check(new("Both.", [replacement with { ConfirmedConcurrent = true }]), budget, userConfirmed: false);
        Assert.Null(fromModel.Proposal);
    }

    [Fact]
    public void PayChangesEndTheOldPeriodBeforeTheNewOneStarts()
    {
        var budget = BudgetAssistantServiceTests.Request().Budget;
        var newJob = Op("add_pay_period") with
        {
            TargetId = "person", Name = "Acme", Cadence = "biweekly", AnchorISO = "2026-11-13", PerPaycheckCents = 200000,
        };
        var stale = BudgetProposalValidator.Check(new("New job.", [newJob]), budget, userConfirmed: true);
        Assert.Null(stale.Proposal);
        Assert.Contains("end that pay period first", stale.Dropped[0]);
        var changed = BudgetProposalValidator.Check(new("New job.", [
            Op("end_pay_period") with { TargetId = "person", PeriodId = "pay", EndISO = "2026-11-06" },
            newJob,
            newJob with { Name = "Acme duplicate", AnchorISO = "2026-11-27" },
        ]), budget, userConfirmed: true);
        Assert.Equal(2, changed.Proposal!.Ops.Length);
        Assert.Single(changed.Dropped);
        Assert.Null(budget.People[0].PayPeriods[0].EndISO);
    }

    [Fact]
    public void TargetIdsAreScopedByCollectionAndDebtUpdatesUseDebtRecurrence()
    {
        var request = BudgetAssistantServiceTests.Request();
        request.Budget.Debts[0].Id = "rent";
        request.Budget.Debts[0].Frequency = "weekly";
        request.Budget.Debts[0].AnchorISO = "2026-10-01";
        Assert.Null(BudgetAssistantContext.Validate(request));
        Assert.Null(BudgetProposalValidator.Validate(
            Op("update_debt") with { TargetId = "rent", AmountCents = 1234 }, request.Budget));
        request.Budget.Debts[0].AnchorISO = null;
        Assert.NotNull(BudgetProposalValidator.Validate(
            Op("update_debt") with { TargetId = "rent", AmountCents = 1234 }, request.Budget));
    }
}
