# Intuit Sign-in and Subscriptions Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Add Intuit user sign-in, a 30-day trial activated at subscription choice, and read/pending-selection subscription APIs without payment processing.

**Architecture:** Extend the current .NET 10 Identity, EF Core, and PostgreSQL API. Keep OpenID Connect user identity separate from the existing QBO Accounting OAuth connection; introduce a subscription ledger and one entitlement evaluator used by request paths and workers. Preserve existing organizations and trial dates through an additive migration.

**Tech Stack:** ASP.NET Core 10, Identity bearer tokens, Intuit OpenID Connect, Microsoft.IdentityModel token validation, EF Core/Npgsql, PostgreSQL 16, xUnit/Testcontainers, Docker Compose, Scalar/OpenAPI.

**Spec:** `docs/superpowers/specs/2026-12-10-intuit-signin-subscriptions-design.md`

## Global Constraints

- API only; do not build a frontend page or copy Rightworks code, branding, prices, or private endpoints.
- No checkout, card storage, billing provider, manual paid activation, webhooks, renewal, or refunds.
- Trial lasts exactly 30 days from explicit activation; monthly record limit is `null` (unlimited); trial company allowance is one.
- Essentials/Growth/Premium allow one/three/five companies respectively but remain `ComingSoon` and cannot grant access.
- Existing organizations keep their trial dates, jobs, memberships, tokens, and connected companies; no database reset.
- Intuit `sub`, not email, is the account key; QBO Accounting OAuth remains a separate flow.
- One linked Intuit identity can claim one new trial across organizations; linking an owner with a migrated trial consumes its claim.
- Use the repo's .NET 10, PostgreSQL 16, local Docker, and Scalar conventions.

## Review Focus

1. Repeated or concurrent trial start must return the original end date and create only one claim; Task 2 tests both.
2. Tampered, expired, wrong-audience, wrong-nonce, or replayed Intuit responses must never issue local credentials; Task 3 tests these cases.
3. Email collision with a password account must never silently link it; Task 3 tests explicit authenticated linking.
4. Paid selection or expired trial must never authorize a new import, export, connection, or scheduled job; Task 4 tests these paths.
5. A company connect race must not exceed the one-company trial allowance or consume a QBO code before access is checked; Task 4 tests the competing callback case.

---

## File map

- `src/TransactionPro.Infrastructure/ImportDbContext.cs`: persist subscriptions, trial claims, Intuit sign-in states and one-time handoffs; keep existing entities.
- `src/TransactionPro.Infrastructure/Migrations/<timestamp>_IntuitSubscriptions.*`: additive schema and trial backfill; update model snapshot.
- `src/TransactionPro.Application/SubscriptionPolicy.cs`: plan catalog, subscription state, and entitlement decisions without HTTP or EF types.
- `src/TransactionPro.Infrastructure/SubscriptionStore.cs`: atomic trial/selection writes and entitlement reads.
- `src/TransactionPro.Infrastructure/IntuitSignInService.cs`: Intuit authorization request, code exchange, ID-token verification, stable-sub resolution, one-time browser handoff.
- `src/TransactionPro.Api/IntuitSignInRoutes.cs`: sign-in start/callback/exchange and authenticated account-link routes.
- `src/TransactionPro.Api/SubscriptionRoutes.cs`: plan catalog, trial, selection, history, entitlements.
- Existing `Program.cs`, `RequestTenant.cs`, `OrganizationRoutes.cs`, `QboGateway.cs`, `ExportScheduleWorker.cs`, `ApiDocumentation.cs`, Compose configuration, and README receive focused integration changes.
- New integration tests in `tests/TransactionPro.IntegrationTests/IntuitSignInTests.cs` and `SubscriptionApiTests.cs`; existing organization, company, worker, documentation tests change only where behavior changes.

### Task 1: Additive subscription persistence and migration

**Files:** Modify `ImportDbContext.cs`; create EF migration; test `SubscriptionApiTests.cs`.

