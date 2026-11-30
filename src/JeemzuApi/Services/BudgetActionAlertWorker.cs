using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using JeemzuApi.Data;
using JeemzuApi.DTOs;
using JeemzuApi.Models;
using Microsoft.EntityFrameworkCore;

namespace JeemzuApi.Services;

public sealed class BudgetActionAlertWorker(
    IServiceScopeFactory scopes,
    IConfiguration configuration,
    ILogger<BudgetActionAlertWorker> logger) : BackgroundService
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);
    private static readonly TimeSpan ScanInterval = TimeSpan.FromHours(24);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(ScanInterval);
        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                await ScanAsync(stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Budgetize action-alert scan failed.");
            }

            try
            {
                if (!await timer.WaitForNextTickAsync(stoppingToken)) break;
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
        }
    }

    private async Task ScanAsync(CancellationToken ct)
    {
        using var scope = scopes.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var email = scope.ServiceProvider.GetRequiredService<IEmailService>();
        var today = DateOnly.FromDateTime(DateTime.UtcNow);
        var snapshots = await db.BudgetSnapshots
            .AsNoTracking()
            .Where(snapshot => snapshot.User != null &&
                snapshot.User.Email != null && snapshot.User.EmailVerifiedAt != null)
            .Select(snapshot => new
            {
                snapshot.UserId,
                snapshot.DataJson,
                snapshot.User!.Email,
            })
            .ToListAsync(ct);

        foreach (var snapshot in snapshots)
        {
            try
            {
                await ProcessSnapshotAsync(db, email, snapshot.UserId, snapshot.DataJson, snapshot.Email, today, ct);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "Could not evaluate Budgetize alerts for user {UserId}.", snapshot.UserId);
            }
        }

        await db.BudgetAlertDeliveries
            .Where(item => item.SentAt < DateTimeOffset.UtcNow.AddDays(-180))
            .ExecuteDeleteAsync(ct);
    }

    private async Task ProcessSnapshotAsync(
        AppDbContext db, IEmailService email, Guid userId, string dataJson, string? address,
        DateOnly today, CancellationToken ct)
    {
        BudgetDataDto? budget;
        try
        {
            budget = JsonSerializer.Deserialize<BudgetDataDto>(dataJson, JsonOptions);
        }
        catch (JsonException ex)
        {
            logger.LogError(ex, "Skipping malformed saved Budgetize data for user {UserId}.", userId);
            return;
        }
        if (budget is null || !budget.ActionAlertsEnabled || string.IsNullOrWhiteSpace(address))
            return;
        if (BudgetAssistantContext.ValidateBudget(budget) is { } invalid)
        {
            logger.LogWarning("Skipping invalid saved Budgetize data for user {UserId}: {Reason}.", userId, invalid);
            return;
        }

        List<string> actions;
        try
        {
            actions = BudgetAlertEngine.FindActions(budget, today);
        }
        catch (OverflowException ex)
        {
            logger.LogError(ex, "Could not compute Budgetize alerts for user {UserId}.", userId);
            return;
        }
        if (actions.Count == 0) return;

        var fingerprint = Fingerprint(today, actions);
        if (await db.BudgetAlertDeliveries.AnyAsync(
            item => item.UserId == userId && item.Fingerprint == fingerprint, ct))
            return;

        var url = configuration["BudgetAlerts:Url"] ?? "https://jeemzu.me/budgetize?view=check-in";
        if (!await email.SendBudgetActionAlertAsync(address, url, actions, ct))
        {
            logger.LogWarning("Budgetize action email was not sent for user {UserId}.", userId);
            return;
        }

        var delivery = new BudgetAlertDelivery
        {
            UserId = userId,
            Fingerprint = fingerprint,
            SentAt = DateTimeOffset.UtcNow,
        };
        db.BudgetAlertDeliveries.Add(delivery);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex)
        {
            logger.LogWarning(ex, "Could not record Budgetize alert delivery for user {UserId}.", userId);
            db.Entry(delivery).State = EntityState.Detached;
        }
    }

    private static string Fingerprint(DateOnly today, IReadOnlyList<string> actions)
    {
        var value = $"{today:yyyy-MM}|{string.Join("|", actions.OrderBy(action => action, StringComparer.Ordinal))}";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(value))).ToLowerInvariant();
    }
}

