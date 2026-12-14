# Intuit sign-in and subscription API design

> The [Intuit-only cutover](intuit-only-cutover.md) supersedes the password, account linking, and legacy operator access described in this design.

## Intent

Give an API client the flow shown in the supplied Transaction Pro screenshots: a person signs in with Intuit, reaches a subscription choice, can start a free trial, and can see active and expired subscriptions. This is this product's own workflow and data model, not a copy of Rightworks code, branding, prices, or private endpoints. Keep the existing .NET 10 API, QBO SDK integration, PostgreSQL, Scalar reference, and local Docker setup.

The user chose **no payment processing yet** and delegated the remaining approach choice. The selected approach records paid-plan selections as pending interest; it never grants paid access without a future billing integration. Preserve the previously requested 30-day trial and unlimited monthly records.

## Goals and boundaries

- API only. A future client page can render plan cards and active/expired lists from API responses. The API can redirect the browser to a configured client URL after Intuit sign-in; this repository does not build that page.
- Sign in with Intuit is an OpenID Connect identity flow. QBO Accounting OAuth remains a separate, explicitly initiated company connection flow.
- A newly created organization starts without an active trial. Its owner can activate one 30-day trial. Trial activation is explicit so the trial starts at the subscription-choice step. Existing organizations retain their original trial dates and access during migration.
- Trial permits one connected QBO company, unlimited users, and unlimited monthly records. A technical per-job export safety ceiling remains separate from a monthly quota. The catalog can show Essentials, Growth, and Premium with one, three, and five connected company allowances and monthly/annual billing interval choices. Paid offerings are marked `ComingSoon`; prices are absent until set by this product. Do not claim importer/exporter/deleter support beyond implemented entity types.
- An owner can record a paid plan selection as `PendingBilling`, change or withdraw that selection, and list it. This does not extend a trial or unlock work. No checkout, card storage, invoice generation, manual paid activation, webhooks, renewal, or subscription cancellation with refunds in this release.
- Owner/admin/member roles and explicit company grants continue to govern company work. Only an organization owner manages its subscription choice.

## Approaches

| Approach | Tradeoff |
| --- | --- |
| **Selected: extend the current tenant API with a subscription domain and pending paid selections** | Preserves import/export data and a clear migration path; adds identity and entitlement boundaries without pretending billing exists. |
| Replace the existing API and schema from scratch | Would discard working import/export behavior and migration history; raises data-loss and delivery risk without improving the requested sign-in or subscription flow. |
| Add a plan catalog only, leaving trial dates on `Organization` | Faster, but cannot represent pending selections or a useful active/expired subscription history. |

## Sign-in flow

1. `GET /api/auth/intuit/start` creates a cryptographically random, short-lived, single-use state and nonce. It redirects to Intuit with `openid profile email`; it does not request Accounting access. The configured redirect URI is registered with Intuit.
2. `GET /api/auth/intuit/callback` checks state, exchanges the code server-side, and validates the ID token's signature against Intuit's current keys, issuer, audience, expiry, and nonce. It uses the stable Intuit `sub` as the external account key. Email is profile data, not the account key. Account linking to an existing password user requires an authenticated, explicit linking endpoint; matching email alone never silently merges accounts.
3. Create or find the local Identity user and issue the application's usual bearer credential. For a browser handoff, redirect only to configured client origins with a short-lived, single-use exchange code; never place a bearer token in a URL. `POST /api/auth/intuit/exchange` redeems that code and returns the normal bearer response plus `nextAction` (`ChooseOrganization`, `ChooseSubscription`, or `OpenApp`) and eligible organization IDs. No arbitrary client-supplied redirect URL is accepted.
4. A new user creates an organization; the organization then appears in the subscription-choice flow. Returning users retain their existing memberships. Local email/password login remains available for migration and recovery; it does not create a second account for an already linked Intuit user.
5. The Accounting OAuth flow continues to require owner/admin membership and an active entitlement before connecting a QBO company. Its state and callback remain separate from sign-in state and callback.

## Subscription and entitlement model

Persist a versioned plan catalog in application configuration or seeded database records with stable keys (`trial`, `essentials`, `growth`, `premium`), interval choices, company limits, feature flags reflecting the actual API, and an availability flag. Monetary price is `null` until a future billing decision; never copy screenshot prices. A future payment provider can attach provider price IDs without changing public plan keys.

