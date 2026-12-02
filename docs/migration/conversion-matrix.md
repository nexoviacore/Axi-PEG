# Conversion Matrix

This matrix tracks the executable Pascal capabilities covered by the AxPeg behavioral-parity conversion. A capability is not complete until its public compatibility contract, durable Ax application database effects, and captured side effects have parity evidence from a sanitized parity fixture.

| Legacy capability | AxPeg capability | Classification | Parity evidence |
| --- | --- | --- | --- |
| `CanInitiatePEG` | `CanInitiate` compatibility endpoint | Pending legacy-environment verification | Public-contract harness and fixture support established; run against the parity environment before routing traffic. |
| Transaction and primary-form lifecycle | Pending | Pending | Ticket #2 |
| Sequence, history, and outbound persistence | Pending | Pending | Ticket #3 |
| Grid, child transaction, tree, and image persistence | Pending | Pending | Ticket #4 |
| V1 workflow evaluation and task creation | `AxPegEngine` (`CheckAxProcessDefAsync` V1 path, `PegInitAsync`, `GetNextTaskAsync`) | Ported, unreachable: `bIsPEGV2` is always true in the Pascal; classification needs business-owner approval (ADR 0012) | Engine smoke tests only. Ticket #5 |
| PEG V2, grouped indexes, subtasks, and parameters | `AxPegEngine` (`CheckAxProcessDef_PEGV2Async`, `EVALProcessSetAsync`, `GetNextTask_PEGV2Async`, `PegInit_PEGV2Async`, task/status/process/params writers) | Ported, not yet wired into the save path | Engine smoke tests only; harness run pending. Ticket #6 |
| Task actions and integrations | Pending | Pending | Tickets #7-13 |

The complete method-level inventory will be expanded from the canonical Pascal modules as each migration slice is characterized. `uAxPEGActions 1.pas` remains the canonical action-module source until the UTF-8 duplicate is confirmed equivalent.

## uAxPEG 1.pas slice 1 (PEG on save) - open items

`Services/Peg/AxPegEngine*.cs` ports the TAxPEG routines used when a form is saved. The engine runs on the caller's connection and transaction. Before this slice can be classified as parity-verified:

- **Reconstructed SQL:** `TAxProvider.CheckAxProcessDef` is not in the provided sources. `AxProviderCheckAxProcessDefAsync` selects the active make-type rows of `axprocessdef` / `axprocessdefv2` and must be checked against the legacy provider.
- **Id generation:** `Gen_id` is not in the provided sources. `AxRuntime` uses the `AxPeg:GenIdSql` setting when it is configured, otherwise a time-based 15-digit id.
- **RabbitMQ:** `uPublishToRMQ.pas` (`TPublishToRMQ`) is missing, so `PendingPegNotificationPublisher` only logs. Notifications are collected in `PegContext.PendingNotifications`.
- **TAxPEGActions calls:** `DoAutoForwardForSameUser`, `CallPEGApproveUsingTaskId` and `DoAutoApprovalForOrphanTasks` go to `PendingPegTaskActions` until `uAxPEGActions 1.pas` is migrated.
- **Not wired yet:** `FormPersistenceService` does not call `IAxPegEngine` yet. The existing `AxPegService` methods are still the simplified versions.

Intentional parity deviations (ADR 0007):

- Numeric values concatenated into SQL must be numeric (`PegLegacy.Num`), and table or column names must be plain identifiers (`PegLegacy.Ident`). Other input raises an error and is not sent to the database.
- `GetNextTask` (V1) stops a `NextTask` chain that does not terminate, where the Pascal looped forever.

- `ConvertDataStringToJson` checked for 12 columns but read columns 12 and 13. A short row now reads them as empty.

## uAxPEG 1.pas slice 2 (load status and amendment) - open items

Every routine of `uAxPEG 1.pas` now has a counterpart in `AxPegEngine`. `AxPegEngine.Status.cs` holds IsPegTaskInitiated, GetProcessStatusNew, GetTaskPendingWithUsers, CreatePEGorAmendDataJSON, AddPEGConfigs and HasPegActiveTasks. `AxPegEngine.Amendment.cs` holds GetNextProcessAmendmentTask, SaveAmend, GetProcessStatusForAmend, GetAmendmentConfirmation, FetchAmendForLoadData and ConvertDataStringToJson.

- **Axpert session state:** `gf.bAxPegReadOnlyTrans` and `gf.sAxPegStatus` are now `PegContext.AxPegReadOnlyTrans` and `PegContext.AxPegStatus`. The host passes them in and reads them back. `IsPegEdit` is a host input.
- **uAxAmend missing:** `uAxAmend.pas` (`TAxAmend`) is not in the provided sources. `PendingPegAmendmentStore` raises, so SaveAmend fails rather than start an amendment process without its AxAmend record.
- **JSON escaping:** `PegJsonObject` reproduces TJSONObject ordering and duplicate keys. How the legacy RTL escapes `/` and non-ASCII characters needs parity verification.
- **Not wired yet:** no load endpoint calls `IsPegTaskInitiatedAsync` or `FetchAmendForLoadDataAsync`.

