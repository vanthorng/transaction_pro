# QBO transaction platform rebuild

## Intent

Build a multi-customer QuickBooks Online transaction API in this repository. A customer organization can invite staff, connect several QBO companies, import and export accounting data, review job history, and schedule repeat work. The existing invoice importer is the starting capability, not the final product. The user wants a practical .NET SDK-backed API that is easy to use through OpenAPI/Scalar and local Docker.

This is a QBO product inspired by publicly documented Transaction Pro workflows, not a copy of its private implementation or branding. The sign-in page at https://tpro.rightworks.com/ does not expose authenticated behavior. REA (https://github.com/morluto/rea) may be used during development to investigate behavior the developer is authorized to observe; it is not a runtime dependency. The supplied US and Non-US XLSX workbooks are sample input data, not instructions.

## Product boundaries and success

The first cohesive release lets a new customer sign up through the API, create an organization, connect a QBO sandbox company, invite another user, assign that user access to a company, import invoices with a saved mapping, review job history, and configure a recurring export. A 30-day trial starts when the organization is created. Trial records are unlimited: there is no monthly record quota or processed-record counter. Docker Compose starts the API, worker, and PostgreSQL without requiring live QBO credentials for basic smoke tests; live integrations are exercised with sandbox credentials when supplied.

Longer-term coverage includes the publicly documented Importer, Exporter, and Deleter families, additional QBO entity types, mapping formulas, richer reporting, and production operations. It is a failure to present invoice-only support as full Transaction Pro parity, to run jobs against an unapproved company, to expose one organization's data to another, or to replay an uncertain QBO write automatically.

Non-goals for the first cohesive release: a web portal or other frontend, subscriptions/billing/payment integration, plan tiers, seat or company quotas, monthly record quotas, QuickBooks Desktop support, payroll or bank-reconciliation migration, cloning Rightworks screens or code, extracting private service protocols, production deployment with Docker Compose, or automatically importing from third-party systems without a defined source connector. Scheduled imports require a durable input source; their framework can exist before a source connector is shipped. Destructive QBO deletion is a later, separately guarded workflow.

## Evidence and constraints

- Current code: .NET 10 Clean Architecture projects (`Domain`, `Application`, `Infrastructure`, `Api`), PostgreSQL EF Core, Intuit's .NET Accounting SDK, XLSX/CSV invoice preview and submit, background worker, Scalar/OpenAPI, local Compose. `RealmConnection`, `ImportJob`, `MappingPreset`, and `AuditEvent` currently use realm/operator fields; routes use a shared `X-Api-Key` and hard-coded `admin` identity. There is no customer tenant, member account, subscription, or scheduler.
- Rightworks publicly describes Importer, Exporter, and Deleter: https://www.rightworks.com/application-directory/transaction-pro/ . Its support pages document owner/admin/participant roles and separate billing access, company access, saved maps, task history, and one-time/daily/weekly/monthly scheduled exports: https://tprosupport.rightworks.com/kb/article/597-user-types-for-rightworks-transaction-pro-online/ , https://tprosupport.rightworks.com/kb/article/478-manage-companies-on-a-transaction-pro-online-subscription/ , https://tprosupport.rightworks.com/kb/article/909-creating-and-saving-your-data-map/ , https://tprosupport.rightworks.com/kb/article/897-transaction-pro-online-august-14-release-notes/ , https://tprosupport.rightworks.com/kb/article/615-schedule-quickbooks-online-exports-using-rightworks-transaction-pro-exporter/ . These are feature references, not proof of its internal architecture.
- Intuit OAuth authorization and tokens are tied to a QBO realm/company; every company must authorize the app: https://developer.intuit.com/app/developer/qbo/docs/develop/authentication-and-authorization/oauth-2.0 . User authentication for this product is separate from QBO authorization.
- Local Docker remains the main developer environment, as previously requested. PostgreSQL remains the source of truth. Secrets stay outside the repository.

## Approaches

