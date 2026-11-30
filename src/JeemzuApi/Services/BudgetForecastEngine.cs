using System.Globalization;
using JeemzuApi.DTOs;

namespace JeemzuApi.Services;

/// <summary>Deterministic server counterpart of the Budgetize browser funding and daily forecast engine.</summary>
public static class BudgetForecastEngine
{
    private const int HorizonMonths = 12;
    private const int TransferStepCents = 100;
    private const int DefaultCushionCents = 25_000;

    private sealed record TransferPair(int Essentials, int Autopay);
    private sealed record AccountPlans(int[] TopUp, int[] Raise);
    private sealed record FixedPlan(AccountPlans Essentials, AccountPlans Autopay);
    private sealed record DayAmounts(int[] Pay, long EssentialsNet, long AutopayNet);
    private sealed record Simulation(long Deficit, int FirstBelow);
    private sealed record Ledger(long EssentialsOut, long EssentialsIn, long AutopayOut, long AutopayIn);

    public static BudgetForecastResponse Calculate(BudgetDataDto budget, DateOnly start)
    {
        // Match the browser's Date normalization, including leap-day overflow.
        var targetMonth = new DateOnly(start.Year, start.Month, 1).AddMonths(HorizonMonths);
        var end = targetMonth.AddDays(start.Day - 2);
        var dayCount = end.DayNumber - start.DayNumber + 1;
        var people = budget.People;
        var schedule = new DayAmounts[dayCount];
        var paydayCounts = new int[people.Count];
        var grossTotals = new long[people.Count];

        for (var offset = 0; offset < dayCount; offset++)
        {
            var date = start.AddDays(offset);
            var pay = people.Select(person => PaycheckOn(person, date)).ToArray();
            for (var personIndex = 0; personIndex < pay.Length; personIndex++)
            {
                if (pay[personIndex] <= 0) continue;
                paydayCounts[personIndex]++;
                grossTotals[personIndex] += pay[personIndex];
            }
            var ledger = EntriesOn(budget, date);
            schedule[offset] = new DayAmounts(
                pay,
                ledger.EssentialsOut - ledger.EssentialsIn,
                ledger.AutopayOut - ledger.AutopayIn);
        }

        var plan = PlanFixedTransfers(budget, schedule, paydayCounts, grossTotals);
        var recommended = RecommendedTransfers(budget, plan);
        var transfers = ActiveTransfers(budget, recommended);
        var essentialsBalance = (long)budget.EssentialsBalanceCents;
        var autopayBalance = (long)budget.AutopayBalanceCents;
        var personalBalances = people.Select(person => (long)person.PersonalBalanceCents).ToArray();
        var response = new BudgetForecastResponse
        {
            StartISO = start.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            EndISO = end.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
            RecommendedTransfers = recommended,
            ActiveTransfers = transfers.Select((item, index) => new BudgetForecastTransferDto
            {
                PersonId = people[index].Id,
                EssentialsPerPaycheckCents = item.Essentials,
                AutopayPerPaycheckCents = item.Autopay,
            }).ToList(),
        };

        for (var offset = 0; offset < dayCount; offset++)
        {
            var date = start.AddDays(offset);
            var pay = schedule[offset].Pay;
            var ledger = EntriesOn(budget, date);
            var personalOut = new long[people.Count];
            var personalIn = new long[people.Count];
            foreach (var oneOff in budget.OneOffs.Where(item => item.DateISO == Iso(date) && item.Account == "personal"))
            {
                if (oneOff.PersonId is null) continue;
                var index = people.FindIndex(person => person.Id == oneOff.PersonId);
                if (index < 0) continue;
                var target = oneOff.Kind == "income" ? personalIn : personalOut;
                target[index] += oneOff.AmountCents;
            }
            ApplyPersonalExpenses(budget, date, transfers, personalOut);

            var essentialsDeposit = 0L;
            var autopayDeposit = 0L;
            var personDays = new List<BudgetForecastPersonDayDto>(people.Count);
            for (var index = 0; index < people.Count; index++)
            {
                var contribution = transfers[index];
                var gross = pay[index];
                var essentials = gross > 0 ? contribution.Essentials : 0;
                var autopay = gross > 0 ? contribution.Autopay : 0;
                essentialsDeposit += essentials;
                autopayDeposit += autopay;
                var personalDeposit = gross - essentials - autopay;
                personalBalances[index] += personalDeposit + personalIn[index] - personalOut[index];
                personDays.Add(new BudgetForecastPersonDayDto
                {
                    PersonId = people[index].Id,
                    DepositCents = ToInt(personalDeposit + personalIn[index]),
                    OutflowCents = ToInt(personalOut[index]),
                    BalanceCents = ToInt(personalBalances[index]),
                });
            }

            essentialsBalance += essentialsDeposit + ledger.EssentialsIn - ledger.EssentialsOut;
            autopayBalance += autopayDeposit + ledger.AutopayIn - ledger.AutopayOut;
            var totalEssentialsDeposit = essentialsDeposit + ledger.EssentialsIn;
            var totalAutopayDeposit = autopayDeposit + ledger.AutopayIn;
            response.Days.Add(new BudgetForecastDayDto
            {
                DateISO = Iso(date),
                EssentialsDepositCents = ToInt(totalEssentialsDeposit),
                EssentialsOutflowCents = ToInt(ledger.EssentialsOut),
                EssentialsBalanceCents = ToInt(essentialsBalance),
                EssentialsPreDepositBalanceCents = ToInt(essentialsBalance - totalEssentialsDeposit),
                AutopayDepositCents = ToInt(totalAutopayDeposit),
                AutopayOutflowCents = ToInt(ledger.AutopayOut),
                AutopayBalanceCents = ToInt(autopayBalance),
                AutopayPreDepositBalanceCents = ToInt(autopayBalance - totalAutopayDeposit),
                People = personDays,
            });
        }
        return response;
    }

