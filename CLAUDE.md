# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

## Project

**Finance Tracker** — Full-Stack personal finance app with electronic receipt (QR code) scanning. See [`ARCHITECTURE.md`](ARCHITECTURE.md) for the full architecture plan and [`Подготовка.md`](Подготовка.md) for detailed requirements.

---

## Repository Layout (planned)

```
/
├── backend/          .NET 11 solution (Clean Architecture + Feature Slices)
├── frontend/         React 19.2 SPA (Feature Sliced Design)
├── docker-compose.yml
└── ARCHITECTURE.md   authoritative source for design decisions
```

---

## Git Workflow

### Branching & PRs (mandatory)
- **Every task starts on its own branch off `main`** — never commit task work directly to `main`.
- Branch naming: `<type>/<short-slug>` (e.g. `feat/accrual-crud`, `fix/receipt-retry`), where `<type>` matches the Conventional Commits type.
- If several tasks are requested together, implement them on a **single shared branch** for that batch.
- When development of the task (or batch of tasks) is **finished**, open a **Pull Request into `main`** and **leave it for review** — do not self-merge.

### Commit messages — Conventional Commits (mandatory)
Format: `type(scope): short summary` (imperative, lower-case, no trailing period).

```
feat(accruals): add CRUD endpoints with pagination
fix(receipts): correct NextFetchAt calculation for code 2
docs(architecture): document FIFO receipt queue
chore(ci): add dotnet test step
```

- **Types**: `feat`, `fix`, `docs`, `style`, `refactor`, `perf`, `test`, `build`, `ci`, `chore`, `revert`.
- **Scope**: optional, the feature/area (`accruals`, `receipts`, `auth`, `infra`, …).
- Breaking changes: `feat(api)!: …` and/or a `BREAKING CHANGE:` footer.
- Body (optional): explain *what* and *why*, wrap at ~72 chars. Reference tasks/issues in the footer.
- PR titles follow the same Conventional Commits format (the PR title becomes the squash-merge commit subject).

---

## Build & Run Commands

### Full stack
```bash
docker compose up          # starts supabase-db + supabase-auth + redis + rabbitmq + backend + frontend
docker compose up --build  # force rebuild images
```

### Backend
```bash
cd backend
dotnet restore
dotnet build
dotnet run --project src/FinanceTracker.Api

# Migrations
dotnet ef migrations add <Name> --project src/FinanceTracker.Infrastructure --startup-project src/FinanceTracker.Api
dotnet ef database update  --project src/FinanceTracker.Infrastructure --startup-project src/FinanceTracker.Api
```

### Backend tests
```bash
cd backend
dotnet test                                                   # all tests
dotnet test --filter "FullyQualifiedName~CreateAccrual"       # single test by name
dotnet test --filter "Category=Unit"                          # by trait
dotnet test --logger "console;verbosity=detailed"
```

### Frontend
```bash
cd frontend
npm ci
npm run dev        # Vite dev server → http://localhost:5173
npm run build
npm run lint
npm run type-check
npm test           # vitest
npm test -- --run src/features/accrual-create   # single file
```

---

## Authentication Architecture

Auth is handled by **Supabase GoTrue** (runs as a Docker service), not by the .NET backend.

