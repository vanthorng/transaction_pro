# Scalar Sample Downloads Implementation Plan

> **For agentic workers:** Use superpowers:executing-plans to implement this plan task by task. Steps use checkboxes to track work.

**Goal:** Make the supplied workbooks, generated import templates, and generated export samples downloadable from Scalar.

**Architecture:** Catalog and three download routes under `/api/samples`. The routes require the existing bearer session but have no organization context. Application fixtures supply fictional examples, Infrastructure writes XLSX with ClosedXML, and originals are streamed from a private configured directory.

**Tech Stack:** ASP.NET Core, Scalar/OpenAPI, ClosedXML, xUnit, PostgreSQL Testcontainers, Docker Compose.

**Spec:** `docs/superpowers/specs/2026-12-17-sample-downloads-design.md`

## Global Constraints

- Serve the two originals byte-for-byte under their original filenames. Keep copies outside Git, static assets, and the build context.
- Use supported import headers and default export columns. Generated samples contain fictional data and make no QuickBooks calls.
- Permit bearer-authenticated access before organization selection or trial activation.

## Review Focus

- Anonymous users cannot download originals or generated files.
- Missing originals do not prevent generated downloads.
- Unknown region, entity, and entity-region combinations return 404.
- CSV column order matches the live export default for every supported entity.
- Scalar exposes the XLSX and CSV responses as binary downloads and omits the organization header.

### Task 1: Catalog and sample responses

**Files:** Create `Application/ImportSamples.cs`, `Application/ExportSamples.cs`, `Infrastructure/ImportSampleWorkbook.cs`, and `Api/SampleRoutes.cs` under their `src/TransactionPro.*` projects. Integrate with `Program.cs`, `RequestTenant.cs`, and `ApiDocumentation.cs`. Test in `tests/TransactionPro.IntegrationTests/SampleApiTests.cs`.

**Interfaces:** `GET /api/samples` returns entries with kind, entity, region, filename, availability, download path, and guidance. `GET /api/samples/originals/{region}`, `GET /api/samples/imports/{entity}/{region}`, and `GET /api/samples/exports/{entity}` return attachments.

- [x] Add integration assertions for authorization, catalog coverage and availability, attachment fidelity, regional import headers, and CSV defaults. Verify the routes are absent before implementation.
- [x] Implement the catalog and downloads. Use region IDs `us`, `non-us`, and `any` in URLs. Generate single-sheet XLSX files and use `ExportSpec.TryCreate` and `ExportCsv.Write` for CSV. Resolve original names only through the fixed region map.
- [x] Run the focused integration tests and verify Scalar's OpenAPI security and response metadata.

### Task 2: Provision local originals and verify Compose

**Files:** Update `compose.yaml`, `.env.example`, `.gitignore`, `.dockerignore`, and `README.md`. Provision originals in ignored `.samples/originals/`.

- [x] Configure the read-only mount and `Samples:OriginalsDirectory`. Copy and compare hashes for the two supplied local files. Verify Git and Docker ignore the staging directory.
- [x] Document Scalar downloads, the sample region IDs, placeholder replacement, and host provisioning.
- [x] Run solution tests, validate Compose, build the image, and verify the sample endpoints with a disposable database and a local test bearer session.