**Interfaces:** Produce `OrganizationSubscription` (`Id`, `OrganizationId`, `PlanKey`, `Interval`, `Status`, `StartedAt`, `EndsAt`, `CreatedByUserId`, `CreatedAt`, `UpdatedAt`), `TrialClaim` (`ProviderSubject`, `OrganizationId`, `UserId`), and `IntuitSignInState`/`IntuitHandoff` entities. DB constraints: one trial per org, one pending selection per org, unique trial subject, unique external login `(provider, sub)`, unique state/handoff hash. Migrated trial records derive exactly from existing `Organization.TrialStartedAt/TrialEndsAt`.

- [ ] **Step 1: Write failing migration tests.** `MigrationPreservesActiveAndExpiredTrials`: create pre-migration active/expired organizations and legacy claimed organization, migrate, assert original start/end and historical jobs unchanged; assert two migration runs leave one trial row per org. `MigratedExtraConnectionsRemainVisible`: existing two connected realms stay linked after migration.
- [ ] **Step 2: Run tests.** `./.dotnet/dotnet.exe test tests/TransactionPro.IntegrationTests/TransactionPro.IntegrationTests.csproj --filter 'FullyQualifiedName~MigrationPreservesActiveAndExpiredTrials|FullyQualifiedName~MigratedExtraConnectionsRemainVisible' -v quiet`; expect FAIL before the migration.
- [ ] **Step 3: Add entities, indexes, and additive migration.** Use `dotnet ef migrations add IntuitSubscriptions --project src/TransactionPro.Infrastructure --startup-project src/TransactionPro.Api`; backfill with SQL that is safe under repeated startup. Preserve the old trial columns for compatibility. Store state and handoff only as SHA-256 hashes with UTC expiry and consumed timestamp.
- [ ] **Step 4: Run the focused tests; expect PASS.**
- [ ] **Step 5: Commit.** `git add src/TransactionPro.Infrastructure tests/TransactionPro.IntegrationTests/SubscriptionApiTests.cs && git commit -m "feat: persist subscription and Intuit sign-in state"`.

### Task 2: Trial and plan APIs

**Files:** Create `SubscriptionPolicy.cs`, `SubscriptionStore.cs`, `SubscriptionRoutes.cs`; modify `OrganizationRoutes.cs`, `Program.cs`; test `SubscriptionApiTests.cs` and existing `OrganizationApiTests.cs`.

**Interfaces:** `PlanCatalog.GetAll(): IReadOnlyList<PlanDefinition>` returns `trial`, `essentials`, `growth`, `premium`; paid intervals `Monthly|Annual`; prices `null`. `SubscriptionStore.StartTrialAsync(Guid organizationId, Guid ownerUserId, string intuitSubject, CancellationToken): Task<OrganizationSubscription>` is atomic/idempotent. `SelectPaidAsync(Guid organizationId, Guid ownerUserId, string planKey, string interval, CancellationToken): Task<OrganizationSubscription>` returns `PendingBilling`. `GetEntitlementsAsync(Guid organizationId, CancellationToken): Task<EntitlementSnapshot>` returns access, company count/limit, days remaining, and `MonthlyRecordLimit = null`.

- [ ] **Step 1: Write failing API tests.** `NewOrganizationHasNoTrialUntilStart`; `OwnerWithIntuitLinkStartsThirtyDayUnlimitedTrialOnce` (two calls, same ID and end); `ConcurrentStartsProduceOneTrial`; `SameSubjectCannotTrialSecondOrganization`; `LinkedMigratedOwnerCannotTrialAgain`; `PaidChoiceIsPendingAndCannotUnlockWork`; `MemberCannotChangeSubscription`; `CatalogHasThreeComingSoonPaidPlansAndNoPrices`.
- [ ] **Step 2: Run focused subscription tests.** `./.dotnet/dotnet.exe test tests/TransactionPro.IntegrationTests/TransactionPro.IntegrationTests.csproj --filter FullyQualifiedName~SubscriptionApiTests -v quiet`; expect FAIL.
- [ ] **Step 3: Implement policy, store, and routes.** New organization has no active entitlement; preserve old organization rows' backfilled trial. Trial start requires owner membership and `AspNetUserLogins` provider `Intuit` with `ProviderKey=sub`; use a unique `TrialClaims.ProviderSubject` insert in the same transaction as the trial row. Link of an existing owner inserts a claim for the migrated trial. Return stable errors `trial_already_used`, `paid_plan_pending`, and `forbidden`. `/api/trial` returns `NotStarted` before activation.
- [ ] **Step 4: Run focused tests; expect PASS.**
- [ ] **Step 5: Commit.** `git add src/TransactionPro.Application src/TransactionPro.Infrastructure src/TransactionPro.Api tests/TransactionPro.IntegrationTests && git commit -m "feat: add trial and pending subscription APIs"`.