- Frontend calls GoTrue directly via `@supabase/supabase-js` for login/register/logout
- GoTrue issues HS256 JWTs signed with `SUPABASE_JWT_SECRET`
- .NET API validates the JWT using the same shared secret — no GoTrue call per request
- Users are stored in `auth.users` (managed by GoTrue). App-level user data goes in `public.user_profiles` (FK → `auth.users.id`, managed by EF Core)
- **Never add login/register endpoints to the .NET API** — those belong to GoTrue (`POST /auth/v1/token`, `POST /auth/v1/signup`)
- GoTrue Auth URL: `http://localhost:9999/auth/v1/`
- Supabase Studio (dev admin UI): `http://localhost:3001`
- Role is stored in GoTrue `app_metadata.role` (`"user"` or `"admin"`) and arrives in every JWT
- .NET reads role via `ICurrentUserService.IsAdmin`; services apply `WHERE UserId = currentUser` for regular users and skip the filter for admins
- **Never hard-code UserId filters** in controllers — always go through `ICurrentUserService` so admin bypass works automatically
- **Data isolation via EF Core global query filters**: entities with `UserId` (Accrual, Receipt, Category, MonthlyBudget, ChangeLog, BackgroundTask) carry a global filter `IsAdmin || UserId == currentUser`. Don't duplicate manual `WHERE UserId`; use `IgnoreQueryFilters()` only for intentional admin-wide queries.
- **Scope uniqueness and "my-data" reads by `UserId` explicitly** — the global filter is *bypassed for admins*, so a uniqueness/duplicate check (e.g. one budget per category/month) or a per-caller endpoint (e.g. `GetProgressAsync`) that relies on the filter alone will leak cross-user rows or raise false conflicts when the caller is an admin. Add `b.UserId == currentUser.UserId` to those queries.
- **JWT validation hardening**: pin `HS256`, validate `iss`/`aud`/`exp`. Read role **only** from `app_metadata.role` — never `user_metadata` (user-writable → privilege escalation).
- **Public signup is open**: anyone can self-register from the SPA via the GoTrue signup form (`features/auth` `RegisterForm` → `supabase.auth.signUp` → `POST /auth/v1/signup`; `/register` route, cross-linked from `/login`). Enabled by `GOTRUE_DISABLE_SIGNUP=false` in `docker-compose.yml`. `GOTRUE_MAILER_AUTOCONFIRM=true` → no email confirmation, no captcha, so a successful signup returns a live session and the user is signed in immediately. Self-registered users get **no `app_metadata.role`**, so both the SPA and `ICurrentUserService` treat them as regular `user`s; **admins are still provisioned only via the GoTrue Admin API** (role set in `app_metadata.role`). Rate-limit both the login and the signup endpoints.
- **Rate limiting**: ASP.NET Core Rate Limiting globally, with stricter policies on `POST /scan-qr` and login.

---

## Backend Conventions (from Подготовка.md)