    private static FixedPlan PlanFixedTransfers(
        BudgetDataDto budget, DayAmounts[] days, int[] paydayCounts, long[] grossTotals)
    {
        var essentials = PlanAccount(budget, days, paydayCounts, grossTotals, "shared");
        var autopay = PlanAccount(budget, days, paydayCounts, grossTotals, "autopay");
        return new FixedPlan(essentials, autopay);
    }

    private static AccountPlans PlanAccount(
        BudgetDataDto budget, DayAmounts[] days, int[] paydayCounts, long[] grossTotals, string account)
    {
        var net = days.Select(day => (long)(account == "shared" ? day.EssentialsNet : day.AutopayNet)).ToArray();
        var cushion = account == "shared"
            ? budget.PlanSettings?.EssentialsCushionCents ?? DefaultCushionCents
            : budget.PlanSettings?.AutopayCushionCents ?? DefaultCushionCents;
        var opening = account == "shared" ? budget.EssentialsBalanceCents : budget.AutopayBalanceCents;
        var locks = budget.People.Select(person =>
            account == "shared" ? person.EssentialsLockedPerPaycheckCents : person.AutopayLockedPerPaycheckCents).ToArray();
        var unlocked = locks.Select((lockValue, index) => lockValue is null && paydayCounts[index] > 0).ToArray();
        var lockedTotal = locks.Select((value, index) => (long)(value ?? 0) * paydayCounts[index]).Sum();
        var totalCharges = net.Sum();

        int[] AmountsFor(long totalCents)
        {
            var indices = Enumerable.Range(0, locks.Length).Where(index => unlocked[index]).ToArray();
            var shares = SplitProportionally(Math.Max(0, totalCents), indices.Select(index => grossTotals[index]).ToArray());
            var amounts = locks.Select(value => value ?? 0).ToArray();
            for (var n = 0; n < indices.Length; n++)
                amounts[indices[n]] = RoundUp((shares[n] + paydayCounts[indices[n]] - 1) / paydayCounts[indices[n]]);
            return amounts;
        }

        var steady = Math.Max(0, totalCharges - lockedTotal);
        var steadyAmounts = AmountsFor(steady);
        var topUp = steadyAmounts;
        var firstAdjustablePay = Array.FindIndex(days, day => day.Pay.Select((cents, index) => cents > 0 && unlocked[index]).Any(value => value));
        if (firstAdjustablePay < 0) return new AccountPlans(topUp, topUp);

        var unavoidable = Simulate(days, net, steadyAmounts, opening, cushion, firstAdjustablePay).Deficit;
        bool Fits(long total) => Simulate(days, net, AmountsFor(total), opening + unavoidable, cushion).Deficit == 0;
        var low = steady;
        var high = Math.Max(steady, TransferStepCents);
        for (var attempt = 0; !Fits(high) && attempt < 40; attempt++)
        {
            low = high;
            high *= 2;
        }
        if (Fits(low)) high = low;
        while (high - low > TransferStepCents)
        {
            var middle = low + (high - low) / 2;
            if (Fits(middle)) high = middle;
            else low = middle;
        }
        var raised = AmountsFor(high);
        return new AccountPlans(topUp, raised);
    }