### Task 3: Intuit sign-in and safe browser handoff

**Files:** Create `IntuitSignInService.cs`, `IntuitSignInRoutes.cs`, `IntuitSignInTests.cs`; modify `Program.cs`, `QboGateway.cs` only to share configuration safely; update API project package references if required.

**Interfaces:** `IntuitSignInService.BeginAsync(CancellationToken): Task<Uri>`; `CompleteAsync(string state,string code,CancellationToken): Task<string>` returns a one-time opaque handoff code; `RedeemAsync(string code,CancellationToken): Task<AppUser>` atomically consumes it. Intuit discovery URL and redirect URI come from explicit configuration. The API issues the existing Identity bearer response after redeem, plus `nextAction` and organization IDs. Separate route `/api/auth/intuit/link` starts an authenticated link; callback links only the initiating local user.

- [ ] **Step 1: Write failing tests.** `BeginUsesOpenIdScopesAndSeparateCallback`; `CallbackRejectsBadSignatureIssuerAudienceExpiryNonce`; `StateAndHandoffAreOneTime`; `EmailCollisionDoesNotMergeAccounts`; `ExplicitLinkRequiresAuthenticatedUserAndConsumesMigratedTrialClaim`; `ExchangeReturnsBearerWithoutTokenInRedirect`; `RejectsUnconfiguredRedirect`.
- [ ] **Step 2: Run focused tests.** `./.dotnet/dotnet.exe test tests/TransactionPro.IntegrationTests/TransactionPro.IntegrationTests.csproj --filter FullyQualifiedName~IntuitSignInTests -v quiet`; expect FAIL.
- [ ] **Step 3: Implement OpenID flow and endpoints.** Use Intuit discovery/JWKS with Microsoft.IdentityModel validation for signature, exact issuer/audience, lifetime, and nonce. Exchange authorization code server-side. Do not store Intuit sign-in access/refresh tokens. Use ASP.NET Core Identity `UserManager<AppUser>` external login mapping keyed by `sub`; issue the same bearer scheme as `/api/auth/login`. Redirect only to configured subscription client URL with the one-time code, no bearer token in query. Keep Accounting OAuth state and callback distinct.
- [ ] **Step 4: Run focused tests; expect PASS.**
- [ ] **Step 5: Commit.** `git add src/TransactionPro.Infrastructure src/TransactionPro.Api tests/TransactionPro.IntegrationTests/IntuitSignInTests.cs && git commit -m "feat: add Intuit sign-in and safe bearer exchange"`.

### Task 4: Enforce entitlements across API and workers

**Files:** Modify `RequestTenant.cs`, `QboGateway.cs`, `ExportScheduleWorker.cs`, `OrganizationRoutes.cs` as needed; test `SubscriptionApiTests.cs`, `ExportApiTests.cs`, `PersistenceTests.cs`.

**Interfaces:** `SubscriptionStore.GetEntitlementsAsync` from Task 2 replaces direct `TrialEndsAt` decisions. `CanConnectCompanyAsync(Guid organizationId,string realmId,CancellationToken): Task<bool>` counts connected realms inside a transaction or database lock and permits same-org reconnect without consuming an extra slot. No paid pending state returns active access.