### Mandatory patterns
- **Unit of Work**: always use `IUnitOfWork` — never call `DbContext.SaveChanges()` directly outside it.
- **No mapping libraries**: map entities → DTOs manually. No AutoMapper / Mapster.
- **Rich domain models**: business logic lives on entities, not in services/handlers.
- **Collections**: use `ICollection<T>` for mutable, `IReadOnlyCollection<T>` for exposed. Never `null` — initialise as `[]`.
- **Dates**: always `DateTimeOffset`, never `DateTime`.
- **Identifiers**: all primary keys are **GUID v7** (`Guid.CreateVersion7()`, .NET 9+), generated app-side, for B-tree index locality. Note: v7 is time-ordered and therefore **enumerable** — never treat an id as a secret. Resource protection relies on ownership authz + rate-limit; file unguessability comes from the random 256-bit `ResultObjectKey`, not the id.
- **Idempotency**: POST/PUT/DELETE accept `Idempotency-Key: <uuid>` header; store + deduplicate in DB.
- **Optimistic locking**: mutable user entities (`Accrual`, `MonthlyBudget`, `UserProfile`) use the PostgreSQL `xmin` system column as concurrency token — `builder.Property<uint>("xmin").HasColumnType("xid").HasColumnName("xmin").ValueGeneratedOnAddOrUpdate().IsConcurrencyToken()`. No migration column is added (xmin is a system column) — **strip the scaffolded `AddColumn`/`DropColumn` for `xmin`** from the generated migration and leave a comment. Mirror this when adding a new editable entity.
- **Error mapping is centralized**: services throw domain exceptions; `GlobalExceptionHandler` maps them — `NotFoundException`→404, `ForbiddenAccessException`→403, `ValidationException`→400, `ConflictException`→409, `DbUpdateConcurrencyException`→409, `FeatureDisabledException`→503. Don't emit status codes ad-hoc from controllers.
- **Currency aggregation contract (Epic 8, done)**: every aggregate converts each accrual to the user's **base currency** before summing, via the rate captured at entry time — `Amount × (ExchangeRate ?? 1)`. The canonical rule is `Accrual.AmountInBaseCurrency` (a `null` rate means the row is already in the base currency, i.e. 1:1); the equivalent expression is inlined in **every** aggregation site and they must stay in lockstep: `DashboardService` (summary, expenses-by-category, monthly-dynamics; top-categories derives from expenses-by-category) and `BudgetService.GetProgressAsync`. The CSV export (Story 6.2) is not an aggregate but follows the same rule via `AccrualExportRow.AmountInBaseCurrency`, emitting both the original `Amount` and the converted `AmountInBaseCurrency` as columns. Budget limits are taken to be in the base currency. The base currency lives on `UserProfile.Currency`, managed via `GET`/`PUT /api/v1/profile` (`ProfileService`; the profile is created lazily on first read since users are provisioned through the GoTrue Admin API). Stored rates are relative to the base currency **at entry time**, so changing the base currency later does not retro-convert historical rows. Frontend reads it via `useBaseCurrency()` and formats with `formatMoney(value, currency)`; the accrual form requires an exchange rate whenever the transaction currency differs from the base, and `AccrualService` enforces the same invariant server-side (a foreign-currency accrual with no rate → `ValidationException` → 400), since the API is the source of truth.
- **Refit clients**: use Refit **v10.x** (`Refit` + `Refit.HttpClientFactory`). For ProverkaCheka use Polly timeout and circuit breaker. Only the receipt queue may retry, after a fresh quota check.
- **Background jobs**: Hangfire with PostgreSQL persistence. Scheduled retries via `BackgroundJob.Schedule(job, delay)`.
- **Message bus**: Wolverine over RabbitMQ. NuGet packages: `WolverineFx` + `WolverineFx.RabbitMQ` + `WolverineFx.Postgresql` + `WolverineFx.EntityFrameworkCore`.
- **Caching**: FusionCache with Redis backplane. NuGet packages: `ZiggyCreatures.FusionCache` + `ZiggyCreatures.FusionCache.Backplane.StackExchangeRedis` + `ZiggyCreatures.FusionCache.Serialization.SystemTextJson` + `Microsoft.Extensions.Caching.StackExchangeRedis`. Cache dashboard aggregates (TTL 5 min).
- **Logging**: Serilog only; configure sinks in `appsettings.json`, not in code.
- **API versions**: URL-segment versioning (`/api/v1/`, `/api/v2/`). All new endpoints go under `v1` initially.
- **JSON enums as strings**: the API serializes enums as their **string names** via `JsonStringEnumConverter` (registered in `Program.cs` on `AddControllers().AddJsonOptions(...)`). The SPA's types are string unions (e.g. `AccrualType = 'Income' | …`), so **never** rely on integer enum output — it silently breaks client logic (e.g. an income rendered as an outflow). Add new client-facing enums expecting string values on the wire.
- **Async import/export**: import/export are **always async** — `POST /accruals/import` and `POST /accruals/export` enqueue a Hangfire job, return `{ jobId }` (202). Status via `GET /jobs/{id}`. The result is **streamed through the service** at `GET /jobs/{id}/result` — **no presigned URLs**: the backend streams the object from a private MinIO bucket, enforces ownership via `BackgroundTask.UserId`, and the endpoint is rate-limited. State lives in `BackgroundTask`. Never do import/export inline in the request. Jobs run on a shared Hangfire server bound to the `exports` + `imports` queues (kept off the single-worker `receipts` queue); the off-request body lives in a transport-agnostic, idempotent `*Processor` (a Done/Failed task is a no-op) with a bounded retry budget (`BackgroundTask.MaxAttempts`).
- **FNS import is Excel, not JSON (Story 6.1)**: the FNS «Налоги ФЛ» export is now an **`.xlsx`** workbook, uploaded as `multipart/form-data` (`IFormFile file`) to `POST /accruals/import`. The producer (`AccrualImportService`) stores the source workbook under a private `imports/src/...` key and enqueues the job; the off-request `AccrualImportProcessor` parses it via `IFnsReceiptParser` (ClosedXML — `ClosedXmlFnsReceiptParser`, columns located by **header name** so column order is tolerant). The sheet is **flat — one row per line item** — with receipt-level columns (`Дата и время чека`, `Итого по чеку`, `ИНН продавца` [org name + INN bundled], `Место расчета`, `Номер чека`) repeated across a receipt's rows; rows are grouped by `Номер чека`. Each group → an **Expense `Accrual` + a linked `Receipt` (FetchStatus=Fetched) with `ReceiptItem`s**, accrual `Amount` = «Итого по чеку». **Dedup is per-user on `(ExternalNumber, INN, Date)`** — `ExternalNumber` (=`Номер чека`) alone is not unique across merchants; enforced both in the processor and by a **partial unique index** on `receipts (UserId, ExternalNumber, INN, Date) WHERE ExternalNumber IS NOT NULL` (so concurrent import jobs can't double-insert; QR receipts with a null `ExternalNumber` are exempt). The job result is a **JSON `ImportSummary`** (imported / skipped-duplicate / total / **`RowsFailed` + `Warnings`** — per-row parse problems are surfaced here, not swallowed) at `GET /jobs/{id}/result`. A structurally unreadable file fails **terminally** (`FnsImportFormatException` → no retry); an individual malformed row is skipped with a warning. The parse + accrual/receipt insert + task completion commit in **one** `SaveChangesAsync` (summary uploaded first) so a transient failure never leaves half-imported rows behind an unfinished task and a retry re-runs with accurate counts; transient failures use the retry budget. `BackgroundTaskType.ImportFns` (was `ImportJson`). **Not gated by the provider token**: import parses a user file and never calls ProverkaCheka, so `GET /capabilities` reports `fnsImport: true` always (only `receiptScanning` depends on the token). **Imports are RU-only for now**: imported accruals are created as `RUB` with no exchange rate, so a user whose base currency ≠ RUB will have the amount counted 1:1 in their base currency (not converted) — acceptable for now, revisit if non-RUB bases must import. **Dates carry no time-zone** in the export (local MSK wall-clock); they are stored labeled UTC verbatim, so an imported receipt's instant can differ by the MSK offset from a QR-scanned one.
- **Object storage**: MinIO (S3-compatible), **private** bucket `finance-files`, accessed via the Minio/AWS S3 client. Object keys are cryptographically random opaque tokens (256-bit, never exposed to the client); files are served only by streaming through the API, never by a presigned URL.
- **Health checks**: expose `/health/live` (liveness) and `/health/ready` (readiness with Postgres/Redis/RabbitMQ/MinIO probes).
- **Metrics**: OpenTelemetry → Prometheus `/metrics` (receipt queue length, remaining provider quota, p99 list/dashboard, provider error rate).
- **No Hangfire Dashboard**: do not enable the Hangfire UI; observe jobs via metrics/logs.