Add an organization subscription ledger with unique IDs, organization ID, plan key, interval, status, start/end timestamps, created-by user ID, and audit timestamps. The meaningful statuses in this release are `TrialActive`, `TrialExpired`, `PendingBilling`, and `Withdrawn`. There is at most one active trial and one pending paid selection per organization. Trial activation is atomic and idempotent; repeated requests return the existing trial, never reset its end date. Trial eligibility is tied to the owner's linked Intuit identity at activation; new organizations created by that identity cannot repeatedly obtain trials. Existing migrated organizations retain only their preserved trial record. Enforce the relevant uniqueness rules in PostgreSQL.

New trial activation requires the owner to have a linked Intuit identity. A password-only owner can link Intuit first; existing migrated trials continue without this requirement. One Intuit `sub` may activate only one new trial across organizations, enforced atomically in PostgreSQL. This limits repeated trials through new organizations, although no identity system can prevent a person from creating a genuinely separate Intuit account.
When an owner of a migrated trial links Intuit, that existing trial consumes the identity's trial claim, so linking cannot create a second trial in a new organization.

The entitlement evaluator is the only source of truth for new QBO work. It checks the current organization subscription state and company allowance, with `monthlyRecordLimit: null`. Existing job history, result downloads within retention, team management, subscription selection, and disconnect remain available after expiry. Background schedules do not run after expiry. A paid selection cannot make the evaluator return active. Failed or pending work is never claimed merely because a selection exists.

Company connection count is checked transactionally when a new realm is linked. Existing connected realms above the new trial allowance are grandfathered for the remaining original trial and cannot be increased; the API reports the count and allowance. Disconnect/reconnect in the same organization remains supported. Cross-organization transfer remains outside this release.

## API contract

- `GET /api/plans`: public catalog of trial and coming-soon paid plans, intervals, available features, company limits, `monthlyRecordLimit: null`, and no asserted prices.
- `GET /api/subscriptions`: organization-scoped active, pending, and expired/withdrawn history, with stable status codes and timestamps.
- `POST /api/subscriptions/trial`: owner-only, one-time activation; returns the trial record and expiry. A second call is idempotent. No payment details.
- `PUT /api/subscriptions/selection`: owner-only paid plan and interval selection; returns `PendingBilling` and does not activate it.
- `DELETE /api/subscriptions/selection`: owner-only withdrawal of the pending selection.
- `GET /api/entitlements`: current access state, trial days remaining, company usage/allowance, and unlimited monthly-record indicator.
- Existing `/api/trial` remains as a compatibility view during migration; it reports `NotStarted` before activation.
- Intuit sign-in endpoints described above. Organization selection uses the existing `X-Organization-Id` header after bearer exchange.

All mutating endpoints use bearer authentication, organization membership, role checks, idempotency where appropriate, consistent error bodies (`trial_expired`, `trial_already_used`, `company_limit_reached`, `paid_plan_pending`), and audit events. OpenAPI/Scalar documents the new flow without displaying secrets.

## Migration and rollout

Add additive EF Core migrations, do not reset the database. Backfill a trial subscription for each existing organization using its stored `TrialStartedAt` and `TrialEndsAt`; preserve expired status and historical jobs. Keep those columns temporarily as compatibility data, then make the subscription ledger authoritative. New organizations no longer auto-start a trial. Existing bearer tokens and memberships remain valid. Token encryption for QBO remains unchanged. Include a migration test covering active and expired organizations, a previously claimed legacy organization, and a connected-company count above the new trial allowance.

Configure separate Intuit sign-in callback URI and client redirect URLs. Existing QBO Accounting callback URI stays unchanged. Secrets stay in environment variables; Docker Compose receives documented local placeholders. A real Intuit sandbox flow requires developer credentials and manual verification.

## Verification

Test state replay/expiry, ID-token issuer/audience/nonce/signature failures, external `sub` mapping, safe account linking, one-time exchange and redirect allowlist, trial idempotency and repeat-trial prevention, pending-plan denial, expiry effects on API requests and queued schedules, company-limit races, tenant isolation, and migration preservation. Run unit/integration tests, build the Docker image, and inspect Scalar/OpenAPI. The paid plan API must never claim that a payment succeeded.

## Builder choices left open

Choose the exact persistence classes, migration names, Intuit OpenID validation library, and internal service boundaries consistent with the existing Clean Architecture layers. Make catalog feature flags match capabilities actually present at implementation time. No frontend, payment provider, or live pricing is part of this build.
