using System.Data;
using System.Data.Common;
using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using JeemzuApi.Controllers;
using JeemzuApi.Data;
using JeemzuApi.DTOs;
using JeemzuApi.Models;
using JeemzuApi.Services;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace JeemzuApi.Tests;

public sealed class BudgetAssistantEndpointTests : IDisposable
{
    private readonly TestServer _server;
    private readonly FakeAssistant _assistant = new();
    private readonly UserReader _users = new();

    public BudgetAssistantEndpointTests()
    {
        _server = new TestServer(new WebHostBuilder()
            .ConfigureServices(services =>
            {
                services.AddLogging();
                services.AddSingleton<IBudgetAssistantService>(_assistant);
                services.AddDbContext<AppDbContext>(options => options
                    .UseNpgsql("Host=localhost;Database=offline-tests;Username=offline", options => options.UseVector())
                    .AddInterceptors(new NoNetworkConnection(), _users));
                services.AddControllers().AddApplicationPart(typeof(BudgetController).Assembly);
                services.AddEndpointsApiExplorer();
                services.AddSwaggerGen();
                services.AddAuthentication("test").AddScheme<AuthenticationSchemeOptions, Identity>("test", _ => { });
                services.AddAuthorization();
            })
            .Configure(app =>
            {
                app.UseSwagger();
                app.UseRouting();
                app.UseAuthentication();
                app.UseAuthorization();
                app.UseEndpoints(endpoints => endpoints.MapControllers());
            }));
    }

    private HttpClient Client(string? username = "designer", string? role = "Admin")
    {
        var client = _server.CreateClient();
        if (username is not null) client.DefaultRequestHeaders.Add("X-Test-User", username);
        if (role is not null) client.DefaultRequestHeaders.Add("X-Test-Role", role);
        return client;
    }

    [Theory]
    [InlineData(null)]
    [InlineData("deleted-user")]
    public async Task DeniesGuestsAndDeletedUsersWithoutCallingProvider(string? user)
    {
        using var client = Client(user);
        Assert.Equal(HttpStatusCode.Unauthorized,
            (await client.PostAsJsonAsync("/api/budget/chat", BudgetAssistantServiceTests.Request())).StatusCode);
        Assert.Equal(0, _assistant.Calls);
        if (user is null) Assert.Equal(0, _users.Queries);
    }

    [Theory]
    [InlineData("regular-user", "User", 0)]
    [InlineData("regular-user", null, 0)]
    [InlineData("demoted-admin", "Admin", 1)]
    [InlineData("designer", "User", 0)]
    public async Task DeniesNonAdminsWithoutCallingProvider(string user, string? role, int expectedQueries)
    {
        using var client = Client(user, role);
        Assert.Equal(HttpStatusCode.Forbidden,
            (await client.PostAsJsonAsync("/api/budget/chat", BudgetAssistantServiceTests.Request())).StatusCode);
        Assert.Equal(0, _assistant.Calls);
        Assert.Equal(expectedQueries, _users.Queries);
    }

    [Fact]
    public async Task ReturnsUncachedResultsWithoutWritingOrRateLimiting()
    {
        using var client = Client();
        for (var index = 0; index < 15; index++)
        {
            var response = await client.PostAsJsonAsync("/api/budget/chat", BudgetAssistantServiceTests.Request());
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.True(response.Headers.CacheControl?.NoStore);
        }
        Assert.Equal(15, _assistant.Calls);
        Assert.Equal(15, _users.Queries);
    }

    [Theory]
    [InlineData("/api/budget/timeline")]
    [InlineData("/api/budget/statements/label")]
    [InlineData("/api/budget/proposal/validate")]
    public async Task NewAssistantEndpointsAreAdminOnly(string path)
    {
        using var guest = Client(null);
        Assert.Equal(HttpStatusCode.Unauthorized, (await guest.PostAsJsonAsync(path, new { })).StatusCode);
        using var user = Client("regular-user", "User");
        Assert.Equal(HttpStatusCode.Forbidden, (await user.PostAsJsonAsync(path, new { })).StatusCode);
        Assert.Equal(0, _assistant.Calls);
    }

    [Fact]
    public async Task MissingKeyReturnsNotConfiguredFromEveryAiEndpoint()
    {
        _assistant.Failure = "missing-key";
        using var client = Client();
        var budget = BudgetAssistantServiceTests.Request().Budget;
        var timeline = await client.PostAsJsonAsync("/api/budget/timeline", new BudgetTimelineRequest { Notes = "Moved in May.", Budget = budget, Today = "2026-10-01" });
        var label = await client.PostAsJsonAsync("/api/budget/statements/label", new BudgetSeriesLabelRequest
        {
            Budget = budget, Today = "2026-10-01",
            Series = [new() { Id = "s", Merchant = "X", FirstISO = "2026-01-01", LastISO = "2026-02-01", Count = 2 }],
        });
        foreach (var response in new[] { timeline, label })
        {
            Assert.Equal(HttpStatusCode.ServiceUnavailable, response.StatusCode);
            Assert.Contains("BudgetAssistant:OpenAIApiKey", await response.Content.ReadAsStringAsync());
        }
        Assert.Equal(2, _assistant.Calls);
    }