### Solution files
- Format: `.slnx` (not `.sln`)
- Central package management: `Directory.Packages.props`
- Shared build properties: `Directory.Build.props`

### No CQRS
Feature Slices use service classes, not Command/Query objects. Each feature has one `*Service.cs` with explicit methods (`CreateAsync`, `UpdateAsync`, `DeleteAsync`, `GetPagedAsync`). Controllers inject services directly via `[FromServices]`. Wolverine is used **only** for async messaging (Outbox/Inbox), not as a synchronous dispatcher.

### Testing
- Framework: xUnit + Moq
- TDD: write failing tests first for new features
- Integration tests must cover: Wolverine bus (producer→consumer round-trip), EF Core + real PostgreSQL (Testcontainers)

---

## Frontend Conventions (from Подготовка.md)

- **Architecture**: Feature Sliced Design — `app / pages / widgets / features / entities / shared`
- **State**: TanStack Query v5 for server state; Zustand for client state (theme, auth, UI).
- **Optimistic updates**: use TanStack Query `optimisticMutation` for create/update/delete.
- **Loading**: show shadcn/ui `Skeleton` components before data arrives — no raw spinners.
- **Theme**: dark by default; Tailwind `darkMode: 'class'` (the `.dark` class lives on `<html>`); user toggle stored in Zustand + localStorage. Theme syncs across tabs via a `storage`-event listener in `shared/lib/theme.ts`. `index.css` sets `color-scheme` per theme.
- **Animations**: Framer Motion for route/component transitions; Lottie for empty states.
- **Forms**: React Hook Form + Zod (schema mirrors backend FluentValidation rules). Wire non-native controls (`Select`, `DatePicker`, `DateTimePicker`) through RHF `Controller`.
- **No native `<select>` / date inputs**: they don't follow the dark theme (the OS draws the option list / calendar). Use the themed `shared/ui` primitives instead — `Select` (Radix), `Popover`, `Calendar` (react-day-picker, month/year dropdowns), `DatePicker` (date), `DateTimePicker` (date+time). Radix `Select` forbids an empty-string value → use a sentinel (e.g. `__any__`/`__none__`) for "any/none".
- **Money & dates**: render accrual amounts in a neutral colour with a direction icon (↙ inflow / ↗ outflow), not coloured text or +/− signs; direction comes from `isInflow(type)` in `entities/accrual`. Format date-times with `formatDateTimeRu` (`dd.MM.yyyy HH:mm:ss`) from `shared/lib/format`. Currency lists come from `shared/lib/currencies`.