    private static Simulation Simulate(
        DayAmounts[] days, long[] net, int[] amounts, long opening, int cushion, int? upTo = null)
    {
        var balance = opening;
        var deficit = 0L;
        var firstBelow = -1;
        var last = Math.Min(upTo ?? (days.Length - 1), days.Length - 1);
        for (var offset = 0; offset <= last; offset++)
        {
            balance -= net[offset];
            if (balance < cushion)
            {
                deficit = Math.Max(deficit, cushion - balance);
                if (firstBelow < 0) firstBelow = offset;
            }
            for (var person = 0; person < days[offset].Pay.Length; person++)
                if (days[offset].Pay[person] > 0) balance += amounts[person];
        }
        return new Simulation(deficit, firstBelow);
    }

    private static long[] SplitProportionally(long total, long[] weights)
    {
        var sum = weights.Sum();
        var effective = sum > 0 ? weights : weights.Select(_ => 1L).ToArray();
        var effectiveSum = sum > 0 ? sum : effective.Length;
        if (effectiveSum == 0) return [];
        var shares = new long[effective.Length];
        decimal cumulative = 0;
        long assigned = 0;
        for (var index = 0; index < effective.Length; index++)
        {
            cumulative += effective[index];
            var target = (long)Math.Round((decimal)total * cumulative / effectiveSum, MidpointRounding.AwayFromZero);
            shares[index] = target - assigned;
            assigned = target;
        }
        return shares;
    }

    private static int RoundUp(long cents) =>
        ToInt((long)Math.Ceiling((double)cents / TransferStepCents) * TransferStepCents);

    private static List<BudgetForecastTransferDto> RecommendedTransfers(BudgetDataDto budget, FixedPlan plan)
    {
        var useRaise = budget.PlanSettings?.Smoothing == "raise";
        var essentials = useRaise ? plan.Essentials.Raise : plan.Essentials.TopUp;
        var autopay = useRaise ? plan.Autopay.Raise : plan.Autopay.TopUp;
        return budget.People.Select((person, index) => new BudgetForecastTransferDto
        {
            PersonId = person.Id,
            EssentialsPerPaycheckCents = essentials[index],
            AutopayPerPaycheckCents = autopay[index],
        }).ToList();
    }

    private static TransferPair[] ActiveTransfers(BudgetDataDto budget, List<BudgetForecastTransferDto> recommended)
    {
        return budget.People.Select((person, index) =>
        {
            var confirmed = budget.ConfirmedPlan?.Transfers.FirstOrDefault(item => item.PersonId == person.Id);
            return confirmed is not null
                ? new TransferPair(confirmed.EssentialsPerPaycheckCents, confirmed.AutopayPerPaycheckCents)
                : new TransferPair(recommended[index].EssentialsPerPaycheckCents, recommended[index].AutopayPerPaycheckCents);
        }).ToArray();
    }