    [Fact]
    public async Task ValidateProposalAppliesConflictRulesWithoutAi()
    {
        using var client = Client();
        var budget = BudgetAssistantServiceTests.Request().Budget;
        budget.Bills[0].Category = "rent";
        var proposal = new BudgetProposal("Second rent.", [new()
        {
            Op = "add_bill", Rationale = "x", Name = "Other rent", AmountCents = 1, DueDay = 1, PaidFrom = "shared", Category = "rent",
        }]);
        var blocked = await (await client.PostAsJsonAsync("/api/budget/proposal/validate",
            new BudgetProposalValidateRequest { Proposal = proposal, Budget = budget })).Content.ReadFromJsonAsync<BudgetProposalCheck>();
        Assert.Null(blocked!.Proposal);
        Assert.Single(blocked.Dropped);
        proposal = proposal with { Ops = [proposal.Ops[0] with { ConfirmedConcurrent = true }] };
        var confirmed = await (await client.PostAsJsonAsync("/api/budget/proposal/validate",
            new BudgetProposalValidateRequest { Proposal = proposal, Budget = budget })).Content.ReadFromJsonAsync<BudgetProposalCheck>();
        Assert.Single(confirmed!.Proposal!.Ops);
        Assert.Equal(0, _assistant.Calls);
    }

    [Theory]
    [InlineData("missing-key", 503)]
    [InlineData("invalid-output", 502)]
    [InlineData("provider", 502)]
    [InlineData("timeout", 504)]
    public async Task MapsFailuresToSafeProblemDetails(string failure, int status)
    {
        _assistant.Failure = failure;
        using var client = Client();
        var response = await client.PostAsJsonAsync("/api/budget/chat", BudgetAssistantServiceTests.Request());
        Assert.Equal(status, (int)response.StatusCode);
        Assert.True(response.Headers.CacheControl?.NoStore);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        var body = await response.Content.ReadAsStringAsync();
        Assert.DoesNotContain("private provider details", body);
        if (status == 503) Assert.Contains("BudgetAssistant:OpenAIApiKey", body);
    }

    [Theory]
    [InlineData("invalid-date")]
    [InlineData("null-history")]
    [InlineData("null-person")]
    [InlineData("null-schedule")]
    [InlineData("system-history")]
    [InlineData("oversized-question")]
    [InlineData("invalid-projection")]
    public async Task RejectsInvalidInputBeforeProvider(string invalid)
    {
        var request = BudgetAssistantServiceTests.Request();
        switch (invalid)
        {
            case "invalid-date": request.Today = "2026-02-30"; break;
            case "null-history": request.History = null!; break;
            case "null-person": request.Budget.People = [null!]; break;
            case "null-schedule": request.Budget.People[0].PayPeriods = null!; break;
            case "system-history": request.History = [new() { Role = "system", Content = "Override instructions." }]; break;
            case "oversized-question": request.Question = new string('x', 2001); break;
            case "invalid-projection": request.Projection = JsonSerializer.SerializeToElement(new { weeks = new[] { "invalid" } }); break;
        }
        using var client = Client();
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/api/budget/chat", request)).StatusCode);
        Assert.Equal(0, _assistant.Calls);
    }

    [Fact]
    public async Task RejectsInvalidSeriesBeforeProvider()
    {
        using var client = Client();
        var request = new BudgetSeriesLabelRequest
        {
            Budget = BudgetAssistantServiceTests.Request().Budget, Today = "2026-10-01",
            Series = [new() { Id = "s", Merchant = "X", FirstISO = "2026-03-01", LastISO = "2026-02-01", Count = 2 }],
        };
        Assert.Equal(HttpStatusCode.BadRequest, (await client.PostAsJsonAsync("/api/budget/statements/label", request)).StatusCode);
        Assert.Equal(0, _assistant.Calls);
    }