---

## Domain Key Concepts

| Term | Meaning |
|------|---------|
| **Accrual** | A financial transaction (income or expense). The central entity. |
| **IncludeInStats** | Bool flag on Accrual — controls inclusion in dashboard/report calculations. |
| **GroupId** | Optional Guid linking related Accruals (e.g. delivery + groceries split across receipts). |
| **Receipt** | Fiscal receipt fetched from ProverkaCheka API, optionally linked to an Accrual. |
| **FetchStatus** | `Pending → Fetched | Failed | RetryLimit` — tracks async receipt retrieval state. |
| **AccrualType** | `Income | ReturnIncome | Expense | ReturnExpense` |

### Receipt fetching flow
1. User scans QR → frontend sends raw QR string to `POST /api/v1/accruals/scan-qr`. Validate QR format (`t=&s=&fn=&i=&fp=&n=`) before enqueuing.
2. API creates Accrual (status Pending) and publishes `ReceiptFetchRequested` via Wolverine
3. Wolverine consumer enqueues the request onto the **global FIFO queue** `receipts` (Hangfire, `WorkerCount = 1` — strictly sequential, never parallel). **Round-robin** across users; per-user daily cap.
4. Hangfire calls `IReceiptProvider` → `ProverkaCheckaProvider` (Refit client). Job is **idempotent** — checks `FetchStatus` first.
5. On code `2` (not yet in tax DB): reschedule per scheme — T+6h, T+1d, T+3d, T+10d (max 5 attempts). On exhaustion / code `3` → **DLQ** + `FetchStatus = RetryLimit`.
6. Rate limit: ≤15 requests/day via Redis `INCR receipt:daily-count:{date}` with end-of-UTC-day TTL. **Redis down → fail-closed**: pause the queue, do not call the provider.
7. User sees progress via `GET /api/v1/accruals/{id}/receipt-status` (Queued+position / Fetched / Failed / RetryLimit).

### ProverkaCheka API response codes
- `0` — invalid receipt
- `1` — success (`data.json` contains receipt)
- `2` — not yet available (reschedule)
- `3` — exceeded 5 retry attempts on this receipt
- `4` — retry too soon (< 10 min since last attempt)
- `5` — server error

---

## Infrastructure URLs (local docker compose)

| Service | URL |
|---------|-----|
| Frontend | http://localhost:3000 |
| Backend API | http://localhost:5000 |
| Scalar UI | http://localhost:5000/scalar/v1 |
| Health / Metrics | http://localhost:5000/health/ready · /metrics |
| Supabase GoTrue (Auth) | http://localhost:9999/auth/v1/ |
| Supabase Studio (internal only) | http://localhost:3001 |
| RabbitMQ Management (internal only) | http://localhost:15672 |
| MinIO console (internal only) | http://localhost:9001 |

> **Hangfire Dashboard отключён** — admin-UI в публичный контур не выставляем. В production единственный публичный сервис — nginx (TLS/https); Studio, RabbitMQ и MinIO console доступны только во внутренней сети.
