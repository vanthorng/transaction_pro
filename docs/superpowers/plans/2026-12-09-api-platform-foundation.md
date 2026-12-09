# API Platform Foundation Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Replace the single `admin` API key model with tenant-scoped accounts, company access, and a 30-day unlimited-record trial while preserving invoice imports.

**Architecture:** Evolve the existing four-project .NET monolith. Add organization and identity records to PostgreSQL, derive tenant context from authenticated credentials, and require both tenant ownership and company grant for every existing import and connection operation.

**Tech Stack:** .NET 10, ASP.NET Core, EF Core/PostgreSQL, Intuit SDK, Scalar/OpenAPI, Docker Compose.

**Spec:** `docs/superpowers/specs/2026-12-09-qbo-saas-platform-design.md`

## Global Constraints

- API only; no web portal, billing, subscription, plan, seat limit, company limit, or record quota.
- Trial is exactly 30 days from organization creation in UTC; status/history remain readable after expiry.
- Preserve existing job IDs, encrypted QBO tokens, and `NeedsReview` states.
- Never infer tenant identity from an unverified client-supplied organization ID.
- Keep Docker Compose for local development.

## Review Focus

- A user in two organizations must not read the other organization's jobs merely by changing an ID.
- A member without a company grant must not preview, submit, retry, or download results for that company.
- A request one instant after trial expiry must reject new work while allowing job status.
- An OAuth callback with an expired or reused state must not attach a realm to another organization.
- A legacy realm must remain inaccessible until the bootstrap organization is claimed.

---

### Task 1: Tenant schema and migration

**Files:** Modify `src/TransactionPro.Infrastructure/ImportDbContext.cs`; create EF migration; test `tests/TransactionPro.IntegrationTests/PersistenceTests.cs`.

**Interfaces:** `Organization(Guid Id, Name, TrialStartedAt, TrialEndsAt)`, `AppUser`, `Membership`, `CompanyGrant`; add `OrganizationId` to connection, OAuth state, mapping, job, and audit. Preserve legacy data in an unclaimed bootstrap organization.

- [ ] Write migration tests for existing data preservation, trial dates, and tenant FK constraints.
- [ ] Run the tests and confirm failure.
- [ ] Add schema and migration with additive columns/backfill.
- [ ] Run migration tests and confirm pass.
- [ ] Commit.

### Task 2: API identity and organization membership

**Files:** Create `src/TransactionPro.Api/AuthRoutes.cs`, `OrganizationRoutes.cs`, `TenantContext.cs`; modify `Program.cs`, `ApiDocumentation.cs`; tests in `tests/TransactionPro.IntegrationTests`.

**Interfaces:** Register/login return a user-bound access token; active tenant is selected only from the authenticated user's memberships; Owner/Admin/Member permissions; `/api/organizations`, `/api/organizations/{id}/members`, `/api/trial`.

- [ ] Write tests for registration, login, wrong tenant, trial boundary, and role rules.
- [ ] Run to confirm failure.
- [ ] Implement authentication and scoped endpoints; document bearer auth in OpenAPI.
- [ ] Run tests and confirm pass.
- [ ] Commit.

### Task 3: QBO company authorization

**Files:** Modify `QboGateway.cs`, `EfImportStore.cs`, `ApiRoutes.cs`; add company routes and tests.

**Interfaces:** OAuth state binds user + organization; each realm belongs to one organization; company grants gate member access; connection list, disconnect, and grant endpoints are tenant scoped.

- [ ] Write tests for cross-tenant state/realm collision, company grants, and disconnect.
- [ ] Run to confirm failure.
- [ ] Implement tenant-aware OAuth and company routes.
- [ ] Run tests and confirm pass.
- [ ] Commit.

### Task 4: Migrate invoice workflow to user context

**Files:** Modify `ApiRoutes.cs`, `EfImportStore.cs`, application ports as needed; update existing API/integration tests.

**Interfaces:** Preview/submit/retry/status/mappings use authenticated user and selected organization, never hard-coded `admin`; new writes blocked after trial expiry, reads allowed. `NeedsReview` behavior unchanged.

- [ ] Write tests for tenant isolation, missing grant, expiry, and legacy import status.
- [ ] Run to confirm failure.
- [ ] Implement tenant-aware workflow and OpenAPI examples.
- [ ] Run invoice and integration suites; confirm pass.
- [ ] Commit.

### Task 5: Local developer experience

**Files:** Modify `compose.yaml`, `.env.example`, `README.md`, and focused startup tests.

**Interfaces:** Local Compose boots API/PostgreSQL and Scalar; docs show register/login, choose organization, connect sandbox, preview/submit, and trial status. No Stripe settings.

- [ ] Write startup checks for missing secrets and OpenAPI bearer scheme.
- [ ] Run to confirm failure.
- [ ] Update Compose and docs.
- [ ] Run tests, `docker compose config`, and image build.
- [ ] Commit.

## Follow-on plans

After this foundation is verified, create separate plans for export/history/artifacts, recurring export schedules, and additional entity imports plus guarded deletion. Each must remain API-only and preserve the tenant/trial rules above.