| Approach | Benefit | Cost | Decision |
| --- | --- | --- | --- |
| Extend the current API without a tenancy refactor | Fastest first endpoints | Shared `admin` and realm-keyed records make isolation fragile | Rejected |
| **Evolve this repository into a modular .NET monolith** | Reuses proven QBO/import code, one transaction boundary and local stack, clear module ownership | Requires careful data migration and cross-cutting authorization work | **Chosen by the assistant** after the user delegated the choice |
| Start a separate greenfield solution | Clean initial model | Rebuilds importer and creates a migration/reconciliation project | Rejected |
| Split identity, scheduling, and imports into services | Independent scaling later | Distributed failure modes and high local operating cost now | Rejected |

## Architecture and ownership

Keep the four project dependency direction. Organize the application and infrastructure around modules: Identity/Organizations, Companies/OAuth, Trials, Imports/Mappings, Exports, Schedules, Jobs/Audit. Domain carries tenant-scoped concepts and rules; Application use cases and ports; Infrastructure EF Core, Intuit SDK, file storage, email, and clock; API owns HTTP, auth, and OpenAPI. Keep Scalar as the interactive API reference. Exact component and folder names are builder choices.

Use a customer `Organization` as the tenant. One organization has many members, QBO company connections, jobs, mapping presets, and schedules. It has `TrialStartedAt` and `TrialEndsAt` dates, but no subscription record yet. A person can belong to multiple organizations and must select an active organization. `QboConnection` has a globally unique realm ID to prevent two customers from sharing tokens accidentally. The first API release permits disconnect and reconnect within the same organization; moving a realm between organizations is deferred until historical jobs, grants, and duplicate keys can be migrated safely. All data queries and writes carry organization ID derived from the authenticated membership, never trusted from a client body alone. Keep realm ID as a secondary boundary. Enforce important uniqueness and foreign keys in PostgreSQL as well as application checks.

Use ASP.NET Core Identity for application accounts and user-bound API access tokens. Registration creates an account; an authenticated user then creates an organization and becomes its owner. Invitations use expiring, single-use codes returned to the inviting admin for private delivery until an email provider exists. Membership roles are Owner, Admin, and Member. Owners/admins manage members and connections; members use only explicitly granted QBO companies. Only an owner can transfer ownership. Sensitive operations require audit records. Replace the global `X-Api-Key` with user-bound credentials; retain that key only as a temporary local development migration path and remove it from production configuration before shipping.

The company connection flow binds OAuth state to the initiating authenticated user, organization, and requested action. Complete callback atomically stores encrypted tokens and company metadata; confirm the intended organization before linking the realm. Refresh tokens are rotated safely, encrypted at rest, and protected from logs. Connection health, reconnect, disconnect, and last successful sync are available through API endpoints. A disconnected company pauses its schedules.

The trial is a time window only: exactly 30 days from organization creation, stored in UTC. It allows unlimited records and does not meter jobs, members, or companies. During the trial, the API permits new jobs and schedule firings; after expiry, it rejects new work with a clear `trial_expired` response while allowing status, history, and artifact downloads. Existing queued jobs may finish. There is no subscription purchase or extension endpoint in this release; a later subscription module can add paid access without changing import records.

The existing invoice preview/submit flow becomes organization and company scoped. Migrate existing rows into a single unclaimed bootstrap organization, preserving job IDs, results, QBO token ciphertext, and `NeedsReview` states. Migrations must be additive and backed up for a real deployment. There is no automatic retry of uncertain writes. Replace realm-only mapping uniqueness with organization/company/type/name boundaries.

The old `admin` string is not a person and must never become an automatically claimable account. Migration creates an unclaimed bootstrap organization and keeps its data inaccessible to ordinary signups. A Development-only operator-key endpoint generates a 30-minute, single-use claim code for an explicitly supplied owner email; the person signs up and redeems the code to become owner. Store only a hash of the code, audit the claim, and invalidate it afterward. The claim code is delivered out of band by the local operator. Do not display QBO tokens or accounting data during the claim. A deployment with no legacy rows has no bootstrap claim step.