    private static Ledger EntriesOn(BudgetDataDto budget, DateOnly date)
    {
        long essentialsOut = 0, essentialsIn = 0, autopayOut = 0, autopayIn = 0;
        foreach (var bill in budget.Bills)
        {
            var amount = BillAmountOn(bill, budget.Overrides, date);
            if (amount is null) continue;
            if (bill.PaidFrom == "shared") essentialsOut += amount.Value;
            else autopayOut += amount.Value;
        }
        foreach (var debt in budget.Debts)
        {
            if (!OccursOn(debt.Frequency, debt.AnchorISO, debt.StartISO, debt.EndISO, debt.DueDay, date)) continue;
            int? amount = budget.DebtStrategy == "suggested" && debt.HasPromotion && debt.SuggestedPaymentCents is not null
                ? debt.SuggestedPaymentCents.Value
                : debt.MinPaymentCents;
            if (amount is null) continue;
            amount = ApplyOverride(amount.Value, budget.Overrides, "debt", debt.Id, date);
            if (amount is null) continue;
            if (debt.PaidFrom == "shared") essentialsOut += amount.Value;
            else autopayOut += amount.Value;
        }
        foreach (var entry in budget.OneOffs.Where(item => item.DateISO == Iso(date) && item.Account != "personal"))
        {
            var isIncome = entry.Kind == "income";
            if (entry.Account == "shared")
            {
                if (isIncome) essentialsIn += entry.AmountCents;
                else essentialsOut += entry.AmountCents;
            }
            else if (isIncome) autopayIn += entry.AmountCents;
            else autopayOut += entry.AmountCents;
        }
        return new Ledger(essentialsOut, essentialsIn, autopayOut, autopayIn);
    }

    private static int? BillAmountOn(BudgetBillDto bill, List<BudgetOverrideDto> overrides, DateOnly date)
    {
        if (!OccursOn(bill.Frequency, bill.AnchorISO, bill.StartISO, bill.EndISO, bill.DueDay, date)) return null;
        return ApplyOverride(bill.AmountCents, overrides, "bill", bill.Id, date);
    }

    private static int? ApplyOverride(int baseAmount, List<BudgetOverrideDto> overrides, string kind, string id, DateOnly date)
    {
        var iso = Iso(date);
        var match = overrides.LastOrDefault(item => item.TargetKind == kind && item.TargetId == id &&
            string.CompareOrdinal(item.FromISO, iso) <= 0 && string.CompareOrdinal(item.ToISO, iso) >= 0);
        if (match is null) return baseAmount;
        return match.Mode == "skip" ? null : match.AmountCents ?? baseAmount;
    }

    private static bool OccursOn(
        string frequency, string? anchorISO, string? startISO, string? endISO, int dueDay, DateOnly date)
    {
        var iso = Iso(date);
        if (startISO is not null && string.CompareOrdinal(iso, startISO) < 0) return false;
        if (endISO is not null && string.CompareOrdinal(iso, endISO) > 0) return false;
        if (frequency is "weekly" or "biweekly")
        {
            if (!TryDate(anchorISO, out var anchor)) return false;
            var elapsed = date.DayNumber - anchor.DayNumber;
            var stride = frequency == "weekly" ? 7 : 14;
            return elapsed >= 0 && elapsed % stride == 0;
        }
        if (date.Day != Math.Min(dueDay, DateTime.DaysInMonth(date.Year, date.Month))) return false;
        if (frequency == "monthly") return true;
        if (!TryDate(anchorISO, out var monthAnchor)) return false;
        var monthDelta = (date.Year - monthAnchor.Year) * 12 + date.Month - monthAnchor.Month;
        var monthStride = frequency == "quarterly" ? 3 : 12;
        return monthDelta >= 0 && monthDelta % monthStride == 0;
    }