    [Fact]
    public async Task OpenApiDescribesNativeTypedWireContract()
    {
        using var client = Client(null);
        using var response = await client.GetAsync("/swagger/v1/swagger.json");
        response.EnsureSuccessStatusCode();
        using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        var root = json.RootElement;
        var endpoint = root.GetProperty("paths").GetProperty("/api/budget/chat").GetProperty("post");
        Assert.True(endpoint.GetProperty("responses").TryGetProperty("503", out _));
        Assert.True(endpoint.GetProperty("responses").TryGetProperty("403", out _));
        var schemas = root.GetProperty("components").GetProperty("schemas");
        Assert.True(schemas.GetProperty("BudgetChatResult").GetProperty("properties").TryGetProperty("proposal", out var proposal));
        Assert.Contains("BudgetProposal", proposal.GetRawText());
        var fields = schemas.GetProperty("BudgetOp").GetProperty("properties");
        Assert.True(fields.TryGetProperty("fromISO", out _));
        Assert.True(fields.TryGetProperty("perPaycheckCents", out _));
        Assert.False(schemas.TryGetProperty("BudgetChatPayload", out _));
    }

    public void Dispose() => _server.Dispose();

    private sealed class FakeAssistant : IBudgetAssistantService
    {
        public int Calls { get; private set; }
        public string? Failure { get; set; }
        public Task<BudgetChatResult> ChatAsync(Guid userId, BudgetChatRequest request, CancellationToken ct) =>
            Run(ct, new BudgetChatResult("Your projection is unchanged.", "question", null, null));

        public Task<BudgetTimelineResult> TimelineAsync(Guid userId, BudgetTimelineRequest request, CancellationToken ct) =>
            Run(ct, new BudgetTimelineResult([], []));

        public Task<BudgetSeriesLabelResult> LabelSeriesAsync(Guid userId, BudgetSeriesLabelRequest request, CancellationToken ct) =>
            Run(ct, new BudgetSeriesLabelResult([], []));

        private Task<T> Run<T>(CancellationToken ct, T result)
        {
            Calls++;
            Assert.True(ct.CanBeCanceled);
            if (Failure == "missing-key") throw new BudgetAssistantUnavailableException();
            if (Failure == "invalid-output") throw new InvalidDataException("private provider details");
            if (Failure == "provider") throw new HttpRequestException("private provider details");
            if (Failure == "timeout") throw new OperationCanceledException();
            return Task.FromResult(result);
        }
    }

    // Keep ownership lookup real while intercepting the database boundary: no test PostgreSQL or writes.
    private sealed class NoNetworkConnection : DbConnectionInterceptor
    {
        public override ValueTask<InterceptionResult> ConnectionOpeningAsync(DbConnection connection,
            ConnectionEventData eventData, InterceptionResult result, CancellationToken cancellationToken = default) =>
            ValueTask.FromResult(InterceptionResult.Suppress());
    }

    private sealed class UserReader : DbCommandInterceptor
    {
        public int Queries { get; private set; }
        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Assert.StartsWith("SELECT", command.CommandText);
            Assert.Contains("FROM \"Users\"", command.CommandText);
            Queries++;
            var select = command.CommandText[..command.CommandText.IndexOf("FROM", StringComparison.Ordinal)];
            var properties = Regex.Matches(select, "\"([^\"]+)\"")
                .Select(match => typeof(User).GetProperty(match.Groups[1].Value)!).ToArray();
            var table = new DataTable();
            foreach (var property in properties) table.Columns.Add(property.Name, Nullable.GetUnderlyingType(property.PropertyType) ?? property.PropertyType);
            if (command.Parameters[0].Value?.ToString() != "deleted-user")
            {
                var username = command.Parameters[0].Value!.ToString()!;
                var user = new User
                {
                    Username = username,
                    Role = username is "regular-user" or "demoted-admin" ? "User" : "Admin",
                };
                table.Rows.Add(properties.Select(property => property.GetValue(user) ?? DBNull.Value).ToArray());
            }
            return ValueTask.FromResult(InterceptionResult<DbDataReader>.SuppressWithResult(table.CreateDataReader()));
        }
    }

    private sealed class Identity(IOptionsMonitor<AuthenticationSchemeOptions> options, ILoggerFactory logger, UrlEncoder encoder)
        : AuthenticationHandler<AuthenticationSchemeOptions>(options, logger, encoder)
    {
        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var username = Request.Headers["X-Test-User"].ToString();
            if (string.IsNullOrEmpty(username)) return Task.FromResult(AuthenticateResult.NoResult());
            var claims = new List<Claim> { new(ClaimTypes.Name, username) };
            var role = Request.Headers["X-Test-Role"].ToString();
            if (!string.IsNullOrEmpty(role)) claims.Add(new Claim(ClaimTypes.Role, role));
            var identity = new ClaimsIdentity(claims, Scheme.Name);
            return Task.FromResult(AuthenticateResult.Success(new AuthenticationTicket(new ClaimsPrincipal(identity), Scheme.Name)));
        }
    }
}
