using Microsoft.SemanticKernel.ChatCompletion;
using Microsoft.SemanticKernel.Connectors.OpenAI;

namespace JeemzuApi.Services;

/// <summary>A resolved chat client; <see cref="MaxOutputTokens"/> null leaves the provider default.</summary>
public sealed record AiClient(IChatCompletionService Chat, string ModelId, int? MaxOutputTokens);

/// <summary>
/// Resolves the AI client for a user. Today every admin uses the owner's key; per-user keys can be
/// added behind this interface without changing assistant services, prompts, or validators.
/// </summary>
public interface IAiClientProvider
{
    /// <returns>Null when no key is configured for this user.</returns>
    ValueTask<AiClient?> GetClientAsync(Guid userId, CancellationToken ct);
}

public sealed class BudgetAssistantOptions
{
    public const string Section = "BudgetAssistant";
    public const string DefaultModel = "gpt-6-luna";

    public string? OpenAIApiKey { get; set; }
    public string? Model { get; set; }
    public int? MaxOutputTokens { get; set; }
}

/// <summary>Uses the owner's <c>BudgetAssistant:OpenAIApiKey</c>; never falls back to the site chat key.</summary>
public sealed class OwnerAiClientProvider : IAiClientProvider
{
    private readonly AiClient? _client;

    public OwnerAiClientProvider(BudgetAssistantOptions options, HttpClient? httpClient = null)
    {
        if (string.IsNullOrWhiteSpace(options.OpenAIApiKey)) return;
        var model = string.IsNullOrWhiteSpace(options.Model) ? BudgetAssistantOptions.DefaultModel : options.Model.Trim();
        _client = new AiClient(
            new OpenAIChatCompletionService(model, options.OpenAIApiKey.Trim(), httpClient: httpClient),
            model,
            options.MaxOutputTokens is > 0 ? options.MaxOutputTokens : null);
    }

    public ValueTask<AiClient?> GetClientAsync(Guid userId, CancellationToken ct) => ValueTask.FromResult(_client);
}
