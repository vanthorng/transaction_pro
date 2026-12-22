# Time Activity import and export

Record employee or vendor time with one CSV or XLSX row per activity. Require `RefNumber`, `NameOf` (Employee or Vendor), `WorkerId`, `TxnDate`, `Hours`, and `Minutes`. Allow an optional `Description`. Use existing QuickBooks worker IDs, a calendar date, and positive duration up to 8,760 hours, with whole hours and minutes between 0 and 59. Report validation issues by source row. A reference must be unique within the file, ignoring case. The first release records non-billable time.

Preview validates active workers without writing to QuickBooks. Submit queues selected references using the existing job and worker flow. The worker checks the worker again and confirms the returned QuickBooks activity's ID, worker, date, and duration. Reserve references per company using the existing attempt index. Time Activity has no QuickBooks document number, so the reference stays in Transaction Pro. Definitive failures allow reuse. Uncertain writes retain the reference for reconciliation. Results use the existing job status and CSV.

Export `TimeActivity` through the existing CSV export flow with inclusive `TxnDate` filters. Return ID, date, worker type and ID, hours, minutes, description, billable status, and customer and item IDs when present. When QuickBooks supplies start and end times in place of hours and minutes, export elapsed time less any recorded break. Include examples in Scalar.

Source: [Intuit TimeActivity API](https://developer.intuit.com/app/developer/qbo/docs/api/accounting/all-entities/timeactivity).
