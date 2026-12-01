using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;

namespace JeemzuApi.DTOs;

/// <summary>One reviewable budget operation; money is always whole cents.</summary>
public sealed record BudgetOp
{
    public required string Op { get; init; }
    public required string Rationale { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? TargetId { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? TargetKind { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? FromISO { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ToISO { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DateISO { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Mode { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Name { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? AmountCents { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? DueDay { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PaidFrom { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Frequency { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AnchorISO { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? StartISO { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? EndISO { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Kind { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Account { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PersonId { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Note { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? BalanceTarget { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Year { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Month { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? PaycheckCount { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? PerPaycheckCents { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Category { get; init; }
    /// <summary>Pay period cadence: weekly, biweekly, semimonthly or monthly.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Cadence { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int[]? PayDays { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PeriodId { get; init; }
    /// <summary>User-confirmed exception to the one-active-bill-per-category rule; never accepted from the model.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? ConfirmedConcurrent { get; init; }
}

/// <summary>Changes to preview and explicitly apply in the browser, never on the server.</summary>
public sealed record BudgetProposal(string Summary, BudgetOp[] Ops);

/// <summary>An unsupported request that the browser can submit to the existing gap endpoint.</summary>
public sealed record BudgetCapabilityGapResponse(string Request, string Reason, string SuggestedFeature);

/// <summary>Budget assistant answer and optional proposal or capability gap.</summary>
public sealed record BudgetChatResult(
    string Answer, string Intent, BudgetProposal? Proposal, BudgetCapabilityGapResponse? CapabilityGap);

/// <summary>Result of validating a proposal: the operations that passed and why others were dropped.</summary>
public sealed record BudgetProposalCheck(BudgetProposal? Proposal, string[] Dropped);

/// <summary>Request body for POST /api/budget/proposal/validate (deterministic, no AI).</summary>
public sealed class BudgetProposalValidateRequest
{
    [Required]
    public BudgetProposal Proposal { get; set; } = new("", []);

    [Required]
    public BudgetDataDto Budget { get; set; } = new();
}

/// <summary>Request body for POST /api/budget/timeline: free-text notes to turn into dated life events.</summary>
public sealed class BudgetTimelineRequest
{
    [Required, MinLength(1)]
    public string Notes { get; set; } = string.Empty;

    [Required]
    public BudgetDataDto Budget { get; set; } = new();

    [Required]
    [RegularExpression(BudgetRecurrence.DatePattern)]
    public string Today { get; set; } = string.Empty;
}

/// <summary>One life event drafted from notes; the browser assigns ids when the user saves it.</summary>
public sealed record BudgetLifeEventDraft(string DateISO, string Kind, string Note, string? PersonId);

internal sealed record BudgetTimelineDraft(BudgetLifeEventDraft[] Events);

public sealed record BudgetTimelineResult(BudgetLifeEventDraft[] Events, string[] Dropped);

/// <summary>A recurring statement series detected in the browser. Amounts and cadence are computed in code.</summary>
public sealed class BudgetSeriesSummary
{
    [Required, MaxLength(64)]
    public string Id { get; set; } = string.Empty;

    /// <summary>Normalized, redacted merchant text.</summary>
    [Required, MaxLength(200)]
    public string Merchant { get; set; } = string.Empty;

    [Required, RegularExpression("^(debit|credit)$")]
    public string Direction { get; set; } = "debit";

    [Required, RegularExpression("^(weekly|biweekly|semimonthly|monthly|quarterly|annual|irregular)$")]
    public string Cadence { get; set; } = "monthly";

    [Range(0, int.MaxValue)]
    public int TypicalCents { get; set; }

    [Required, RegularExpression(BudgetRecurrence.DatePattern)]
    public string FirstISO { get; set; } = string.Empty;

    [Required, RegularExpression(BudgetRecurrence.DatePattern)]
    public string LastISO { get; set; } = string.Empty;

    [Range(1, int.MaxValue)]
    public int Count { get; set; }

    /// <summary>Status computed in code from cadence and the statement end date.</summary>
    [Required, RegularExpression("^(active|ended|uncertain)$")]
    public string Status { get; set; } = "active";

    public List<BudgetSeriesAmountChange> AmountChanges { get; set; } = [];
}

public sealed record BudgetSeriesAmountChange(string FromISO, int Cents);

/// <summary>Request body for POST /api/budget/statements/label.</summary>
public sealed class BudgetSeriesLabelRequest
{
    [Required, MinLength(1)]
    public List<BudgetSeriesSummary> Series { get; set; } = [];

    [Required]
    public BudgetDataDto Budget { get; set; } = new();

    [Required]
    [RegularExpression(BudgetRecurrence.DatePattern)]
    public string Today { get; set; } = string.Empty;
}

/// <summary>The model's interpretation of one series; it never computes amounts, dates or cadence.</summary>
public sealed record BudgetSeriesLabel(
    string SeriesId,
    string Kind,
    string Label,
    string? Category,
    string? PersonId,
    string? Employer,
    string? MatchBillId,
    string? MatchPayPeriodId,
    string? LifeEventId,
    string Note);

internal sealed record BudgetSeriesLabelDraft(BudgetSeriesLabel[] Labels);

public sealed record BudgetSeriesLabelResult(BudgetSeriesLabel[] Labels, string[] Dropped);