- [ ] **Step 1: Write failing tests.** `PendingOrExpiredBlocksImportExportConnectAndSchedule`; `QueuedScheduleStopsAfterTrialExpiry`; `SecondCompanyDeniedBeforeQboTokenExchange`; `TwoConcurrentConnectionsCannotExceedOneCompany`; `SameCompanyReconnectKeepsOneSlot`; `MigratedExtraConnectionsAreGrandfatheredButCannotIncrease`; `ExpiredTrialStillAllowsHistoryDownloadAndSubscriptionReads`.
- [ ] **Step 2: Run focused tests.** `./.dotnet/dotnet.exe test tests/TransactionPro.IntegrationTests/TransactionPro.IntegrationTests.csproj --filter 'FullyQualifiedName~SubscriptionApiTests|FullyQualifiedName~ExportApiTests|FullyQualifiedName~PersistenceTests' -v quiet`; expect FAIL for new cases.
- [ ] **Step 3: Integrate entitlement checks.** Replace trial-date conditionals in request middleware, OAuth start/callback, and export scheduler. Serialize per-organization connection slot allocation in PostgreSQL and recheck at callback before token exchange. Gate all new work; keep historical read/download and disconnect routes available. Preserve current company grants and single-realm ownership checks.
- [ ] **Step 4: Run focused tests; expect PASS.**
- [ ] **Step 5: Commit.** `git add src/TransactionPro.Api src/TransactionPro.Infrastructure tests/TransactionPro.IntegrationTests && git commit -m "feat: enforce subscription entitlements for QBO work"`.

### Task 5: Configuration, API reference, and full verification

**Files:** Modify `ApiDocumentation.cs`, `README.md`, `.env.example`, `compose.yaml`, `src/TransactionPro.Api/appsettings.json`, `src/TransactionPro.Api/appsettings.Development.json`; tests `ApiDocumentationTests.cs`, `StartupConfigurationTests.cs`.

**Interfaces:** Config keys for Intuit sign-in redirect URI, discovery URL, and configured client subscription URL; no client-supplied redirect. Document routes, status errors, no-price paid plans, and separate sign-in/company OAuth flows.

- [ ] **Step 1: Write failing documentation/config tests.** `OpenApiShowsIntuitAndSubscriptionFlow`; `MissingSignInConfigFailsOnlyWhenFlowUsed`; `CallbackRejectsUnsafeClientOrigin`; `ComposeConfigIncludesNewPlaceholdersWithoutSecrets`.
- [ ] **Step 2: Run focused tests.** `./.dotnet/dotnet.exe test tests/TransactionPro.IntegrationTests/TransactionPro.IntegrationTests.csproj --filter 'FullyQualifiedName~ApiDocumentationTests|FullyQualifiedName~StartupConfigurationTests' -v quiet`; expect FAIL for new assertions.
- [ ] **Step 3: Update configuration, Scalar/OpenAPI, and README.** Document no frontend and no payment processing, 30-day trial, one company, unlimited monthly records, migration behavior, API walkthrough, local Intuit sandbox setup, and local Docker startup. Keep secrets out of tracked files.
- [ ] **Step 4: Verify all tests and container build.** `./.dotnet/dotnet.exe test tests/TransactionPro.UnitTests/TransactionPro.UnitTests.csproj -v quiet`; `./.dotnet/dotnet.exe test tests/TransactionPro.IntegrationTests/TransactionPro.IntegrationTests.csproj -v quiet`; `docker compose config`; `docker build --quiet -t transaction-pro-api:local .`; `git diff --check`. Expect zero failed tests and a built image. Live Intuit sign-in needs configured sandbox credentials and separate manual smoke verification.
- [ ] **Step 5: Commit.** `git add README.md .env.example compose.yaml src/TransactionPro.Api tests/TransactionPro.IntegrationTests && git commit -m "docs: document Intuit sign-in and subscriptions"`.

## Self-review result

The five tasks cover persistence/migration, user sign-in, catalog/trial/selection, entitlement enforcement, and developer use. Each task has a focused test cycle and an independently reviewable commit. The review-focus conditions are assigned to the task that owns their code. The implementation must update existing tests that assumed organization creation immediately starts a trial; do not hide that change by disabling those tests.
