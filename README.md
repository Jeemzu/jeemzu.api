# jeemzu.api

ASP.NET Core 8 Web API — backend for [jeemzu.me](https://jeemzu.me). Handles accounts, JWT auth, RAG profile chat, and native Budgetize AI workflows.

## Stack

| Concern          | Technology                                                           |
| ---------------- | -------------------------------------------------------------------- |
| Framework        | ASP.NET Core 8 (controller-based)                                    |
| ORM              | Entity Framework Core 8 (Npgsql)                                     |
| Database         | PostgreSQL 16 + pgvector (HNSW cosine index)                         |
| AI/LLM           | Semantic Kernel 1.77 — GPT-6 Luna + text-embedding-3-small           |
| Auth             | JWT Bearer (HMAC-SHA256, 60 min) + httpOnly refresh cookie (30 days) |
| Password hashing | BCrypt (work factor 12)                                              |
| API docs         | Swagger/OpenAPI (Swashbuckle)                                        |
| Containerization | Docker multi-stage (runtime: port 8080)                              |
| Hosting          | Render (Docker web service)                                          |
| Database (prod)  | Render Managed PostgreSQL 16 + pgvector                              |
| Database (dev)   | Docker Compose (`pgvector/pgvector:pg16`, host port 15432)           |
| CI/CD            | Render auto-deploy from `main` (see `render.yaml`)                   |

## Third-Party Services

| Service           | Responsibility                                                                                                                                           |
| ----------------- | -------------------------------------------------------------------------------------------------------------------------------------------------------- |
| Render            | Hosts the ASP.NET Core API at `api.jeemzu.me` and managed PostgreSQL, defined in `render.yaml`.                                                          |
| Render PostgreSQL | Production database for users, refresh tokens, budgets, and knowledge chunks. The `vector` extension supports semantic search over knowledge embeddings. |
| OpenAI            | Supplies completions and embeddings. Site chat uses `OpenAI:ApiKey`; Budgetize uses its own `BudgetAssistant:OpenAIApiKey`.                              |
| Resend            | Email provider used by `POST /api/contact` and by account email verification / password reset when `Resend:ApiKey` is configured.                        |
| GitHub Actions    | Dispatches `api-types-update` to the frontend repo so it regenerates OpenAPI types. Render handles building and deploying, so CI does not build images.  |

All AI workflows run inside the .NET API; the browser never receives provider keys.

### Local-Only Infrastructure

Docker Compose starts PostgreSQL for local development.

## API Endpoints

Budgetize subscriptions are stored in the existing budget `bills` array. The optional
`isSubscription` boolean on each bill preserves its frontend section assignment;
omitted values default to `false`. Billing validation and storage are unchanged,
and no database migration is required.

Budget people also accept nullable `autopayLockedPerPaycheckCents` and
`essentialsLockedPerPaycheckCents`: nonnegative integer cents fixed every paycheck.
Null/omitted means proportional funding; zero locks the contribution at $0.
These fields round-trip in saved budget JSON without a database migration.
Earlier monthly-named fields are read as the same entered per-paycheck amounts;
explicit new fields (including null) take precedence, and responses use only the new names.
Deploy this contract before the frontend contribution-lock controls.

Budget snapshots also accept `personalExpenses` (up to 2,000 items), each with
`id`, `name`, `amountCents`, `dateISO`, `frequency`, nullable `endISO`, and nullable
`personId`. Frequencies are `once`, `weekly`, `biweekly`, `monthly`, `quarterly`,
and `annual`. A null person targets the combined personal spending plan;
otherwise it targets that person's account. The frontend computes occurrence-month
paycheck-remainder splits. Omitted collections default to empty for older snapshots.
Deploy this DTO before the personal-planning frontend so saves preserve the plans.
No database migration is needed.

### Auth — `/api/auth`

| Method | Path                | Auth | Description                                                           |
| ------ | ------------------- | ---- | --------------------------------------------------------------------- |
| `POST` | `/api/auth/refresh` | None | Reads httpOnly cookie → validates & rotates → returns `TokenResponse` |
| `POST` | `/api/auth/logout`  | None | Revokes token, deletes cookie → `204`                                 |

### Users — `/api/users`

| Method | Path                    | Auth   | Description                                                 |
| ------ | ----------------------- | ------ | ----------------------------------------------------------- |
| `POST` | `/api/users/register`   | None   | Creates account → `201 TokenResponse` (sets refresh cookie) |
| `POST` | `/api/users/login`      | None   | Authenticates → `TokenResponse` (sets refresh cookie)       |
| `POST` | `/api/users`            | Bearer | Updates account preferences → `UserResponse`                |
| `GET`  | `/api/users/{username}` | None   | User profile                                                |

The `RemoveGameScores` migration drops the old scores table and leaderboard preference and deletes the obsolete `site_games` knowledge chunk on API startup. Back up the database before deployment; rolling back the migration does not restore deleted data.
After deploying, re-ingest the knowledge base to refresh the existing project descriptions; ingestion requests embeddings from the provider.

### Chat — `/api/chat`

| Method | Path        | Auth | Description                                                        |
| ------ | ----------- | ---- | ------------------------------------------------------------------ |
| `POST` | `/api/chat` | None | RAG chat — accepts `{ question, history[] }`, returns `{ answer }` |

### Admin — `/api/admin`

| Method | Path                          | Auth  | Description                                                          |
| ------ | ----------------------------- | ----- | -------------------------------------------------------------------- |
| `POST` | `/api/admin/knowledge/ingest` | Admin | Re-reads `about-me.json`, regenerates embeddings, upserts all chunks |
| `GET`  | `/api/admin/users`            | Admin | List all users                                                       |
| `PUT`  | `/api/admin/users/{id}/role`  | Admin | Update user role                                                     |

### Private Admin Files — `/api/admin/files`

| Method   | Path                    | Auth  | Description                                               |
| -------- | ----------------------- | ----- | --------------------------------------------------------- |
| `GET`    | `/api/admin/files`      | Admin | List only the caller's file metadata                      |
| `POST`   | `/api/admin/files`      | Admin | Upload multipart field `file`, any file type, up to 25 MB |
| `GET`    | `/api/admin/files/{id}` | Admin | Download an owned file as an attachment                   |
| `DELETE` | `/api/admin/files/{id}` | Admin | Delete an owned file                                      |

Files are stored as PostgreSQL `bytea` in `StoredFiles`; the `AddStoredFiles` migration is applied on API startup. No Render disk or new environment variables are needed. Deploy the API before the frontend file panel.

- The limit is 26,214,400 bytes per file, enforced by the API and a database check constraint. Empty files and duplicate names are allowed; each upload gets a unique ID.
- Ownership uses the existing user's database ID. Only the uploading account, while it remains an admin, can list, download, or delete its files. Account deletion cascades to its files.
- Listings do not load file contents. Downloads use `application/octet-stream`, attachment disposition, `nosniff`, and no-store caching.
- Storage consumes the existing database capacity and increases backup size. The panel reports the caller's file bytes, not total database usage or remaining capacity. Monitor the shared 5 GB allocation in Render and leave room for site data, indexes, and database overhead.
- Deletion makes PostgreSQL space reusable; it does not necessarily shrink the on-disk database immediately.
- Example requests are in [admin-files.http](admin-files.http); requests must be run manually with a local admin access token.

### Knowledge — `/api/knowledge`

| Method | Path                          | Auth | Description                                     |
| ------ | ----------------------------- | ---- | ----------------------------------------------- |
| `GET`  | `/api/knowledge/search?q=...` | None | Vector similarity search against knowledge base |

### Health

| Method | Path      | Description                   |
| ------ | --------- | ----------------------------- |
| `GET`  | `/health` | PostgreSQL connectivity check |

## Budgetize Assistant (.NET)

- `POST /api/budget/chat` is admin-only and stateless: the browser sends its current unsaved budget and authoritative projection. Both the token and current database role must be Admin, so demotion blocks existing tokens immediately.
- Semantic Kernel runs router → analyst, planner or capability-gap reporter → deterministic proposal validation. Every request makes at most two model calls.
- Configuration (`BudgetAssistant` section):
  - `BudgetAssistant:OpenAIApiKey` — Budgetize-only key. Locally: `dotnet user-secrets set "BudgetAssistant:OpenAIApiKey" "<key>"`; on Render: `BudgetAssistant__OpenAIApiKey`. Never commit it.
  - `BudgetAssistant:Model` — default `gpt-6-luna`.
  - `BudgetAssistant:MaxOutputTokens` — optional; omitted means no explicit output cap.
- A missing key returns `503 Assistant not configured` from Budgetize AI endpoints. There is no fallback to `OpenAI:ApiKey`; site chat and startup are unaffected.
- `IAiClientProvider` resolves the client per user. `OwnerAiClientProvider` uses the owner's key/model today; per-user keys can be added without changing services, prompts or validators.
- Statement analysis is deterministic in the browser: CSV/XLSX (PDF text fallback) are parsed, redacted, and grouped into recurring series with cadence, amounts and status in code. The AI only labels series:
  - `POST /api/budget/statements/label` — labels redacted series summaries (batched, validated in code).
  - `POST /api/budget/timeline` — turns free-text notes into dated life-event drafts.
  - `POST /api/budget/proposal/validate` — deterministic, no AI; applies conflict rules to a user-built proposal.
- Proposal rules: one active bill per category unless the user sets `confirmedConcurrent` (the model cannot); pay periods per person cannot overlap, so changes use `end_pay_period` then `add_pay_period`.
- IDs, dates, recurrence, account ownership, cents and ranges are validated; rejected operations are explained. Nullable operation fields are omitted on the wire so partial updates cannot erase existing values.
- Nothing is applied server-side. The browser preview and explicit Apply action remain authoritative; capability gaps still use `POST /api/budget/gaps`.
- No Budgetize-specific rate limit, concurrency gate or operation cap. Requests have a 90-second deadline (3 minutes for statement labeling). Admin health reports local configuration only, without billed probes.
- `POST /api/budget/forecast` runs the deterministic 12-month funding and daily-balance engine on the server for the signed-in user's submitted budget. Monthly check-ins use the server forecast for authenticated accounts; guests use the browser engine.
- Monthly check-ins and the explicit action-alert preference live in the versioned budget JSON. The daily hosted alert worker emails only verified account addresses with alerts enabled, and only for an upcoming cushion shortfall, a required transfer increase, or an overdue check-in. Alerts use the existing optional Resend configuration and are deduplicated per issue set and month.
- `BudgetAlerts:Url` optionally overrides the link in action emails; the default is `https://jeemzu.me/budgetize?view=check-in`. Email alerts require `BudgetAlerts:Url` only when using a non-default host; no additional email key is used.
- No Python runtime, agent service or Tavily integration is needed. `AddBudgetAlertDeliveries` adds the delivery-deduplication table; the profile chatbot remains the separate .NET RAG workflow.
- Offline focused checks: `dotnet test tests\JeemzuApi.Tests\JeemzuApi.Tests.csproj -c Release --filter FullyQualifiedName~BudgetAssistant`.
- Manual admin-authenticated request: [budget-assistant.http](budget-assistant.http). Requesting a proposal makes billed provider calls but does not apply or save changes.

## Database Schema

### Entities

**User** — `Id`, `Username` (unique, max 50), `PasswordHash` (BCrypt), `Role` (`"User"` | `"Admin"`), `CreatedAt`, `UpdatedAt`

**RefreshToken** — `Id`, `Token` (unique, opaque base64), `Username`, `ExpiresAt`, `IsRevoked`, `CreatedAt`

**KnowledgeChunk** — `Id`, `SourceKey` (unique, max 200), `Content`, `Embedding` (vector(1536), HNSW cosine index), `CreatedAt`, `UpdatedAt`

### Migrations

1. `InitialCreate` — initial account, score, and knowledge tables
2. `AddGddDocuments` — GDD account storage
3. `AddStoredFiles` — private admin file storage
4. `RemoveGameScores` — remove scores, leaderboard preference, and obsolete games knowledge
5. `RemoveGddDocuments` — remove GDD account storage
6. `AddBudgetAlertDeliveries` — deduplicate action-only Budgetize email alerts

Migrations auto-apply on startup via `db.Database.Migrate()`.
**Back up stored GDD documents before deployment:** `RemoveGddDocuments` permanently deletes them; rolling back recreates an empty table only.

## Project Structure

```
src/JeemzuApi/
├── Controllers/             # Auth, Users, Chat, Admin, Knowledge
├── Data/
│   ├── AppDbContext.cs      # EF Core context + fluent config
│   ├── AppDbContextFactory.cs
│   └── about-me.json        # RAG knowledge base
├── DTOs/
│   └── Dtos.cs              # All request/response records
├── Models/                  # User, RefreshToken, KnowledgeChunk
├── Services/                # 7 interface + implementation pairs
├── Migrations/              # EF Core migration history
├── Program.cs               # DI + middleware pipeline
└── appsettings.json

docker-compose.yml           # PostgreSQL
Dockerfile                   # .NET API multi-stage build
.github/workflows/deploy.yml # Notifies the frontend to regenerate API types
```

## Service Layer

| Service              | Responsibility                                                  |
| -------------------- | --------------------------------------------------------------- |
| `AuthService`        | JWT issuance, BCrypt hashing, token rotation, cookie management |
| `UserService`        | Profile management and preferences                              |
| `ChatService`        | RAG pipeline — embed → retrieve → build prompt → LLM            |
| `EmbeddingService`   | Generate 1536-dim vectors via Semantic Kernel                   |
| `VectorStoreService` | pgvector cosine similarity queries                              |
| `IngestionService`   | Parse `about-me.json` → chunk → embed → upsert by SourceKey     |

All business services are **scoped**. AI services (`Kernel`, `IChatCompletionService`, `IEmbeddingGenerator`) are **singleton**.

## Local Development

### Prerequisites

- [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8)
- [Docker Desktop](https://www.docker.com/products/docker-desktop/) (for PostgreSQL)

### 1. Start the database

```bash
docker compose up -d --wait postgres
```

Starts:

- PostgreSQL 16 at **127.0.0.1:15432** (`jeemzu` / `jeemzu_dev_password` / `jeemzu_db`). The `jeemzuapi` Compose project reuses the existing database volume.

### 2. Configure secrets

```bash
cd src/JeemzuApi
dotnet user-secrets set "ConnectionStrings:DefaultConnection" "Host=127.0.0.1;Port=15432;Database=jeemzu_db;Username=jeemzu;Password=jeemzu_dev_password"
dotnet user-secrets set "Jwt:Secret" "<256-bit-key>"
dotnet user-secrets set "Jwt:Issuer" "jeemzu-api"
dotnet user-secrets set "Jwt:Audience" "jeemzu-frontend"
dotnet user-secrets set "OpenAI:ApiKey" "<your-key>"
dotnet user-secrets set "BudgetAssistant:OpenAIApiKey" "<your-budgetize-key>"

# Optional — required only to actually deliver verification / password reset emails
dotnet user-secrets set "Resend:ApiKey" "<your-key>"
dotnet user-secrets set "Resend:AccountFrom" "Jeemzu <no-reply@your-verified-domain>"
```

If upgrading an existing local setup, update the host and port in your connection-string secret.

Verification and reset links point at `Frontend:BaseUrl` (`http://localhost:5173` for standalone
Development, `http://localhost:5174` from the frontend workspace, `https://jeemzu.me` otherwise).
Development CORS allows both local frontend ports (`5173` and `5174`), plus any configured
`Frontend:BaseUrl`, regardless of how the API is launched.
Without `Resend:ApiKey` registration still succeeds — the email is
skipped and logged, so the address stays unverified and can't be used for password recovery.

#### Reset a local admin password without email

In an interactive PowerShell terminal, select the local Docker database and run:

```powershell
$env:ConnectionStrings__DefaultConnection = 'Host=127.0.0.1;Port=15432;Database=jeemzu_db;Username=jeemzu;Password=jeemzu_dev_password'
dotnet run --project C:\dev\jeemzu.api\src\JeemzuApi --configuration Debug --no-launch-profile -- --reset-local-admin-password jeemzu
```

The command prompts twice without echoing the new password. It only accepts a
loopback connection to `jeemzu_db` and an existing Admin account. It uses the
application's BCrypt work factor, verifies the persisted password, revokes refresh
sessions and outstanding password-reset links, and exits without starting the API,
running migrations, sending email, or seeding data. Existing access JWTs remain
valid until expiry. Debug output is separate from the running Release
API; stop a running Debug API first if it locks the build output.

### 3. Run the API

```bash
dotnet run --project src/JeemzuApi
```

- Swagger UI: http://localhost:5050/swagger
- Health check: http://localhost:5050/health
- Migrations apply automatically on startup

## EF Migrations

```bash
# Add new migration
dotnet ef migrations add <Name> --project src/JeemzuApi

# Apply manually (also runs on startup)
dotnet ef database update --project src/JeemzuApi

# Install tool if needed
dotnet tool install --global dotnet-ef
```

## Deployment

### Render

`render.yaml` defines the public `jeemzu-api` service and managed PostgreSQL in the same region.
Pushing to `main` triggers the API auto-deploy; Blueprint synchronization is separate.

Secrets are marked `sync: false` in the Blueprint, so their values live in the Render dashboard and
are never committed.

#### Retiring the former agents service

1. Sync the Blueprint and set **jeemzu-api**'s `OpenAI__ApiKey` and `BudgetAssistant__OpenAIApiKey`. Verify model access in each key's OpenAI project.
2. Deploy the API. Confirm Budgetize can answer a question and preview/apply a temporary override, and inspect local configuration at `/api/admin/health`.
3. Manually delete the existing **jeemzu-agents** service in Render after verification. Removing it from the Blueprint does not delete a deployed resource or stop its billing.
4. Remove stale `Agents__BaseUrl` from the API dashboard if retained. The retired service's `OPENAI_MODEL*`, `OPENAI_API_KEY`, `DOTNET_API_URL` and `TAVILY_API_KEY` no longer configure any current workflow. Revoke its provider credentials when no longer used elsewhere.

`InternalApiKey` remains for the existing `/api/knowledge/search` contract, not Budgetize; its authentication is unchanged. Ignored local files such as `agents/.env` are not deleted by the source migration; they are excluded from the Docker context.

### CI/CD (GitHub Actions)

On push to `main`, the workflow only dispatches `api-types-update` to the `jeemzu.me` repo so the
frontend regenerates its OpenAPI types. Render builds and deploys the API container itself.

### Render Configuration

Service env vars:

- `ConnectionStrings__DefaultConnection` — Npgsql keyword form; Render's `postgres://` URI will not parse
- `Jwt__Secret`, `Jwt__Issuer`, `Jwt__Audience`
- `OpenAI__ApiKey` — profile chat and embeddings
- `OpenAI__Model` — profile chat (default `gpt-6-luna`)
- `BudgetAssistant__OpenAIApiKey` — Budgetize assistant only (secret)
- `BudgetAssistant__Model` — Budgetize model (default `gpt-6-luna`)
- `OpenAI__EmbeddingModel` — embedding model for RAG (default `text-embedding-3-small`)
- `InternalApiKey` — protects knowledge search; without it, that endpoint does not require a key
- `Resend__ApiKey`, `Resend__From` — contact, account, and Budgetize alert email; use a sender from a verified Resend domain. Optionally set `Resend__AccountFrom` to use a different account and alert sender.
- `Frontend__BaseUrl` — base URL used to build verification and reset links
- `Seed__AdminUsername`, `Seed__AdminEmail`, `Seed__AdminPassword` — optional one-time admin bootstrap; set manually for a new database, then remove after rotating the temporary password
- `PORT=8080`
- `ASPNETCORE_ENVIRONMENT=Production`

### CORS

Allowed origins: `jeemzu.me`, `www.jeemzu.me`, `localhost:5173`
Credentials enabled (required for httpOnly refresh cookie).
