# ARCHITECTURE.md — Трекер личных финансов с поддержкой электронных чеков

> Документ создан до начала кодирования и описывает архитектурные решения, структуру проекта и план разработки.

---

## 1. Обзор проекта

**Finance Tracker** — Full-Stack приложение для ведения личных финансов с поддержкой сканирования QR-кодов фискальных чеков.

**Ключевые возможности:**
- Учёт начислений/расходов (Accruals) с ручным вводом или через сканирование QR-кода чека
- Детализация покупок до позиций чека (из фискальных данных)
- Дашборд с визуализацией расходов и динамики
- Импорт из JSON-выгрузки приложения ФНС «Налоги ФЛ», экспорт в CSV
- Мультивалютность и лог изменений
- Многопользовательский режим с изоляцией данных

---

## 2. Технологический стек

### Backend
| Компонент             | Технология                                          |
|-----------------------|-----------------------------------------------------|
| Язык / Платформа      | C# 15, .NET 11                                      |
| Архитектура           | Clean Architecture + Feature Slices                 |
| ORM                   | EF Core 11                                          |
| Шина сообщений        | Wolverine (поверх RabbitMQ) + Outbox/Inbox в PostgreSQL |
| HTTP клиенты          | Refit 10.x + Polly                                  |
| Фоновые задачи        | Hangfire (persistence в PostgreSQL)                 |
| Кэш                   | FusionCache + Redis backplane (4 пакета — см. ниже) |
| Логи                  | Serilog → Console sink                              |
| Метрики               | OpenTelemetry → Prometheus endpoint (`/metrics`)    |
| Health checks         | `Microsoft.Extensions.Diagnostics.HealthChecks` (liveness/readiness) |
| Rate limiting         | ASP.NET Core Rate Limiting middleware               |
| Объектное хранилище   | MinIO (S3-совместимое) через `AWSSDK.S3` / Minio .NET client |
| Валидация             | FluentValidation                                    |
| Тесты                 | xUnit + Moq                                         |
| API документация      | Microsoft.AspNetCore.OpenApi + Scalar UI            |

### Frontend
| Компонент             | Технология                                          |
|-----------------------|-----------------------------------------------------|
| Язык                  | TypeScript 5.9 strict mode                          |
| UI-фреймворк          | React 19.2 strict mode                              |
| Архитектура           | Feature Sliced Design (FSD), SPA без SSR            |
| UI-библиотека         | Tailwind CSS + shadcn/ui                            |
| Состояние             | TanStack Query v5 (серверное) + Zustand v5 (клиентское)|
| Формы                 | React Hook Form + Zod                               |
| Графики               | Recharts                                            |
| Анимации              | Framer Motion + Lottie                              |
| QR сканер             | @zxing/browser (WebRTC камера) + file upload        |
| Роутер                | React Router v7                                     |
| HTTP                  | Axios                                               |

### Инфраструктура
| Компонент    | Технология                                                           |
|--------------|----------------------------------------------------------------------|
| База данных  | Supabase PostgreSQL (`supabase/postgres`)                             |
| Аутентификация | Supabase GoTrue v2.x (JWT issuer, user management)                 |
| Очередь      | RabbitMQ 3 (+ DLQ; management-консоль — только во внутренней сети)   |
| Кэш          | Redis 7                                                              |
| Объектное хранилище | MinIO (S3-совместимое, `pgsty/minio`) — файлы экспорта/импорта |
| Reverse proxy | nginx (production): TLS-терминация, приём `https`, единственный публичный сервис |
| Контейнеры   | Docker Compose (self-hosted Supabase stack)                          |
| Резервные копии | `pg_dump` по расписанию + Supabase PITR; бэкап бакетов MinIO       |
| CI/CD        | GitHub Actions                                                       |

