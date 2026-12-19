# Sample downloads in Scalar

## Goal

Give users a file to start an import and a way to inspect the shape of a CSV export before connecting QuickBooks. Provide the two supplied regional workbooks alongside examples that reflect the API's current record support.

## Approaches

| Approach | Trade-off |
| --- | --- |
| Serve the original workbooks | Preserves the full regional examples. Some worksheets cover records the API does not currently import. |
| Generate all samples | Keeps the examples aligned with the API. Users lose access to the supplied regional reference workbooks. |
| Serve both | Gives users the original references and a supported example for each import and export record. The original files need to be provisioned with the deployment. |

The user selected both. Scalar will list the originals separately from generated samples so users can tell which files are ready for the current import flow.

## What users get

Under **Sample downloads** in Scalar, a signed-in user can list the available files and call their download endpoints using the existing bearer credential. They can do this before choosing an organization, starting a trial, or connecting a QuickBooks company.

| Download | Selection | Contents |
| --- | --- | --- |
| Original workbook | US or Non-US | The exact supplied XLSX file under its original filename. The catalog explains that some worksheets cover records the API does not yet support. |
| Import template | Supported record and applicable region | A generated single-record XLSX workbook with recognized headers and fictional example rows. Grouped transactions show how rows share a reference. The catalog identifies fields that users must replace with values from their own company. |
| Export sample | Supported record | A generated CSV with the current export's default fields, order, and formatting, populated with fictional example rows. |

## Implementation boundaries

- Reuse the current import field definitions and the ClosedXML dependency. Use small per-record fixtures where field requirements live in validators. Reuse the current export specifications and CSV writer for sample exports.
- Provision the two originals as private read-only application files, using deployment configuration and a Docker mount. Prepare the local copies from the supplied files and keep them out of Git, the container image, and public static assets. Use fixed region IDs for lookup. The catalog reports an original as unavailable if its configured file is missing.
- Keep downloads independent of tenant data and QuickBooks calls. New record support, live XLSX exports, and import-ready conversion of live exports are outside this change.

## Acceptance checks

- Scalar documents the catalog and binary downloads with bearer authentication. A signed-in user without an organization can download a sample.
- Both originals retain their filenames and match the supplied files byte for byte.
- Every currently supported import record has a generated template for its applicable region. Headers match the import contracts and representative files pass the local parsing and mapping path.
- Every currently supported export record has a generated CSV matching its default export header and column order. Test unavailable originals and unsupported selections.