    private static int PaycheckOn(BudgetPersonDto person, DateOnly date)
    {
        var iso = Iso(date);
        var period = person.PayPeriods.Where(item => string.CompareOrdinal(item.AnchorISO, iso) <= 0 &&
                (item.EndISO is null || string.CompareOrdinal(item.EndISO, iso) >= 0))
            .OrderByDescending(item => item.AnchorISO, StringComparer.Ordinal)
            .FirstOrDefault();
        return period is not null && CadencePaysOn(period, date) ? period.PerPaycheckCents : 0;
    }

    private static bool IncomeKnownOn(BudgetPersonDto person, DateOnly date)
    {
        var iso = Iso(date);
        return person.PayPeriods.Any(item => string.CompareOrdinal(item.AnchorISO, iso) <= 0 &&
            (item.EndISO is null || string.CompareOrdinal(item.EndISO, iso) >= 0));
    }

    private static bool CadencePaysOn(BudgetPayPeriodDto period, DateOnly date)
    {
        if (period.Cadence is "weekly" or "biweekly")
        {
            if (!TryDate(period.AnchorISO, out var anchor)) return false;
            var elapsed = date.DayNumber - anchor.DayNumber;
            var stride = period.Cadence == "weekly" ? 7 : 14;
            return elapsed >= 0 && elapsed % stride == 0;
        }
        for (var monthOffset = 0; monthOffset <= 1; monthOffset++)
        {
            var month = new DateOnly(date.Year, date.Month, 1).AddMonths(monthOffset);
            foreach (var payDay in period.PayDays)
            {
                var payday = new DateOnly(month.Year, month.Month, Math.Min(payDay, DateTime.DaysInMonth(month.Year, month.Month)));
                if (payday.DayOfWeek == DayOfWeek.Saturday) payday = payday.AddDays(-1);
                if (payday.DayOfWeek == DayOfWeek.Sunday) payday = payday.AddDays(-2);
                if (payday == date) return true;
            }
        }
        return false;
    }

    private static void ApplyPersonalExpenses(
        BudgetDataDto budget, DateOnly date, TransferPair[] transfers, long[] outflows)
    {
        foreach (var expense in budget.PersonalExpenses)
        {
            var occurs = expense.Frequency == "once"
                ? expense.DateISO == Iso(date)
                : TryDate(expense.DateISO, out var first) &&
                  OccursOn(expense.Frequency, expense.DateISO, expense.DateISO, expense.EndISO, first.Day, date);
            if (!occurs) continue;
            if (expense.PersonId is not null)
            {
                var target = budget.People.FindIndex(person => person.Id == expense.PersonId);
                if (target >= 0) outflows[target] += expense.AmountCents;
                continue;
            }
            var monthStart = new DateOnly(date.Year, date.Month, 1);
            var monthEnd = monthStart.AddMonths(1).AddDays(-1);
            var monthlyTotals = budget.People.Select(person =>
            {
                long total = 0;
                var checks = 0;
                var incomeKnown = false;
                for (var current = monthStart; current <= monthEnd; current = current.AddDays(1))
                {
                    if (IncomeKnownOn(person, current)) incomeKnown = true;
                    var pay = PaycheckOn(person, current);
                    if (pay > 0) { total += pay; checks++; }
                }
                var perPay = checks == 0 ? 0 : (int)Math.Round((double)total / checks, MidpointRounding.AwayFromZero);
                return (Total: total, Checks: checks, Known: incomeKnown, Personal: perPay);
            }).ToArray();
            var allKnown = monthlyTotals.Length > 0 && monthlyTotals.All(person => person.Known);
            var weights = monthlyTotals.Select((person, index) =>
                allKnown
                    ? Math.Max(0L, (long)(person.Personal - transfers[index].Essentials - transfers[index].Autopay) * person.Checks)
                    : 1L).ToArray();
            var shares = SplitProportionally(expense.AmountCents, weights);
            for (var person = 0; person < shares.Length; person++) outflows[person] += shares[person];
        }
    }

    internal static bool TryDate(string? value, out DateOnly date) =>
        DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date);

    private static string Iso(DateOnly date) => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);

    private static int ToInt(long value) => checked((int)value);
}