> **Версии Supabase Docker-образов** (`supabase/postgres`, `supabase/gotrue`, `supabase/studio`) берутся из официального файла  
> `docker-compose.yml` в репозитории [supabase/supabase](https://github.com/supabase/supabase/tree/master/docker).  
> Не используй `:latest` — Supabase требует согласованных версий между сервисами.

---

## 3. Доменная модель

### Сущности и связи

```
User (1) ──────────────────────── (N) Accrual
                                         │
                              ┌──────────┼──────────┐
                              │          │          │
                           Receipt      Tag   Category (N:N через AccrualCategory)
                              │
                         ReceiptItem (N:1) ─── Category (N:N)

User (1) ── (N) Project (1) ── (N) Accrual (необязательно)
User (1) ── (N) Category
User (1) ── (N) ChangeLog
```

### Accrual (начисление / транзакция)
```csharp
Accrual
├── Id                 Guid         PK
├── UserId             Guid         FK → User
├── Amount             decimal      обязательно
├── Date               DateTimeOffset обязательно
├── Type               AccrualType  Income | ReturnIncome | Expense | ReturnExpense
├── Currency           string       ISO 4217, default "RUB"
├── ExchangeRate       decimal?     курс на момент транзакции
├── CategoryId         Guid?        FK → Category
├── Description        string?
├── IncludeInStats     bool         включить в статистику
├── GroupId            Guid?        для группировки связанных транзакций
├── ProjectId          Guid?        FK → Project, независим от GroupId
├── ReceiptId          Guid?        FK → Receipt (nullable)
├── Tags               ICollection<AccrualTag>
└── CreatedAt          DateTimeOffset
```

> **Контракт агрегации по валюте (Epic 8, реализовано).** Каждый агрегат
> приводит сумму операции к **основной валюте** пользователя перед сложением по
> курсу, зафиксированному на момент операции — `Amount × (ExchangeRate ?? 1)`.
> Эталонное правило — `Accrual.AmountInBaseCurrency` (курс `null` означает, что
> операция уже в основной валюте, т.е. 1:1). Эквивалентное выражение продублировано
> **во всех** местах агрегации, и они должны меняться синхронно: `DashboardService`
> (summary, expenses-by-category, monthly-dynamics; top-categories наследует от
> expenses-by-category). Основная валюта хранится в
> `UserProfile.Currency` и управляется через `GET`/`PUT /api/v1/profile`. Курсы
> хранятся относительно основной валюты **на момент ввода**, поэтому смена основной
> валюты позже не пересчитывает исторические записи. Курс **обязателен**, когда
> валюта операции отличается от основной: это требует и форма, и `AccrualService`
> на сервере (операция в иностранной валюте без курса → 400), иначе агрегаты молча
> посчитали бы её 1:1.

### Project (проект)

`Project` принадлежит пользователю и содержит `Id`, `UserId`, обязательное `Name`,
необязательные `Description`, `Color`, `Icon`, `StartDate`, `EndDate`,
`DefaultCurrency`, `DefaultExchangeRate`, а также `IsArchived`, `ArchivedAt`,
`CreatedAt` и `UpdatedAt`. Даты проекта справочные. Названия могут повторяться.
Повторный запрос архивации сохраняет исходную дату `ArchivedAt`. При восстановлении
проекта она сбрасывается в `null`. В архивный проект нельзя добавить новые начисления.
Удаление проекта очищает `ProjectId` начислений,
сохраняя сами записи, `GroupId`, суммы, валюты и курсы. Проект использует `xmin`
для оптимистической блокировки. `DefaultCurrency` проверяется по кодам региональных
валют .NET. Подсказки валюты и курса не применяются к операциям
автоматически и не меняют сохранённые курсы. Статистика проекта пересчитывает каждую
операцию по её собственному курсу в базовую валюту владельца (§9, Epic 12).
### Receipt (чек)
```csharp
Receipt
├── Id                 Guid         PK
├── UserId             Guid         FK → User (изоляция данных, global query filter)
├── FD                 long?        Фискальный документ
├── FN                 string?      Фискальный номер
├── FPD                string?      Фискальный признак документа
├── AmountInKopecks    long         обязательно (в копейках)
├── Date               DateTimeOffset обязательно
├── ExternalNumber     string?      номер чека во внешней системе
├── ShiftNumber        int?         номер смены
├── INN                string?
├── Cashier            string?      ФИО кассира
├── Organization       string?
├── Address            string?
├── TaxationType       TaxationType?
├── FetchStatus        ReceiptFetchStatus Pending | Fetched | Failed | RetryLimit
├── FetchAttempts      int          (0–5)
├── FirstFetchAttemptAt DateTimeOffset? время первого обращения к провайдеру
├── NextFetchAt        DateTimeOffset? дата следующей попытки получения
├── RawMetadata        string?      JSON ответа провайдера
└── Items              ICollection<ReceiptItem>
```

### ReceiptItem (позиция чека)
```csharp
ReceiptItem
├── Id                 Guid
├── ReceiptId          Guid         FK → Receipt
├── Name               string       обязательно
├── Price              decimal      обязательно (в рублях)
├── Quantity           decimal      обязательно
├── Sum                decimal      обязательно
└── Categories         ICollection<ReceiptItemCategory>
```

### Category (категория)
```csharp
Category
├── Id                 Guid
├── UserId             Guid?        null = системная категория
├── Name               string
├── Icon               string       код иконки (Lucide)
├── Color              string       HEX цвет
└── IsSystem           bool
```

### TaxationType (вид налогообложения)
```csharp
public enum TaxationType
{
    Osn  = 1,   // ОСН — общая система
    Usn  = 2,   // УСН — упрощённая
    Envd = 4,   // ЕНВД — единый налог на вменённый доход
    Eshn = 8,   // ЕСХН — сельскохозяйственный
    Psn  = 16,  // ПСН — патентная
    Npd  = 32,  // НПД — самозанятые
}
```
Значения соответствуют числовым кодам из API ПроверкаЧека. При маппинге ответа провайдера: `(TaxationType?)data.taxationType`.

### Роли и авторизация

```
Роль    | Хранение                          | Доступ к данным
--------|-----------------------------------|-----------------------------------------
user    | app_metadata.role = "user"        | только свои записи (фильтр по UserId)
admin   | app_metadata.role = "admin"       | все записи всех пользователей
```

**Механизм:**
- Роль хранится в `app_metadata.role` пользователя GoTrue и попадает в JWT-клейм
- .NET-бэкенд читает роль через `ICurrentUserService` (инжектится в сервисы)
- Сервисы не знают про HTTP — только про `ICurrentUserService`

```csharp
public interface ICurrentUserService
{
    Guid UserId { get; }
    bool IsAdmin { get; }
}
```

**Изоляция данных в сервисах:**
```csharp
// AccrualService — паттерн применяется везде
var query = _db.Accruals.AsQueryable();
if (!_currentUser.IsAdmin)
    query = query.Where(a => a.UserId == _currentUser.UserId);
```

**Назначение роли admin** — через GoTrue Admin API (не через .NET):
```bash
PATCH /auth/v1/admin/users/{userId}
{ "app_metadata": { "role": "admin" } }
```
В seed-скрипте это выполняется при первом запуске.

### ChangeLog (лог изменений)
Журнал принадлежит владельцу изменённой операции или проекта. Создание, редактирование, архивация, восстановление и удаление проекта записываются в журнал; привязка и открепление отражаются в изменениях начисления. Изменения тегов
и позиций чека входят в запись операции даже при неизменных сумме и описании.
Исторические записи об удалённых из приложения месячных бюджетах остаются в журнале.

```csharp
ChangeLog
├── Id                 Guid
├── UserId             Guid
├── EntityType         string       "Accrual" | "Project" | ...
├── EntityId           Guid
├── Action             string       "Create" | "Update" | "Delete"
├── Timestamp          DateTimeOffset
├── ValuesBefore       string?      JSON
└── ValuesAfter        string?      JSON
```

### BackgroundTask (статус async импорта/экспорта)
```csharp
BackgroundTask
├── Id                 Guid         PK
├── UserId             Guid         FK → User (изоляция)
├── Type               TaskType     ImportFns | ExportCsv
├── DispatchPayload    string?      внутренний ключ файла или фильтр экспорта до передачи в Hangfire
├── Status             TaskStatus   Pending | Running | Done | Failed
├── Progress           int          0–100
├── ResultObjectKey    string       криптослучайный opaque-ключ объекта в MinIO (256-бит); назначается при создании и стабилен на всё время жизни задачи (повтор перезаписывает тот же объект, без «осиротевших» файлов); не раскрывается клиенту; скачивается только при Status == Done
├── Error              string?      стандартизированный текст ошибки при Failed (без деталей инфраструктуры; полное исключение пишется в лог)
├── Attempts           int          число сделанных попыток; падение переводит в Failed только после исчерпания MaxAttempts (= 3)
├── CreatedAt          DateTimeOffset
└── CompletedAt        DateTimeOffset?
```
Файлы экспорта/импорта хранятся в приватном бакете MinIO (`finance-files`); скачивание — только через ручку сервиса `GET /jobs/{id}/result` (стрим через backend, проверка владельца, rate-limit). Presigned URL не используется.
Упавшая попытка не финальна: задача остаётся `Running` и перепланируется (back-off, как у `ReceiptFetchJob`) до `MaxAttempts`, после чего становится терминально `Failed` — UI всё это время показывает «в процессе», а по достижении терминального статуса получает корректный `Done`/`Failed`.
После загрузки исходного XLSX в MinIO сервис импорта сохраняет ключ файла вместе с задачей.
Для экспорта сохраняется фильтр. API возвращает `jobId` после фиксации транзакции.
Каждые пять секунд `DurableJobDispatcher` проверяет ещё не переданные задачи.
Он блокирует строку через `FOR UPDATE SKIP LOCKED` и очищает `DispatchPayload` после
успешного `Enqueue`. При сбое транзакция откатывается, поэтому задачу можно отправить
после перезапуска. Сбой после отправки до фиксации может привести к повторной доставке.
Блокировка по идентификатору задачи исключает параллельное выполнение, а обработчики
пропускают задачи в конечном состоянии. Старые задания без параметров требуют ручной проверки.

Парсер XLSX сверяет «Итого по чеку» во всех строках одного чека. Сумма должна быть
положительной, выражаться целым числом копеек и помещаться в поле базы данных.
При ошибке весь чек пропускается. Все его строки входят в `RowsFailed`, а причина
попадает в `Warnings`. После исправления файл можно импортировать снова.

---

## 4. Архитектура Backend

### Структура Solution

```
FinanceTracker.slnx
├── src/
│   ├── FinanceTracker.Domain/           # Сущности, Value Objects, Domain Events
│   │   ├── Entities/
│   │   ├── Enums/
│   │   └── Exceptions/
│   │
│   ├── FinanceTracker.Application/      # Use Cases, Feature Slices
│   │   ├── Common/
│   │   │   ├── Interfaces/              # IUnitOfWork, IReceiptProvider, ICurrentUserService, ...
│   │   │   └── Dtos/                    # Shared DTOs (pagination, etc.)
│   │   └── Features/
│   │       ├── Accruals/
│   │       │   ├── AccrualService.cs
│   │       │   ├── AccrualValidator.cs
│   │       │   └── AccrualDtos.cs
│   │       ├── Categories/
│   │       ├── Dashboard/
│   │       ├── Receipts/
│   │       ├── Import/
│   │       └── ChangeLog/
│   │
│   ├── FinanceTracker.Infrastructure/   # EF Core, Wolverine, Hangfire, Redis, Refit
│   │   ├── Persistence/
│   │   │   ├── AppDbContext.cs
│   │   │   ├── UnitOfWork.cs
│   │   │   ├── Configurations/          # EF FluentAPI конфигурации
│   │   │   ├── Migrations/
│   │   │   └── Interceptors/            # ChangeLog EF Interceptor
│   │   ├── Messaging/
│   │   │   └── Messages/                # Wolverine messages
│   │   ├── BackgroundJobs/
│   │   │   └── ReceiptFetchJob.cs       # Hangfire job
│   │   ├── ExternalProviders/
│   │   │   ├── IReceiptProvider.cs
│   │   │   ├── ProverkaCheckaProvider.cs # Refit client
│   │   │   └── ProverkaCheckaModels.cs
│   │   └── Caching/
│   │       └── CacheKeys.cs
│   │
│   └── FinanceTracker.Api/              # ASP.NET Core API
│       ├── Controllers/
│       │   └── V1/
│       │       ├── AccrualsController.cs
│       │       ├── CategoriesController.cs
│       │       ├── DashboardController.cs
│       │       └── ChangeLogController.cs
│       ├── Middleware/
│       ├── Program.cs
│       └── appsettings.json
│
├── tests/
│   ├── FinanceTracker.UnitTests/
│   └── FinanceTracker.IntegrationTests/
│
├── Directory.Build.props
└── Directory.Packages.props
```

### Feature Slice структура (пример: Accruals)

```
Features/Accruals/
├── AccrualService.cs        # Create, Update, Delete, GetById, GetPaged
├── AccrualValidator.cs      # FluentValidation rules
├── AccrualDtos.cs           # request/response DTOs (один файл на фичу)
└── AccrualExceptions.cs     # domain-specific exceptions (если нужны)
```

Контроллер инжектит сервис напрямую:
```csharp
// AccrualsController.cs
[HttpPost]
public async Task<IActionResult> Create(
    [FromBody] CreateAccrualRequest request,
    [FromServices] AccrualService service,
    CancellationToken ct)
    => Ok(await service.CreateAsync(request, ct));
```

### Паттерны

| Паттерн             | Реализация                                                   |
|---------------------|--------------------------------------------------------------|
| Unit of Work        | `IUnitOfWork` → `UnitOfWork(AppDbContext)`, scope per request |
| Repository          | Через `DbSet<T>` внутри DbContext, без отдельного репо-класса |
| Rich Domain Model   | Бизнес-методы в entity, не в сервисах                        |
| Outbox/Inbox        | См. примечание ниже — на M3 сообщения публикуются после коммита, durable Postgres-outbox отложен |
| Idempotency         | `Idempotency-Key` header → хранится в БД, дедупликация       |
| Optimistic Locking  | `xmin` на Accrual, Project и UserProfile                              |
| Идентификаторы (PK) | **GUID v7** (`Guid.CreateVersion7()`, .NET 9+), генерация app-side — упорядоченность для локальности B-tree индекса |

### Аутентификация через Supabase GoTrue

GoTrue — сервис аутентификации из Supabase stack, запускается в Docker Compose.

```
Frontend                  GoTrue                     .NET API
   │  POST /auth/v1/token  │                              │
   │  (login/register)     │                              │
   │ ──────────────────── ►│  issues JWT (HS256)          │
   │ ◄──────────────────── │  secret = SUPABASE_JWT_SECRET│
   │                       │                              │
   │  GET /api/v1/accruals  Bearer <jwt>                  │
   │ ─────────────────────────────────────────────────── ►│
   │                                                      │ validates JWT
   │                                                      │ (shared secret)
```

**Принцип работы:**
- GoTrue хранит пользователей в схеме `auth.users` PostgreSQL
- Выпускает JWT с полем `sub` = UUID пользователя
- .NET API валидирует JWT по общему секрету (`SUPABASE_JWT_SECRET`) — без вызова GoTrue при каждом запросе
- В нашей схеме `public.user_profiles` хранится доп. информация (предпочтения, валюта), FK → `auth.users.id`
- EF Core работает только с `public.*` схемой, не трогает `auth.*`
- Frontend использует `@supabase/supabase-js` для login/register/logout

**Эндпоинты auth (GoTrue, не .NET):**
```
POST  http://localhost:9999/auth/v1/token?grant_type=password   login
POST  http://localhost:9999/auth/v1/signup                      register
POST  http://localhost:9999/auth/v1/logout                      logout
```

### API

- Базовый путь: `/api/v1/`
- Версионирование: через URL-сегмент (`v1`, `v2`)
- Аутентификация: JWT Bearer (токен от GoTrue); валидация — см. §11.1
- Scalar UI: `http://localhost:5000/scalar/v1`
- Hangfire Dashboard: **отключён** — UI не поднимаем; джобы наблюдаются через метрики/логи (§11.7)
- Для POST, PUT, PATCH и DELETE можно указать `Idempotency-Key: <uuid>`. Ключ действует
  24 часа в рамках пользователя, метода и пути. Первая запись в БД резервирует ключ
  в одной транзакции с изменениями операции. После завершения запроса сохраняются
  статус, JSON и `Location`. Повторить запрос нужно с теми же параметрами и телом
  (JSON сравнивается побайтово, для форм учитываются поля и файлы).
  При изменении запроса, смене роли пользователя или пока результат неизвестен сервер возвращает HTTP 409.
  Ключи с отпечатком прежней версии также возвращают 409 до истечения резервации.
  SPA создаёт UUID на каждое действие. При потере ответа клиент делает до двух повторов
  с прежним ключом, если пользователь не сменился. При HTTP 409 заголовок
  `Idempotency-Status: pending` отличает незавершённый повтор от другого конфликта.
  После исчерпания попыток клиент просит проверить результат перед новой отправкой.
  Фоновый сервис при запуске и затем каждый час удаляет просроченные записи пакетами.
- Запись операции, сканирование QR, загрузка чека и импорт новых операций сбрасывают
  кеш дашборда владельца после фиксации изменений. Если кеш недоступен, обработчик
  пишет предупреждение в лог. Сохранённая операция остаётся успешной.
- Категория операции должна быть системной или принадлежать владельцу операции.
  Экспорт CSV оставляет поле категории пустым для старых связей с чужими категориями.
  Удаление операции удаляет её чек того же владельца вместе с позициями. После этого
  чек можно импортировать снова, а отложенные задания пропустят удалённый чек.
- Rate limiting: глобально на API + усиленно на `/scan-qr` и login (§11.6)
- Изоляция данных: EF Core global query filters по `UserId`, admin — `IgnoreQueryFilters` (§11.2)

**Основные эндпоинты (.NET API — auth endpoints исключены, они обслуживаются GoTrue):**

```
GET    /api/v1/accruals           ?page,pageSize,dateFrom,dateTo,categoryId,amountMin,amountMax,type,projectId,withoutProject
POST   /api/v1/accruals
GET    /api/v1/accruals/{id}
PUT    /api/v1/accruals/{id}
DELETE /api/v1/accruals/{id}
PUT    /api/v1/accruals/{id}/project      привязать или открепить
PUT    /api/v1/accruals/bulk/project      массовая атомарная привязка или открепление

POST   /api/v1/accruals/scan-qr           сканирование QR → создание Accrual + постановка в FIFO-очередь чека
GET    /api/v1/accruals/{id}/receipt-status   статус подгрузки состава чека (Pending|Queued|Fetched|Failed|RetryLimit + позиция в очереди)

POST   /api/v1/accruals/import            АСИНХРОННЫЙ импорт Excel (.xlsx) из ФНС → { jobId } (202 Accepted)
POST   /api/v1/accruals/export            АСИНХРОННЫЙ экспорт в CSV (применяет фильтры) → { jobId } (202 Accepted)

GET    /api/v1/jobs/{id}                  статус фоновой задачи (Pending|Running|Done|Failed + progress)
GET    /api/v1/jobs/{id}/result           стрим файла из MinIO через сервис (rate-limited, проверка владельца); presigned URL не используется

GET    /api/v1/categories
POST   /api/v1/categories
PUT    /api/v1/categories/{id}
DELETE /api/v1/categories/{id}

GET    /api/v1/projects                  ?page,pageSize,isArchived
POST   /api/v1/projects
GET    /api/v1/projects/{id}
PUT    /api/v1/projects/{id}
PUT    /api/v1/projects/{id}/archive
PUT    /api/v1/projects/{id}/restore
DELETE /api/v1/projects/{id}
GET    /api/v1/projects/{id}/summary

GET    /api/v1/dashboard/summary
GET    /api/v1/dashboard/expenses-by-category   ?year,month
GET    /api/v1/dashboard/monthly-dynamics       ?months=6
GET    /api/v1/dashboard/top-categories         ?limit=5

GET    /api/v1/changelog                 ?entityType,page,limit
```

Список начислений, все четыре метода Dashboard и экспорт CSV принимают `projectId`
или `withoutProject=true`. Если передать оба параметра одновременно, API вернёт 400.
Без фильтра сохраняется общая статистика. Сводка проекта учитывает доходы, расходы
и возвраты с `IncludeInStats = true` за всё время, включая операции вне дат поездки.

В запросах на изменение данных можно передать заголовок `Idempotency-Key`.

```http
POST /api/v1/projects
Content-Type: application/json

{"name":"Japan 2027","description":"Trip expenses","defaultCurrency":"JPY","defaultExchangeRate":0.6}

PUT /api/v1/accruals/018f0000-0000-7000-8000-000000000002/project
Content-Type: application/json

{"projectId":"018f0000-0000-7000-8000-000000000001"}

PUT /api/v1/accruals/018f0000-0000-7000-8000-000000000002/project
Content-Type: application/json

{"projectId":null}

PUT /api/v1/accruals/bulk/project
Content-Type: application/json

{"accrualIds":["018f0000-0000-7000-8000-000000000002"],"projectId":null}
```

В специальном PUT поле `projectId` обязательно, `null` снимает связь. В полном
`PUT /accruals/{id}` пропуск поля сохраняет связь, а явный `null` снимает её.
При создании начисления и сканировании QR можно указать `projectId`; фоновая
загрузка чека сохраняет привязку. Импорт принимает необязательное поле `projectId`
в multipart-форме вместе с `.xlsx`: привязываются только новые операции, дубликаты
не изменяются. Экспорт принимает фильтры проекта и включает `ProjectId`,
`ProjectName` и `GroupId` в CSV. OpenAPI `/openapi/v1.json` содержит примеры
создания проекта и индивидуальной и массовой привязки/открепления.
### Интеграция с ПроверкаЧека

```
┌──────────────┐   QR scan   ┌─────────────┐
│   Frontend   │ ──────────► │    API      │
└──────────────┘             └──────┬──────┘
                                    │ 1. Создать Accrual (без состава)
                                    │ 2. Publish ReceiptFetchRequested (Wolverine)
                                    ▼
                             ┌──────────────┐
                             │  Wolverine   │  RabbitMQ
                             │  Consumer    │
                             └──────┬───────┘
                                    │ 3. Enqueue Hangfire job
                                    ▼
                             ┌──────────────────┐
                             │  ReceiptFetchJob  │  Hangfire
                             └──────┬────────────┘
                                    │ 4. IReceiptProvider.GetReceiptAsync()
                                    ▼
                             ┌──────────────────────┐
                             │  ProverkaCheka API    │
                             │  (Refit + Polly)      │
                             └──────────────────────┘
```

**Тип операции по QR.** Поле `n` описывает движение денег у продавца. При создании
операции для покупателя `1` означает расход (`Expense`), `2` — возврат расхода
(`ReturnExpense`), `3` — доход (`Income`), `4` — возврат дохода (`ReturnIncome`).
Тип ранее созданных операций автоматически не меняется, поскольку пользователь мог его отредактировать.

**Валюты чеков.** QR содержит сумму в рублях. Если основная валюта
отличается от RUB, `scan-qr` требует положительный `exchangeRate` за 1 RUB в основной
валюте. Без курса запрос отклоняется до постановки в очередь. Для рублёвого профиля
пересчёт не применяется.

**Глобальная FIFO-очередь к провайдеру (C1 + H1):**
- Все запросы состава чека идут через **одну общую FIFO-очередь**, обрабатываемую строго **последовательно** — выделенная Hangfire-очередь `receipts` с `WorkerCount = 1`. Провайдера не зовём параллельно.
- **Round-robin справедливость между юзерами:** следующий чек выбирается по кругу — по одному от каждого юзера, чтобы один пользователь не монополизировал общий лимит 15/день.
- **Per-user дневной cap** (напр. ≤ 5/день) дополнительно ограничивает монополизацию.
- Юзеру виден статус подгрузки через `GET /accruals/{id}/receipt-status`: `Queued (позиция N)` → `Fetched | Failed | RetryLimit`.

**Ограничение 15 запросов в день:**
- Счётчик хранится в Redis: `receipt:daily-count:{date}`, TTL = до конца текущих суток (UTC)
- Перед каждым обращением к провайдеру процессор проверяет глобальный и персональный лимиты в Redis.
  HTTP-клиент ограничивает время ожидания и использует circuit breaker. Повтор назначает очередь,
  чтобы каждая отправка снова проходила проверку квоты.
- При превышении: запрос остаётся в очереди и переносится на следующий день
- **Redis недоступен → fail-closed (H4):** счётчик недоступен ⇒ провайдера не вызываем, обработку очереди приостанавливаем до восстановления Redis (лимит провайдера важнее доступности подгрузки)

**Стратегия повторных попыток (Схема 2, код `2` — чек ещё не в БД ФНС):**
```
Попытка 1: сразу (T)
Попытка 2: T + 6 часов
Попытка 3: T + 1 день
Попытка 4: T + 3 дня
Попытка 5: T + 10 дней
```
- Сроки считаются от `Receipt.FirstFetchAttemptAt`. Ожидание квоты до первого обращения
  не запускает отсчёт. Для старых чеков без этой даты отсчёт начинается при следующем
  вызове с сохранением числа попыток. Обработчик проверяет `NextFetchAt` до расхода
  квоты. При пропуске нескольких сроков между обращениями выдерживается минимум 10 минут.
- **Идемпотентность джобы (M2):** перед вызовом провайдера джоба проверяет `FetchStatus` — повторный/дублирующий запуск не плодит дублей и лишних вызовов.
- **Dead-letter queue (M3):** исчерпание 5 попыток (или код `3`) → сообщение уходит в DLQ (Wolverine error handling / RabbitMQ DLX), `Receipt.FetchStatus = RetryLimit`, статус виден юзеру.
- Два механизма отсрочки композируются: «квота на сегодня исчерпана» (перенос на завтра) vs «код 2 — ещё не готов» (схема T+6h/+1d/…).

---

## 5. Архитектура Frontend

### Feature Sliced Design (FSD) структура

```
src/
├── app/                    # Инициализация, роутер, провайдеры, тема
│   ├── providers/
│   ├── router.tsx
│   └── store/              # Zustand: auth, theme, global UI state
│
├── pages/                  # Страницы-маршруты
│   ├── DashboardPage/
│   ├── AccrualsPage/
│   ├── AccrualDetailPage/
│   ├── CategoriesPage/
│   ├── ChangeLogPage/
│   └── LoginPage/
│
├── widgets/                # Составные блоки (используют features)
│   ├── AccrualList/
│   ├── DashboardCharts/
│   └── Navbar/
│
├── features/               # Функциональные блоки с бизнес-логикой
│   ├── accrual-create/     # Форма создания + сканер QR
│   ├── accrual-edit/
│   ├── accrual-filter/
│   ├── receipt-scan/       # QR сканирование
│   ├── category-manage/
│   ├── import-export/
│   └── auth/
│
├── entities/               # Бизнес-сущности (типы, хуки запросов, карточки)
│   ├── accrual/
│   ├── category/
│   └── receipt/
│
└── shared/                 # UI kit, утилиты, API клиент
    ├── ui/                 # shadcn/ui компоненты + кастомные
    ├── api/                # Axios instance, инвалидация кэша
    ├── hooks/
    └── lib/
```

### Ключевые UI/UX решения

| Требование              | Реализация                                               |
|-------------------------|----------------------------------------------------------|
| Оптимистичные обновления| TanStack Query `optimisticMutations`                     |
| Скелетоны загрузки      | shadcn/ui Skeleton компоненты                            |
| Тёмная тема (default)   | Tailwind `darkMode: 'class'`, Zustand хранит выбор       |
| Адаптивность            | Tailwind responsive breakpoints, mobile-first            |
| Анимации                | Framer Motion для переходов + Lottie для пустых состояний|
| QR сканирование         | @zxing/browser (камера) + file input                     |
| Чарты                   | Recharts (PieChart, LineChart, BarChart)                 |

### Цветовая палитра (CSS custom properties)

Тема задаётся CSS-переменными в oklch-пространстве. Подключаются глобально в `app/styles/globals.css` и доступны через Tailwind как `var(--<token>)`.

```css
/* Фоновые слои (от тёмного к светлому) */
--bg-dark:      oklch(0.1  0.005 255);  /* самый тёмный фон — модалки, оверлеи */
--bg:           oklch(0.15 0.005 255);  /* основной фон страницы               */
--bg-light:     oklch(0.2  0.005 255);  /* карточки, панели                    */

/* Текст */
--text:         oklch(0.96 0.01  255);  /* основной текст                      */
--text-muted:   oklch(0.76 0.01  255);  /* второстепенный текст, плейсхолдеры  */

/* Разделители и акценты */
--highlight:    oklch(0.5  0.01  255);  /* выделение строк, hover-подсветка    */
--border:       oklch(0.4  0.01  255);  /* основные границы                    */
--border-muted: oklch(0.3  0.01  255);  /* тонкие разделители                  */

/* Семантические цвета */
--primary:      oklch(0.76 0.1   255);  /* основной акцент (синий)             */
--secondary:    oklch(0.76 0.1    75);  /* вторичный акцент (жёлто-зелёный)    */
--danger:       oklch(0.7  0.05   30);  /* ошибки, удаление                    */
--warning:      oklch(0.7  0.05  100);  /* предупреждения                      */
--success:      oklch(0.7  0.05  160);  /* успех, положительный баланс         */
--info:         oklch(0.7  0.05  260);  /* информационные сообщения            */
```

**Соответствие доменным понятиям:**
| Элемент UI                       | Токен              |
|----------------------------------|--------------------|
| Доходы / положительный баланс    | `--success`        |
| Расходы                          | `--danger`         |
| Статус «Ожидание» чека           | `--info`           |
| Основная кнопка / ссылка         | `--primary`        |
| Категория (дополнительный тон)   | `--secondary`      |

---

## 6. Инфраструктура и Docker Compose

```yaml
# docker-compose.yml (схема)
services:
  # ── Supabase stack ───────────────────────────────────────────
  supabase-db:
    image: supabase/postgres:15.1.0.147
    # PostgreSQL с Supabase расширениями
    # Содержит схему auth.* (GoTrue) и public.* (приложение)

  supabase-auth:
    image: supabase/gotrue:v2.143.0
    depends_on: [supabase-db]
    ports: ["9999:9999"]
    environment:
      GOTRUE_JWT_SECRET: ${SUPABASE_JWT_SECRET}
      GOTRUE_DB_DATABASE_URL: postgres://...
      GOTRUE_SITE_URL: http://localhost:3000
    # Auth API: http://localhost:9999/auth/v1/

  supabase-studio:
    image: supabase/studio:latest
    ports: ["3001:3000"]            # dev: на localhost допустимо; prod: НЕ публиковать наружу
    # Supabase Studio и RabbitMQ-консоль — административные панели; в production доступ
    # только через внутреннюю сеть / VPN / SSH-туннель, не через публичный nginx

  # ── Приложение ───────────────────────────────────────────────
  redis:
    image: redis:7-alpine
    # FusionCache backplane + rate limit счётчики

  rabbitmq:
    image: rabbitmq:3-management
    ports: ["15672:15672"]          # dev only; prod: management-консоль во внутренней сети
    # Шина сообщений + DLQ для терминальных ошибок подгрузки чека

  minio:
    image: quay.io/minio/minio       # S3-совместимое хранилище (pgsty/minio)
    command: server /data --console-address ":9001"
    ports: ["9000:9000", "9001:9001"]   # 9000 — S3 API, 9001 — консоль (prod: консоль во внутр. сети)
    environment:
      MINIO_ROOT_USER: ${MINIO_ROOT_USER}
      MINIO_ROOT_PASSWORD: ${MINIO_ROOT_PASSWORD}
    # Бакет finance-files: файлы экспорта/импорта

  backend:
    build: ./backend
    depends_on: [supabase-db, supabase-auth, redis, rabbitmq, minio]
    ports: ["5000:8080"]
    environment:
      SUPABASE_JWT_SECRET: ${SUPABASE_JWT_SECRET}
      MINIO_ENDPOINT: http://minio:9000
      MINIO_ROOT_USER: ${MINIO_ROOT_USER}
      MINIO_ROOT_PASSWORD: ${MINIO_ROOT_PASSWORD}
    # Scalar UI:  http://localhost:5000/scalar/v1
    # Health:     /health/live, /health/ready    Метрики: /metrics
    # Hangfire Dashboard отключён

  frontend:
    build: ./frontend
    depends_on: [backend, supabase-auth]
    ports: ["3000:80"]
    environment:
      VITE_SUPABASE_URL: http://localhost:9999
      VITE_SUPABASE_ANON_KEY: ${SUPABASE_ANON_KEY}   # @supabase/supabase-js v2.x
      VITE_API_URL: http://localhost:5000

  # ── Production-only ──────────────────────────────────────────
  nginx:
    image: nginx:alpine
    ports: ["443:443", "80:80"]
    # Reverse proxy: TLS-терминация, приём https. ЕДИНСТВЕННЫЙ сервис в публичном контуре.
    # Внутренние панели (Studio, RabbitMQ, MinIO console) наружу не выставляются.

  # Резервные копии (M4): cron pg_dump → MinIO/внешнее хранилище + Supabase PITR; бэкап бакетов MinIO
```

### CI/CD (GitHub Actions)
```yaml
# .github/workflows/ci.yml
on: [push, pull_request]
jobs:
  backend:
    - dotnet restore
    - dotnet build --no-restore
    - dotnet test --no-build
  frontend:
    - npm ci
    - npm run lint
    - npm run type-check
    - npm run test
```

---

## 7. Тесты

### Unit тесты (`FinanceTracker.UnitTests`)
| # | Тест                                                           |
|---|----------------------------------------------------------------|
| 1 | CreateAccrualCommandValidator — валидные данные проходят       |
| 2 | CreateAccrualCommandValidator — сумма = 0 не проходит          |
| 3 | AccrualType — тип Expense корректно учитывается в статистике   |
| 4 | ReceiptFetchRateLimiter — превышение лимита 15 возвращает false|
| 5 | Receipt retry schedule — правильно вычисляет NextFetchAt       |
| 6 | Accrual — пересчёт суммы в основную валюту по курсу ввода       |
| 7 | DashboardQueryHandler — топ-5 категорий возвращает <= 5        |
| 8 | Category validator — пустое имя не проходит                    |
| 9 | CsvExporter — генерирует корректный CSV                        |
|10 | JsonImporter — парсит формат ФНС и создаёт транзакции          |

### Integration тесты (`FinanceTracker.IntegrationTests`)
| # | Тест                                                          |
|---|---------------------------------------------------------------|
|11 | Wolverine message bus — ReceiptFetchRequested доходит до consumer |
|12 | EF Core + PostgreSQL — Accrual сохраняется с тегами           |

---

## 8. Seed-данные

| Сущность    | Кол-во | Описание                                          |
|-------------|--------|---------------------------------------------------|
| Users       | 3      | `user@personal.ru` (user) / `user@family.ru` (user) / `admin@finance.ru` (admin) |
| Categories  | 12     | Продукты, Транспорт, Кафе, Здоровье, ЖКХ, ...    |
| Accruals    | 200+   | За последние 6 месяцев, оба пользователя          |
| Receipts    | 10+    | Привязаны к части транзакций                      |

---

## 9. План разработки (Epics → Stories → Tasks)

### Epic 1: MVP — базовая инфраструктура + Auth + Начисления + Категории

**Story 1.1: Инициализация проекта**
- [x] T1.1.1 Создать .NET solution (`.slnx`, `Directory.Build.props`, `Directory.Packages.props`)
- [x] T1.1.2 Добавить проекты: Domain, Application, Infrastructure, Api
- [x] T1.1.3 Настроить EF Core + AppDbContext + UnitOfWork
- [x] T1.1.4 Настроить Serilog + appsettings.json
- [x] T1.1.5 Настроить Microsoft.AspNetCore.OpenApi + Scalar UI с версионированием
- [x] T1.1.6 Создать Docker Compose (postgres + redis + rabbitmq + backend + frontend)
- [x] T1.1.7 Инициализировать frontend (Vite + React 19 + TypeScript 5.9 + Tailwind + shadcn/ui)
- [x] T1.1.8 Настроить FSD структуру папок frontend
- [x] T1.1.9 Поднять MinIO (S3) в Docker Compose + бакет `finance-files` + клиент в Infrastructure
- [x] T1.1.10 Health checks (`/health/live`, `/health/ready`) с пробами Postgres/Redis/RabbitMQ; liveness/readiness probes
- [x] T1.1.11 Глобальный rate limiting middleware (ASP.NET Core) + усиленные политики на `/scan-qr` и login
- [x] T1.1.12 EF Core global query filters по `UserId` (admin — `IgnoreQueryFilters`)
- [x] T1.1.13 OpenTelemetry + Prometheus endpoint `/metrics`
- [ ] T1.1.14 nginx reverse proxy (TLS/https) — production-конфиг; убрать публичные порты внутренних панелей _(отложено по решению заказчика — production-контур пока не разворачиваем)_

**Story 1.2: Аутентификация и роли (Supabase GoTrue)**
- [x] T1.2.1 Настроить GoTrue сервис в Docker Compose (переменные, DB URL, JWT secret)
- [x] T1.2.2 Настроить .NET JWT-валидацию по `SUPABASE_JWT_SECRET`: пиннинг `HS256`, проверка `iss/aud/exp`; роль — строго из `app_metadata.role` (никогда из `user_metadata`)
- [x] T1.2.3 Реализовать `ICurrentUserService` + `CurrentUserService` (читает UserId и IsAdmin из HttpContext)
- [x] T1.2.4 Создать `public.user_profiles` таблицу + EF Core entity, FK → `auth.users.id`
- [x] T1.2.5 Seed 3 пользователей (2 user + 1 admin) через GoTrue Admin API; назначить `app_metadata.role`
- [x] T1.2.6 Настроить `@supabase/supabase-js` клиент на фронтенде
- [x] T1.2.7 Страница Login (форма через Supabase client SDK)
- [x] T1.2.8 Auth context (Zustand) — хранить UserId, роль, сессию; ProtectedRoute + AdminRoute
- [x] T1.2.9 Закрыть публичный signup в GoTrue; регистрацию юзеров делает админ через Admin API. Email-подтверждение и капчу не включаем
- [x] T1.2.10 Rate-limit на login (защита от брутфорса / credential stuffing)

**Story 1.3: Категории**
- [x] T1.3.1 Category entity + миграция + seed 12 категорий
- [x] T1.3.2 CRUD эндпоинты /api/v1/categories с FluentValidation
- [x] T1.3.3 Страница категорий: список + создание + редактирование + удаление
- [x] T1.3.4 Выбор иконки (Lucide) и цвета HEX в форме

**Story 1.4: Начисления (Accruals) CRUD**
- [x] T1.4.1 Accrual, ReceiptItem, AccrualTag entities + миграции
- [x] T1.4.2 CRUD эндпоинты /api/v1/accruals с пагинацией и FluentValidation
- [x] T1.4.3 Поддержка тегов и GroupId
- [x] T1.4.4 ChangeLog EF Interceptor (значения до/после в JSON)
- [x] T1.4.5 Список начислений с пагинацией, скелетон-загрузка
- [x] T1.4.6 Форма создания/редактирования начисления (оптимистичные обновления)
- [x] T1.4.7 Ручное добавление позиций чека к начислению

---

### Epic 2: Дашборд и визуализация

**Story 2.1: Dashboard endpoints**
- [x] T2.1.1 GET /dashboard/summary (общий баланс, доходы/расходы за месяц)
- [x] T2.1.2 GET /dashboard/expenses-by-category (данные для круговой диаграммы)
- [x] T2.1.3 GET /dashboard/monthly-dynamics (6 месяцев)
- [x] T2.1.4 GET /dashboard/top-categories (топ-5)
- [x] T2.1.5 Кэширование ответов Dashboard через FusionCache (TTL 5 мин), ключи **с UserId**; инвалидация при изменении начислений

**Story 2.2: Dashboard UI**
- [x] T2.2.1 Страница Dashboard с компоновкой виджетов
- [x] T2.2.2 PieChart расходов по категориям (Recharts)
- [x] T2.2.3 LineChart динамики за 6 месяцев (Recharts)
- [x] T2.2.4 Топ-5 категорий (горизонтальный BarChart)
- [x] T2.2.5 Сводные карточки (доход, расход, баланс месяца)

---

### Epic 3: Фильтрация и поиск

**Story 3.1: Фильтры начислений**
- [x] T3.1.1 Backend: query params dateFrom/dateTo, categoryId, amountMin/Max, type
- [x] T3.1.2 Frontend: компонент FilterPanel
- [x] T3.1.3 Синхронизация фильтров с URL query params

---

### Epic 4: Сканирование QR-чеков

**Story 4.1: Провайдер ПроверкаЧека**
- [x] T4.1.1 Интерфейс `IReceiptProvider` + Refit клиент `ProverkaCheckaClient`
- [x] T4.1.2 Тайм-аут и circuit breaker Polly для Refit, повторные обращения через очередь
- [x] T4.1.3 Rate limiter (≤15/день) через Redis INCR + TTL; **fail-closed при недоступности Redis**
- [x] T4.1.4 Маппинг ответа API → Receipt + ReceiptItems (вручную)
- [x] T4.1.5 Валидация строки QR (формат `t=&s=&fn=&i=&fp=&n=`) до постановки в очередь
- [x] T4.1.6 Добавить `Receipt.UserId` + per-user дневной cap на запросы к провайдеру

**Story 4.2: Фоновая обработка чеков**
- [x] T4.2.1 Wolverine message `ReceiptFetchRequested` + consumer handler; DLQ для терминальных ошибок
- [x] T4.2.2 Глобальная FIFO-очередь `receipts` (`WorkerCount = 1`, последовательная обработка) + round-robin между юзерами
- [x] T4.2.3 Hangfire job `ReceiptFetchJob` с Schedule (схема 2: +6ч, +1д, +3д, +10д); идемпотентность по `FetchStatus`
- [x] T4.2.4 Обновление `Receipt.FetchStatus` после успеха/ошибки/лимита; перевод в `RetryLimit` → DLQ

**Story 4.3: Сканер на фронтенде**
- [x] T4.3.1 QrScanner компонент (камера через @zxing/browser + загрузка файла)
- [x] T4.3.2 Поток: скан QR → POST /accruals/scan-qr → создание начисления
- [x] T4.3.3 Индикатор статуса подгрузки чека (`GET /accruals/{id}/receipt-status`): Queued (позиция) / Получен / Ошибка / Лимит попыток

---

### Epic 5: Месячные бюджеты (функция удалена)

**Story 5.1: Бюджеты (исторические задачи; функция удалена в Story 5.2)**
- [x] T5.1.1 Budget entity + миграция + seed 3 бюджета
- [x] T5.1.2 CRUD эндпоинты /api/v1/budgets с FluentValidation
- [x] T5.1.3 GET /budgets/progress — расчёт процента расхода бюджета
- [x] T5.1.4 Страница бюджетов с прогресс-барами по категориям
- [x] T5.1.5 Форма создания/редактирования бюджета

**Story 5.2: Удаление бюджетов из приложения (отдельно от Epic 12)**
- [x] T5.2.1 Убрать месячные бюджеты из UI и API, подготовить миграцию БД с учётом существующих данных, обновить тесты и документацию.

Миграция `ArchiveMonthlyBudgets` переименовывает таблицу в `public.monthly_budgets_archive`. Приложение больше не читает и не пополняет архив. Удаление категории сохраняет архивные строки, удаление аккаунта по-прежнему удаляет его данные. Перед откатом миграции нужно восстановить удалённые категории, на которые ссылается архив, иначе PostgreSQL не сможет вернуть внешний ключ.

---

### Epic 6: Импорт / Экспорт

**Story 6.1: Импорт из ФНС Excel (асинхронно)**
- [x] T6.1.1 Парсер Excel-формата (.xlsx) выгрузки чеков приложения «Налоги ФЛ» — ФНС теперь отдаёт `.xlsx`, не JSON (`ClosedXmlFnsReceiptParser`: столбцы по заголовкам, плоский лист «строка = позиция», группировка по «Номер чека», дедуп по `ExternalNumber + ИНН + дата`; каждый чек → Expense-начисление + связанный `Receipt` с `ReceiptItem`)
- [x] T6.1.2 POST /accruals/import → загрузка файла в MinIO + фоновая задача (Hangfire) → возвращает `jobId`
- [x] T6.1.3 Сущность `BackgroundTask` (статус/прогресс) + GET /jobs/{id} — реализовано вместе со Story 6.2 (общая инфраструктура задач); результат импорта — JSON-сводка `ImportSummary` через GET /jobs/{id}/result. Осталась только UI (6.1.4)
- [x] T6.1.4 UI: загрузка файла + опрос статуса задачи + отображение результата — страница `/import` (`pages/import`, фича `accrual-import`): выбор `.xlsx`, запуск фоновой задачи, живой статус и сводка (`ImportSummary` с предупреждениями). Завершение обрабатывается глобально (Story 6.3)

> **Ограничения импорта (осознанные):**
> - **Без провайдера.** Импорт не вызывает ProverkaCheka — работает и без токена; `capabilities.fnsImport` всегда `true`.
> - **Только рубли.** Импортированные начисления создаются как `RUB` без курса. Для пользователя с базовой валютой ≠ RUB сумма пока **не конвертируется** (считается 1:1 в базовой валюте). Пересмотреть, когда импорт понадобится не-RUB пользователям.
> - **Время без зоны.** В выгрузке нет таймзоны (локальное МСК); дата сохраняется как UTC «как есть», поэтому момент импортированного чека может отличаться на смещение МСК от отсканированного по QR.
> - **Ошибки по строкам видны пользователю.** Структурно нечитаемый файл → терминальный фейл; отдельная битая строка пропускается и попадает в `ImportSummary.Warnings`/`RowsFailed`.
> - **Атомарность.** Парсинг + вставка начислений/чеков + завершение задачи коммитятся одним `SaveChangesAsync` (сводка грузится первой) — транзиентный сбой не оставляет полу-импортированных строк, повтор пересчитывает корректно. Гонку параллельных задач страхует partial-unique индекс `receipts (UserId, ExternalNumber, INN, Date) WHERE ExternalNumber IS NOT NULL`.

**Story 6.2: Экспорт в CSV (асинхронно)**
- [x] T6.2.1 POST /accruals/export (применяет фильтры) → фоновая задача → CSV в приватный бакет MinIO (object key — криптослучайный токен)
- [x] T6.2.2 GET /jobs/{id}/result — стрим файла через сервис: проверка владельца (`BackgroundTask.UserId`) + rate-limit; presigned URL не используем
- [x] T6.2.3 Кнопка «Экспорт» в списке: запуск задачи + уведомление о готовности

**Story 6.3: Глобальное отслеживание фоновых задач на фронте**
- [x] T6.3.1 Глобальный стейт активных задач экспорта/импорта (`BackgroundTask`), не привязанный к странице. Реализовано: персистентный Zustand-стор `useBackgroundTasks` (`entities/background-task`, `localStorage`), app-level драйвер `BackgroundTaskTracker` в `AppProviders` (по `JobWatcher` на задачу — опрос идёт на **любой** странице), глобальные тосты `Done`/`Failed`, авто-скачивание готового CSV и сводка импорта, индикатор активных задач в шапке (`BackgroundTasksIndicator`). Переживает перезагрузку вкладки (восстановление по сохранённым `jobId`; флаг `handled` не даёт повторно скачать уже выданный файл, но добивает задачу, завершившуюся при закрытой вкладке) и очищается при смене пользователя. Экспорт переведён со страничного стейта на общий стор. Охватывает и экспорт (6.2), и импорт (6.1.4).

---

### Epic 7: Лог изменений

**Story 7.1: Change Log**
- [x] T7.1.1 GET /changelog с пагинацией и фильтром по entityType
- [x] T7.1.2 Страница журнала изменений

**Story 7.2: Переработка UI Журнала _(на потом)_**
- [ ] T7.2.1 Переработать UI страницы журнала (`frontend/src/pages/journal/ui/JournalPage.tsx`) — улучшить читаемость/навигацию

---

### Epic 8: Мультивалютность

**Story 8.1: Валюты**
- [x] T8.1.1 Поля Currency + ExchangeRate в Accrual entity
- [x] T8.1.2 Выбор основной валюты в профиле пользователя (`UserProfile.Currency`, `GET`/`PUT /api/v1/profile`, страница «Настройки»)
- [x] T8.1.3 Хранение курса на момент транзакции (`Accrual.ExchangeRate`; форма требует курс для иностранной валюты)
- [x] T8.1.4 Конвертация в основную валюту во **всех** агрегатах дашборда; см. «Контракт агрегации по валюте» у Accrual
- [ ] T8.1.5 (на потом) Автоподстановка курса из ЦБ РФ (cbr.ru) — заполнять `ExchangeRate` в форме автоматически по дате операции, с кэшем (FusionCache) и фолбэком на ручной ввод. Сейчас курс вводится только вручную

---

### Epic 9: Нефункциональные требования

- [ ] T9.1 Seed-данные: 200+ транзакций, 12 категорий, 2 пользователя
- [ ] T9.2 ≥10 unit тестов + ≥2 integration тестов
- [ ] T9.3 GitHub Actions CI pipeline (lint + тесты)
- [ ] T9.4 README.md с инструкцией по запуску
- [ ] T9.5 Вести REPORT.md в процессе разработки
- [ ] T9.6 Индексы: `(UserId, Date DESC)` для ленты + индексы по фильтрам (CategoryId, Type, Amount); проекция в DTO через `.Select()` (без N+1)
- [ ] T9.7 Метрики: длина очереди чеков, остаток дневной квоты провайдера, p99 ленты/дашборда, ошибки провайдера; алерты
- [ ] T9.8 Резервное копирование: pg_dump по расписанию + Supabase PITR; бэкап бакетов MinIO
- [ ] T9.9 Health checks + liveness/readiness пробы в Compose / оркестраторе

---

### Epic 10: Повторяющиеся транзакции _(поздний этап)_

**Story 10.1: Recurring Accruals**
- [ ] T10.1.1 Сущность `RecurringTemplate` (шаблон: Amount, Category, Type, Description, CronExpression)
- [ ] T10.1.2 CRUD эндпоинты /api/v1/recurring-templates
- [ ] T10.1.3 Hangfire recurring job — создаёт Accrual из шаблона по расписанию
- [ ] T10.1.4 Страница управления шаблонами повторяющихся транзакций
- [ ] T10.1.5 Отметка автоматически созданных Accruals (`SourceTemplateId`)

---

### Epic 11: Администрирование (multi-user) _(поздний этап)_

> Только для роли admin (`ICurrentUserService.IsAdmin`). Админ обходит EF global query filter, поэтому видит данные всех юзеров. Обычный пользователь **никогда** не должен видеть чужие данные — колонки/фильтры по юзеру гейтить по роли. `DisplayName` берётся из `public.user_profiles`, id — `auth.users.id`. Для пикера юзера переиспользовать общий themed `Select`.

**Story 11.1: Отображение владельца начисления**
- [ ] T11.1.1 Показывать `DisplayName` юзера в списке начислений и на главной (только для админа)
- [ ] T11.1.2 Показывать `id` юзера приглушённо внутри начисления (строка списка/детальная)

**Story 11.2: Фильтрация по юзеру**
- [ ] T11.2.1 Админ может фильтровать начисления по юзеру (фильтр + бэкенд-поддержка)
- [ ] T11.2.2 Аналитика/дашборд для админа фильтруется по юзеру

---

### Epic 12: Проекты (только Backend)

Пользователь объединяет доходы, расходы и возвраты в именованный проект и смотрит статистику за всю поездку, включая покупки до выезда. Без фильтра проекта общая статистика сохраняет прежнее поведение. В этом эпике меняются только бэкенд и контракт API.

**Правила учёта**

- У начисления может быть один проект или ни одного. `Accrual.ProjectId` независим от `GroupId`, который связывает части одной операции. Например, аренда самоката и залог могут иметь общий `GroupId` и входить в проект «Япония 2027» вместе с остальными покупками. Привязка одной записи не меняет остальные записи группы.
- Даты проекта справочные. В проект можно включить билеты, купленные до начала поездки, и возврат после её окончания. Названия проектов могут повторяться.
- Пользователь управляет своими проектами и начислениями. Администратор может создавать проекты для любого пользователя и управлять всеми записями. Владелец начисления и проекта должен совпадать при любой роли.
- Архивный проект доступен для просмотра и статистики. Новые привязки к нему запрещены до восстановления. Удаление проекта сохраняет начисления и очищает их `ProjectId`.

**Валюта и курс для ручного ввода**

Проект хранит необязательные подсказки `DefaultCurrency` (ISO 4217) и `DefaultExchangeRate` (количество единиц базовой валюты владельца за единицу валюты покупки). Можно оставить оба поля пустыми для поездки по нескольким странам или указать только валюту. Например, если пользователь получил 100 000 JPY за 60 000 RUB, он может сохранить `JPY` и курс `0.6`. При ручном вводе покупки на 500 JPY по этому курсу в статистику попадёт 300 RUB.

API отдаёт подсказки для предзаполнения формы. Пользователь может указать другую валюту или курс у любой операции. Для другой валюты курс из подсказки не подходит. Бэкенд не подставляет значения проекта при сохранении, сканировании QR, импорте или смене проекта. Для начисления в иностранной валюте по-прежнему нужен собственный курс. Изменение подсказок не пересчитывает сохранённые начисления.

Все маршруты ниже указаны относительно `/api/v1`. Тесты пишем до реализации соответствующей задачи.

**Критерий готовности каждой задачи Epic 12.** При проектировании, реализации и проверке каждой задачи применять требования Story 12.7. До закрытия задачи реализовать все применимые к ней проверки и покрыть их тестами.

**Story 12.1: Доменная модель и БД**
- [x] T12.1.1 Создать `Project : IUserOwnedEntity` с `Id` (GUID v7), `UserId`, обязательным `Name` (до 150 символов), необязательными `Description` (до 1000 символов), `Color`, `Icon`, `StartDate`, `EndDate`, `DefaultCurrency` (string?), `DefaultExchangeRate` (decimal?), а также `IsArchived`, `ArchivedAt` (DateTimeOffset?), `CreatedAt`, `UpdatedAt`. Для дат использовать `DateTimeOffset`.
- [x] T12.1.2 Реализовать на сущности редактирование, очистку подсказок, архивацию и восстановление проекта. При архивации установить `IsArchived = true` и записать в `ArchivedAt` текущее время сервера в UTC. Повторный запрос для уже архивного проекта сохраняет исходную дату. У нового или восстановленного проекта `IsArchived = false` и `ArchivedAt = null`.
- [x] T12.1.3 Добавить в `Accrual` поле `Guid? ProjectId` и навигационное свойство `Project`. Сохранить существующий `GroupId`.
- [x] T12.1.4 Реализовать `AssignProject()` и `RemoveProject()` без изменения суммы, валюты, курса и группы начисления.
- [x] T12.1.5 Настроить EF Core, глобальный фильтр по владельцу и оптимистическую блокировку проекта через системный столбец `xmin`.
- [x] T12.1.6 Добавить внешний ключ на проект и индексы для списка проектов `(UserId, IsArchived)` и выборки начислений по проекту и дате. Проверить варианты `(ProjectId, Date)` и `(UserId, ProjectId, Date)` в T12.4.5.
- [x] T12.1.7 Подготовить миграцию. У существующих начислений оставить `ProjectId = null`, сохранить все значения `GroupId`.

**Story 12.2: Управление проектами**
- [x] T12.2.1 Реализовать `ProjectService` и `ProjectsController`.
- [x] T12.2.2 Добавить DTO и FluentValidation. Проверять название, порядок дат, код валюты и положительность указанного курса. Возвращать обе подсказки, `IsArchived` и `ArchivedAt` в списке и карточке проекта. Поля архивации доступны клиенту только для чтения.
- [x] T12.2.3 `GET /projects` — список с пагинацией и фильтром по архивности.
- [x] T12.2.4 `GET /projects/{id}` — карточка проекта.
- [x] T12.2.5 `POST /projects` — создание проекта.
- [x] T12.2.6 `PUT /projects/{id}` — редактирование проекта, включая установку и сброс подсказок.
- [x] T12.2.7 `PUT /projects/{id}/archive` и `PUT /projects/{id}/restore` — архивация и восстановление.
- [x] T12.2.8 `DELETE /projects/{id}` — удаление проекта и снятие всех привязок без удаления начислений.

**Story 12.3: Привязка начислений**
- [x] T12.3.1 Поддержать `ProjectId` при создании и редактировании начисления. При обновлении без поля проекта сохранять текущую привязку, при явном `null` снимать её.
- [x] T12.3.2 `PUT /accruals/{id}/project` — привязать, перенести или открепить начисление через `projectId` без повторной передачи остальных полей.
- [x] T12.3.3 `PUT /accruals/bulk/project` — выполнить ту же операцию для списка `accrualIds`. Для открепления передавать `projectId: null`.
- [x] T12.3.4 Проверять доступ и совпадение владельцев для каждой записи.
- [x] T12.3.5 Запретить новые привязки к архивному проекту, сохранив возможность редактировать уже прикреплённые начисления.
- [x] T12.3.6 Возвращать идентификатор и название проекта в списке и карточке начисления.
- [x] T12.3.7 Выполнять массовые операции атомарно через `IUnitOfWork`. При ошибке в любой записи отменять всю операцию.

**Story 12.4: Фильтрация начислений**
- [x] T12.4.1 Добавить `ProjectId` в `AccrualFilterRequest` и запрос `GET /accruals`.
- [x] T12.4.2 Добавить `withoutProject=true` для выборки начислений без проекта.
- [x] T12.4.3 Применять фильтры совместно с периодом, категорией, суммой и типом до подсчёта количества записей и пагинации.
- [x] T12.4.4 Отклонять сочетание `projectId` и `withoutProject=true` с ошибкой валидации во всех методах, поддерживающих эти фильтры.
- [x] T12.4.5 Проверить планы PostgreSQL через `EXPLAIN ANALYZE` для пользователя и администратора на репрезентативном объёме данных. На PostgreSQL 15 для 100 000 операций в 1 000 проектах и 732 операций без проекта выборка владельца использовала `IX_accruals_UserId_ProjectId_Date`, выборка администратора по проекту — `IX_accruals_ProjectId_Date`. Сохранены оба индекса.

**Story 12.5: Статистика проектов**
- [x] T12.5.1 Поддержать `projectId` в `GET /dashboard/summary` для всех показателей, включая общий баланс.
- [x] T12.5.2 Поддержать `projectId` в `GET /dashboard/expenses-by-category`.
- [x] T12.5.3 Поддержать `projectId` в `GET /dashboard/monthly-dynamics`.
- [x] T12.5.4 Поддержать `projectId` в `GET /dashboard/top-categories`.
- [x] T12.5.5 Поддержать `withoutProject=true` во всех четырёх методах Dashboard.
- [x] T12.5.6 `GET /projects/{id}/summary` — вернуть название, базовую валюту владельца, доходы, расходы, баланс и число учтённых начислений за всё время без ограничения датами проекта или календарным месяцем.
- [x] T12.5.7 Учитывать `IncludeInStats`, возвраты и курс каждого начисления по правилу `Amount × (ExchangeRate ?? 1)`. Подсказки проекта в расчётах не использовать.
- [x] T12.5.8 Различать в ключах FusionCache пользователя, проект, выборку без проекта и общую выборку с учётом параметров запроса.
- [x] T12.5.9 Инвалидировать затронутые сводки после изменения начислений, переноса между проектами, открепления и удаления проекта. При переносе учитывать оба проекта.

**Story 12.6: Интеграция с чеками, импортом, экспортом и журналом**
- [x] T12.6.1 Принимать необязательный `ProjectId` при сканировании QR и сохранять привязку при последующей загрузке чека.
- [x] T12.6.2 Передавать необязательный `ProjectId` в фоновую задачу импорта Excel из ФНС. Привязывать только новые начисления, не менять дубликаты.
- [x] T12.6.3 Поддержать фильтры `projectId` и `withoutProject` при асинхронном экспорте CSV.
- [x] T12.6.4 Добавить в CSV столбцы `ProjectId` и `ProjectName`, сохранить `GroupId`.
- [x] T12.6.5 Записывать создание, редактирование, архивацию, восстановление и удаление проектов в журнал изменений.
- [x] T12.6.6 Отражать в журнале привязку, перенос и открепление начислений, включая массовые операции.

**Story 12.7: Авторизация и защита данных (сквозные требования для всех задач Epic 12)**
- [x] T12.7.1 Применять изоляцию по владельцу при чтении и изменении проектов через `ICurrentUserService` и глобальные фильтры EF Core.
- [x] T12.7.2 Разрешить администратору создавать проекты для выбранного пользователя, просматривать и изменять проекты всех владельцев.
- [x] T12.7.3 Запретить связывать данные разных владельцев даже администратору. Проверять это и в фоновых задачах.
- [x] T12.7.4 Поддержать `Idempotency-Key` для изменяющих запросов, включая массовые операции.
- [x] T12.7.5 Проверять права доступа к статистике до выдачи данных из кеша. Учитывать изменения, внесённые администратором от имени владельца.

**Story 12.8: Тестирование и документация**
- [x] T12.8.1 Покрыть доменные правила модульными тестами. Проверить согласованность `IsArchived` и `ArchivedAt` при создании, архивации, повторном запросе, восстановлении и новой архивации после восстановления.
- [x] T12.8.2 Проверить валидацию и сохранение подсказок, проект без подсказок, ввод другой валюты и сохранение исходных курсов после редактирования проекта.
- [x] T12.8.3 Проверить миграцию, CRUD, конкурентные изменения и сохранность начислений после удаления проекта на PostgreSQL через Testcontainers.
- [x] T12.8.4 Проверить права пользователя и администратора, включая попытки связать начисление и проект разных владельцев.
- [x] T12.8.5 Проверить атомарность и идемпотентность массовых операций.
- [x] T12.8.6 Проверить фильтры и статистику поездки за несколько месяцев с разными валютами, возвратами и исключёнными из статистики операциями.
- [x] T12.8.7 Проверить изоляцию и инвалидацию кеша при переносе начислений и удалении проекта.
- [x] T12.8.8 Проверить независимость `GroupId` и `ProjectId`, сохранение привязок при обработке QR, импорте и экспорте.
- [x] T12.8.9 Обновить описание реализованной модели, API и примеры запросов в `ARCHITECTURE.md` и OpenAPI.

---

## 10. Ключевые архитектурные решения и обоснование

| Решение | Обоснование |
|---------|-------------|
| Supabase GoTrue для Auth | Полноценный auth-сервис с управлением сессиями; .NET только валидирует JWT по shared secret — нет lock-in на ASP.NET Identity |
| Clean Architecture + Feature Slices (без CQRS) | Слои — тестируемость; Feature Slices — минимальный coupling; сервисы проще, чем Command/Query объекты |
| Wolverine (не MassTransit) | Нативная интеграция с EF Core для Outbox (план), простая настройка дюрабельности и DLQ; на M3 outbox отложен — см. примечание ниже |
| FusionCache + Redis | In-memory + Redis backplane = кэш выживает при рестарте |
| Ручной маппинг (не AutoMapper) | Явная типобезопасность, проще отлаживать, нет reflection оверхеда |
| TanStack Query + Zustand | TQ — серверное состояние (кэш, инвалидация); Zustand — клиентское UI состояние |
| ICollection / IReadOnlyCollection | Инкапсуляция коллекций, запрет внешних мутаций |
| DateTimeOffset вместо DateTime | Хранит timezone offset, корректно для финансовых записей |
| GUID v7 для всех PK | Упорядоченность по времени → локальность B-tree индекса (быстрее v4); id не секрет — защита ресурсов через authz + rate-limit + случайный object key |
| Idempotency Key | Защита от дублирования транзакций при retry на клиенте |
| Supabase PostgreSQL для Hangfire + Wolverine | Единая БД, нет дополнительных зависимостей |
| **Durable Postgres-outbox отложен (M3)** | При первоначальном выборе стека версии Npgsql у Weasel и EF Core были несовместимы. После перехода на EF Core 11 и Wolverine 7 схема доставки сохранена. `ReceiptScanService` публикует `ReceiptFetchRequested` **после** коммита. Если сообщение потеряется, периодический диспетчер найдёт ожидающий чек по записи `Receipt`. Перед подключением outbox нужно проверить совместимость пакетов с Npgsql 11 и включить публикацию в транзакцию EF Core. |
| Глобальная FIFO-очередь + round-robin (1 воркер) | Не превышаем лимит провайдера, не зовём API параллельно, честное распределение между юзерами (новые сканы входят через round-robin dispatch, не прямым enqueue) |
| Async импорт/экспорт через MinIO + BackgroundTask | Тяжёлые операции вне request-потока; файлы — в приватном S3-бакете; скачивание через ручку сервиса (стрим + проверка владельца + rate-limit), без presigned URL; object key — криптослучайный токен |
| EF Core global query filters | Изоляция по UserId по умолчанию, а не дисциплиной разработчика; admin — IgnoreQueryFilters |
| Redis fail-closed для квоты провайдера | Потеря счётчика не должна приводить к превышению лимита и бану ключа |
| Feature-gate загрузки чеков по токену провайдера | Нет токена ProverkaCheka → сканирование отключено целиком: `scan-qr` отдаёт `503` с кодом `receipt_scanning_disabled`, фоновые чеки в очереди ставятся на паузу (не жгут retry-бюджет), а `GET /api/v1/capabilities` (`{ receiptScanning, fnsImport }`) сообщает фронту, что выключить. **Флаг проверяется в рантайме**: токен можно добавить на бэке независимо от деплоя фронта, поэтому SPA не хардкодит доступность, а опрашивает `capabilities`. На токен завязан **только** `receiptScanning`. Импорт из ФНС провайдер не вызывает (парсит загруженный файл), поэтому `fnsImport` от токена **не зависит** и всегда `true` — импорт работает и без токена ProverkaCheka. |
| nginx как единственный публичный сервис | Внутренние панели (Studio, RabbitMQ, MinIO console) не выставляются в интернет; TLS на nginx |
| Hangfire Dashboard отключён | Не выставляем админ-UI в публичный контур; наблюдаемость — через метрики/логи |

---

## 11. Безопасность, масштабируемость, отказоустойчивость

> Раздел консолидирует решения по требованиям интернет-доступа, скорости чтения,
> асинхронности тяжёлых операций, изоляции данных и устойчивости очереди чеков.

### 11.1 Аутентификация и валидация JWT (C5)
- Валидация GoTrue-JWT по shared secret `SUPABASE_JWT_SECRET` с **пиннингом алгоритма `HS256`** (отвергаем `alg: none` и подмену), проверкой `iss`, `aud`, `exp`, подписи.
- Роль читается **строго из `app_metadata.role`** (server-controlled). `user_metadata` юзер меняет сам — оттуда роль не берём никогда (иначе эскалация до admin).
- `ICurrentUserService` отдаёт `UserId` (`sub`) и `IsAdmin`; HTTP-слой инкапсулирован.
- ⚠️ **На будущее — переход на асимметричную подпись (RS256/ES256):** сейчас HS256 + общий секрет в конфиге обеих сторон. Опционально перейти на асимметричные ключи GoTrue: приватный ключ только у GoTrue, публичный — в `/.well-known/jwks.json`, а `JwtBearer` валидирует через `Authority`/`MetadataAddress` (авто-загрузка и кэш JWKS). Плюсы: ротация ключей без передеплоя API, секрет не хранится на бэкенде. Минусы: сетевая зависимость от GoTrue при старте/refresh метаданных, чуть сложнее локалка. Пока остаёмся на HS256.

### 11.2 Изоляция данных — global query filters (H2)
- На всех сущностях с `UserId` (Accrual, Receipt, Category, Project, ChangeLog, BackgroundTask) — **EF Core global query filter** `e => _currentUser.IsAdmin || e.UserId == _currentUser.UserId`.
- Изоляция работает по умолчанию; ручной `WHERE UserId` больше не требуется и не должен дублироваться.
- Админ-сценарии — явный `IgnoreQueryFilters()` там, где это намеренно.
- Владелец проекта и начисления должен совпадать даже для администратора; перед чтением сводки проверяются права. Администратор может создать проект для выбранного существующего пользователя.
- `Receipt` получил собственный `UserId` (C4) — прямой доступ к чеку/составу больше не зависит от джойна с Accrual.

### 11.3 Производительность чтения < 1 c (M1, H3)
- Индексы: `(UserId, Date DESC)` для ленты начислений; индексы по столбцам фильтров (`CategoryId`, `Type`, `Amount`).
- Для проектов: `(UserId, IsArchived)`; для начислений сохранены оба индекса `(ProjectId, Date)` и `(UserId, ProjectId, Date)` для запросов администратора и владельца.
- Чтение — **проекция в DTO через `.Select()`** прямо в SQL, без загрузки графов и без N+1 на тегах/категориях.
- Дашборд: агрегаты считаются в БД (`GROUP BY`), кэшируются в FusionCache (TTL 5 мин). Например, ключ сводки имеет формат `dashboard:summary:{year}-{month}:{callerId}:{role}:{filter}`, где фильтр — `all`, `without-project` или `project:{projectId}`. Для конкретного проекта тег инвалидации соответствует владельцу проекта, в том числе при запросе администратора. Администраторские выборки без `projectId` (включая `withoutProject`) обходят кеш, поскольку они могут охватывать данные нескольких владельцев. После фиксации переноса, открепления, удаления проекта или изменения начисления инвалидируются сводки владельца, включая оба проекта при переносе. Защита от cache stampede — встроенная в FusionCache.

### 11.4 Очередь подгрузки чеков (C1, H1, H4, M2, M3)
См. §4 «Интеграция с ПроверкаЧека». Кратко: глобальная FIFO-очередь `receipts`, 1 воркер (последовательно), round-robin между юзерами, per-user дневной cap, Redis-счётчик 15/день с **fail-closed**, идемпотентная джоба, DLQ + статус `RetryLimit`, статус для юзера через `GET /accruals/{id}/receipt-status`.

### 11.5 Health checks и reverse proxy (H5)
- `/health/live` (liveness) и `/health/ready` (readiness) с пробами **Postgres, Redis, RabbitMQ** (и MinIO).
- Пробы используются Docker Compose / оркестратором для рестарта и трафика.
- В production перед приложением — **nginx** (reverse proxy): TLS-терминация, приём `https`, единственный публичный сервис. Внутренние панели (Studio, RabbitMQ, MinIO console) наружу не выставляются.

### 11.6 Rate limiting и регистрация (M6, C1)
- Глобальный ASP.NET Core Rate Limiting на API; усиленные лимиты на `POST /scan-qr` (защита общей квоты провайдера от монополизации) и на login (брутфорс / credential stuffing).
- **Публичный signup закрыт** — юзеров регистрирует админ через GoTrue Admin API. Email-подтверждение и капча не включаются (по решению заказчика).

### 11.7 Метрики и наблюдаемость (M8)
- OpenTelemetry → Prometheus `/metrics`. Ключевые метрики: длина очереди чеков, остаток дневной квоты провайдера, p99 ленты/дашборда, доля ошибок провайдера, время выполнения async-задач.
- Алерты на серию ошибок провайдера и на приближение к исчерпанию квоты. Логи — Serilog.

### 11.8 Объектное хранилище и async-задачи (C3)
- MinIO (S3-совместимое, `pgsty/minio`), бакет `finance-files`. **Бакет приватный** — наружу не публикуется.
- Импорт/экспорт — только асинхронно: `POST /import` и `POST /export` ставят Hangfire-задачу, возвращают `jobId` (202). Статус — `GET /jobs/{id}`. Состояние — сущность `BackgroundTask`.
- **Скачивание — только через ручку сервиса**, без presigned URL: `GET /jobs/{id}/result` стримит файл из MinIO через backend (`FileStreamResult`, без буферизации в память; ставит `Content-Disposition` / `Content-Type`). Поток всегда проходит через авторизацию приложения.
- **Стабильный object key (повторы без «сирот»):** `ResultObjectKey` генерируется один раз при создании задачи и неизменен — повторный/возобновлённый прогон джобы заливает в тот же ключ (перезапись), а не плодит новый объект. Ключ остаётся **криптослучайным** (не выводится из перебираемого `id`), поэтому слой неугадываемости файла сохраняется.
- **Ограниченные повторы + стандартизированная ошибка:** транзиентный сбой экспорта считается попыткой (`Attempts`), задача перепланируется (back-off) до `MaxAttempts`, затем — терминальный `Failed`. Сырой текст исключения **никогда** не отдаётся клиенту: он логируется, а в `Error` кладётся обобщённое сообщение.
- **TODO (масштаб):** сейчас CSV формируется целиком в памяти (`byte[]`) и затем заливается в MinIO. Для больших выгрузок в будущем — стримить генерацию по частям (пишем в MinIO потоково / multipart-upload, не материализуя весь файл). Скачивание уже потоковое.
- **Авторизация и владение:** доступ только владельцу задачи — `BackgroundTask.UserId` через global query filter (admin — без ограничений). Даже при угадывании `id` чужой файл не отдаётся.
- **Неугадываемость файла (с учётом GUID v7):** PK всех сущностей — GUID v7 (§11.11), он **упорядочен по времени и потому перебираем** ⇒ `id` в URL не считается секретом. Защита от перебора обеспечивается тремя слоями: (1) проверка владельца (`BackgroundTask.UserId` через global query filter), (2) rate-limit на ручке, (3) **криптослучайный `ResultObjectKey`** (256 бит, base64url, `RandomNumberGenerator`) — opaque-ключ объекта в MinIO, не выводится из UserId/времени/последовательности и клиенту не раскрывается.
- **Rate-limit на `GET /jobs/{id}/result`** — отдельная политика (защита от массового скачивания / перебора). ⚠️ *Допущение: обрезанную фразу «rate-limit на э…» трактую как лимит на ручку скачивания; уточните, если имелся в виду другой эндпоинт.*

### 11.9 Резервное копирование (M4)
- Postgres: `pg_dump` по расписанию + Supabase PITR.
- MinIO: бэкап бакетов. Восстановление проверяется периодически.

### 11.10 На будущее: управление секретами (M7) ⚠️
- Сейчас секреты (`SUPABASE_JWT_SECRET`, токен ProverkaCheka, пароли БД/MinIO) хранятся в env / docker-compose `.env`. **Это сознательно отложено.**
- При выходе в прод — перенести в секрет-менеджер (Docker/Swarm secrets, HashiCorp Vault или аналог); токен провайдера держать строго server-side. Зафиксировано как технический долг.

### 11.11 Идентификаторы — GUID v7
- Все первичные ключи — **GUID v7** (`Guid.CreateVersion7()`, .NET 9+), генерация на стороне приложения. v7 упорядочен по времени → последовательные значения дают **локальность в B-tree индексе** (меньше расщеплений страниц, лучше кэш), в отличие от случайного v4.
- **Следствие для безопасности:** v7 содержит временну́ю метку и **перебираем** — `id` в URL не является секретом. Защита ресурсов (например, `GET /jobs/{id}/result`) строится на проверке владельца (global query filter) + rate-limit; неугадываемость файла обеспечивает отдельный криптослучайный `ResultObjectKey` (256 бит), а не сам id (см. §11.8).