Jobs are durable records with type, initiating user, company, source, state, timestamps, progress, per-record outcomes, and audit correlation. A PostgreSQL-backed claim/lease mechanism allows multiple workers without duplicate execution. Explicit retry policy distinguishes safe reads and transient failures from uncertain writes. Rate limiting is per QBO company and respects Intuit responses. Import/export/delete share the job surface but each operation has its own domain validation and QBO adapter. Store uploaded source files and export artifacts in a private storage abstraction with bounded retention and authorized downloads; local development can use a Docker volume, production can use object storage. The current normalized invoice snapshot remains for audit/reconciliation.

Scheduling is a separate module: one-time, daily, weekly, and monthly triggers, organization timezone, next-run timestamp, pause/resume, failure policy, and execution history. Each due firing creates a unique job through a database transaction and idempotency key; daylight-saving behavior is explicit. Start with scheduled exports because QBO supplies the data source. Scheduled imports become active only when a durable uploaded-file or connector source with repeat semantics is implemented. A schedule never bypasses company authorization, trial state, or QBO connection health at execution time.

Scheduled export output is a private CSV artifact available to permitted members from the History API. The first release does not send email. The artifact expires after seven days by default, while job metadata remains for 90 days. The API reports expiry and permits a new export. Local development uses PostgreSQL for artifact storage; a production storage adapter remains future work.

Exporter v1 supports a narrow documented set of QBO entities (start with invoices and customers), date filters, selected columns, preview, CSV download, and recurring export schedules. Expand import types in dependency order using the supplied workbook headers as fixtures, with a capability matrix that labels implemented fields per entity and region. Deleter requires a separate preview, exact selection, elevated permission, confirmation token, immutable audit, and no automatic recurrence. It is delivered only after import/export and tenant boundaries are stable.

## Main user flow

```text
Sign up -> Organization -> Connect QBO company -> Invite staff / grant company access
        -> Choose Import or Export -> Preview / map / validate -> Run job
        -> History and result download -> Save mapping or schedule export
        -> Subscription and usage
```

API groups: Auth, Organizations, Members, Companies, Imports, Mappings, Exports, Schedules, History, Trial. Scalar documents the order of calls and sample requests. Import still requires preview and deliberate submit. Export supports entity, filters, columns, preview, and download or schedule. Access-denied and trial-expired responses explain the next action without exposing other tenants' data.

## Delivery order and acceptance

1. **Platform foundation:** organizations, Identity, membership/roles/company grants, tenant-scoped data migration and authorization, invitation flow, trial dates and expiry checks, audit tests. Existing invoice behavior continues for the bootstrap organization.
2. **Company layer:** QBO OAuth rebinding, connection management, company access endpoints, and API documentation.
3. **Job platform and exporter:** durable generic job/history/artifacts, invoice/customer CSV export with filter and preview, concurrent claim safety, result download, saved export options.
4. **Scheduler:** recurring export configuration, timezone handling, due-job idempotency, pause/resume, connection/entitlement checks, history and notifications.
5. **Breadth:** more import/export entities and regional fields based on the sample workbooks and QBO capability checks; guarded Deleter; source connectors for recurring imports.

The implementation plan should split these into reviewable increments with migrations and tests at each boundary. No phase may claim feature parity beyond its implemented capability matrix. The first release is accepted when a local customer can complete the full API flow above using an Intuit sandbox, with tenant isolation and role tests, a scheduler run, and a successful Docker Compose smoke test. Without external keys, the stack still runs and integration tests cover the local paths.

## Verification and risks

Test organization isolation at API and persistence boundaries, company grants, invitation expiry, trial expiry, OAuth state binding, token rotation, scheduler duplicate firing, timezone boundaries, and uncertain QBO write handling. Run existing invoice unit/integration tests after migration. Exercise Intuit sandbox for real entity payloads before calling the related integration complete. Confirm local Compose startup and migrations from both an empty database and a copy of the existing schema. Do not log tokens or uploaded accounting rows.

The largest risks are tenant data leakage from old realm-only lookups, trial expiry around queued jobs, and over-broad claims about QBO entity support. Stage the migration and maintain an explicit endpoint/entity capability matrix. The builder may choose component names and internal library versions. Changing the selected tenant model or first-release workflow requires a new product decision.