public static class BudgetAlertEngine
{
    private static readonly JsonSerializerOptions JsonOptions = new(JsonSerializerDefaults.Web);

    public static List<string> FindActions(BudgetDataDto budget, DateOnly today)
    {
        if (!BudgetForecastEngine.TryDate(budget.ActionAlertsEnabledOnISO, out var enabledOn))
            enabledOn = today;
        var baseline = LatestCheckInBudget(budget);
        var start = BudgetForecastEngine.TryDate(baseline.ProjectionStartISO, out var configuredStart)
            ? configuredStart : today;
        var forecast = BudgetForecastEngine.Calculate(baseline, start);
        var actions = new List<string>();
        var end = today.AddDays(14);

        foreach (var day in forecast.Days.Where(item =>
                     string.CompareOrdinal(item.DateISO, today.ToString("yyyy-MM-dd")) >= 0 &&
                     string.CompareOrdinal(item.DateISO, end.ToString("yyyy-MM-dd")) <= 0))
        {
            var essentialsFloor = budget.PlanSettings?.EssentialsCushionCents ?? 25_000;
            var autopayFloor = budget.PlanSettings?.AutopayCushionCents ?? 25_000;
            if (Math.Min(day.EssentialsBalanceCents, day.EssentialsPreDepositBalanceCents) < essentialsFloor)
                actions.Add($"Essentials may fall below its cushion by {day.DateISO}.");
            if (Math.Min(day.AutopayBalanceCents, day.AutopayPreDepositBalanceCents) < autopayFloor)
                actions.Add($"Auto-pay may fall below its cushion by {day.DateISO}.");
        }

        if (budget.ConfirmedPlan is not null)
        {
            foreach (var recommendation in forecast.RecommendedTransfers)
            {
                var active = budget.ConfirmedPlan.Transfers.FirstOrDefault(item => item.PersonId == recommendation.PersonId);
                if (active is null) continue;
                var person = budget.People.FirstOrDefault(item => item.Id == recommendation.PersonId);
                if (recommendation.EssentialsPerPaycheckCents > active.EssentialsPerPaycheckCents)
                    actions.Add($"{person?.Name ?? "A person"}'s Essentials transfer needs an update.");
                if (recommendation.AutopayPerPaycheckCents > active.AutopayPerPaycheckCents)
                    actions.Add($"{person?.Name ?? "A person"}'s Auto-pay transfer needs an update.");
            }
        }

        var latestCheckIn = (budget.CheckIns ?? []).Select(item => item.CheckedISO)
            .OrderByDescending(value => value, StringComparer.Ordinal)
            .FirstOrDefault();
        var lastCheckIn = BudgetForecastEngine.TryDate(latestCheckIn, out var checkedOn) ? checkedOn : enabledOn;
        if (today > lastCheckIn.AddMonths(1))
            actions.Add("Your monthly balance check-in is overdue.");
        return actions.Distinct(StringComparer.Ordinal).ToList();
    }

    private static BudgetDataDto LatestCheckInBudget(BudgetDataDto budget)
    {
        var latest = (budget.CheckIns ?? []).OrderByDescending(item => item.CheckedISO, StringComparer.Ordinal).FirstOrDefault();
        if (latest is null) return budget;
        var copy = JsonSerializer.Deserialize<BudgetDataDto>(JsonSerializer.Serialize(budget, JsonOptions), JsonOptions)
            ?? throw new InvalidDataException("Saved budget data could not be copied.");
        copy.ProjectionStartISO = latest.CheckedISO;
        copy.EssentialsBalanceCents = latest.EssentialsBalanceCents;
        copy.AutopayBalanceCents = latest.AutopayBalanceCents;
        foreach (var person in copy.People)
        {
            var recorded = latest.People.FirstOrDefault(entry => entry.PersonId == person.Id);
            if (recorded is not null) person.PersonalBalanceCents = recorded.ActualBalanceCents;
        }
        return copy;
    }
}
