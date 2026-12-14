# Clean Architecture and local Docker design

## Intent

Make the invoice importer easier to extend to other transaction types while giving contributors a repeatable local environment. Keep the existing invoice behavior, HTTP contract, PostgreSQL data, and QBO safety rules. Docker is for local development, not a production deployment design.

## Goals and boundaries

- Run the API, its existing background worker, and PostgreSQL with one `docker compose up --build` command after local secrets are supplied.
- Make dependency direction clear: Domain has no framework or external SDK dependencies; Application depends on Domain and declares only necessary external ports; Infrastructure implements those ports; API composes and hosts the app.
- Preserve existing migrations and database contents, API paths and response shapes, idempotent submit, atomic claim/retry, `NeedsReview` handling, conservative worker pacing, and regional invoice validation.
- Keep local QBO OAuth reachable from the host browser using a documented localhost callback and a stable host port.
- Keep tests runnable on the host with Docker available for Testcontainers.

Non-goals: a separate worker service, distributed scheduler, production Compose, Kubernetes, new import types, expanded invoice field mapping, user authentication redesign, or changing QBO semantics. Do not make migrations recreate the database or silently replay uncertain QBO writes. An architecture change that requires changing a public route or database schema is a failure for this phase.

## Approaches considered

| Approach | Benefit | Cost | Decision |
| --- | --- | --- | --- |
| Add Compose to current projects | Fastest local boot | Core keeps file parsing and Infrastructure keeps import workflow | Declined for the long-term structure requested |
| Focused four-project refactor plus Compose | Clear dependencies without new runtime services | Moves code and tests across projects | **Chosen** by the user after recommendation |
| Separate API, worker, and database services with full platform redesign | Independent scaling | Extra process, coordination, and deployment complexity for local use | Declined |

## Proposed project structure

```text
src/
  TransactionPro.Domain/          invoice models, grouping and invoice rules
  TransactionPro.Application/     preview, submit, retry, run-one use cases and ports
  TransactionPro.Infrastructure/  EF Core/PostgreSQL, XLSX/CSV, Intuit SDK, OAuth, crypto
  TransactionPro.Api/             HTTP endpoints, auth, DI, migration startup, hosted worker
tests/
  TransactionPro.UnitTests/
  TransactionPro.IntegrationTests/
Dockerfile
compose.yaml
.dockerignore
.env.example
```

Dependencies: `Application -> Domain`, `Infrastructure -> Application + Domain`, `Api -> Application + Infrastructure` (the Infrastructure reference is confined to composition and migration startup). Domain has no project references. Tests may reference any layer needed for their subject. The existing `TransactionPro.Core` project is retired once its types are moved, with namespaces updated throughout the solution.

Domain owns `InvoiceCandidate`, `InvoiceLine`, `InvoiceIssue`, `Region`, and deterministic invoice normalization and validation. Application owns import job operations, preview orchestration, commands/results, and interfaces for QBO access, tabular input, and atomic persistence. Its persistence port should describe workflow operations such as claim pending attempt, submit selected invoices, record outcome, and claim retry, rather than a generic repository. Infrastructure owns the EF implementation and existing migrations, ClosedXML/CSV reader, token encryption, OAuth transport, and Intuit invoice adapter. API owns route binding/HTTP errors, operator key boundary, DI, startup migration, and a thin `BackgroundService` that calls the application run-one use case.

OAuth and token storage currently span Infrastructure and API routes. Keep OAuth HTTP mechanics and encrypted token persistence in Infrastructure, with an Application-facing connection operation where needed; the API still handles callback parameters and responses. Keep API response DTOs at the edge. Move code in small behavior-preserving steps and use existing tests to confirm each boundary. The builder may choose exact class and folder names, and may leave a narrowly scoped Infrastructure registration extension method to keep `Program.cs` short.

## Local Docker behavior

Use a root-context multistage Dockerfile: .NET 10 SDK build/publish stage and ASP.NET Core 10 runtime stage, copying only published output into the runtime image. Run the app as a non-root user and listen on container port 8080, mapped to host `localhost:5000` for the current callback convention. No source bind mount is needed; `docker compose up --build` rebuilds changes. `.dockerignore` excludes `.git`, `.vs`, `.dotnet`, build output, `.env`, and local sample data.

Compose has two services: `db` on PostgreSQL 16 with a named data volume and `pg_isready` health check, and `api` built from the Dockerfile, depending on a healthy database. The API receives the internal DB host `db`, operator API key, QBO sandbox credentials, `Qbo__RedirectUri=http://localhost:5000/oauth/callback`, sandbox flag, and stable 32-byte base64 token encryption key through environment variables. `.env.example` names every required local value but contains no working secrets; `.env` remains ignored. Compose must fail clearly when required secrets are absent. PostgreSQL need not expose a host port by default; document an optional override for host database tools only if needed. Existing EF migrations run on API startup after database readiness; the named volume preserves local jobs and encrypted tokens across restarts.

Keep `/health` for liveness and add a database-backed readiness probe if needed for reliable Compose verification. Verification must include `docker compose config`, image build, `docker compose up`, healthy API response, successful migrations into an empty named database, and clean shutdown without deleting the volume. No live QBO calls are required for the local container smoke test. Document how to set a real Intuit sandbox redirect URI, how to start/stop the stack, and why rotating the encryption key makes stored tokens unreadable.

## Verification and risks

Run the existing 19 unit and 12 integration tests after the refactor, plus focused checks that dependency references point inward and the container starts with PostgreSQL. A smoke test should call the health endpoint from the host; integration tests still use Testcontainers. The QBO SDK's Linux runtime behavior remains a live sandbox test gate because credentials are unavailable. Preserve all current duplicate prevention and uncertain-write tests while moving code. If a move reveals a behavior change, fix it before treating the refactor as complete.

## Builder decisions left open

The builder may select exact namespaces, folders, interface names, Compose project name, and a simple local readiness implementation. Keep package versions aligned with the existing lockstep .NET 10 setup and avoid introducing a message broker, mediator framework, or generic repository solely for architecture style.
