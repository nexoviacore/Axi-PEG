# Pascal to .NET file map

Which .NET files hold the port of each Pascal file in `PegModulesPascal/`, and which helper files they depend on. All paths are relative to `AxPeg/`. The per-capability status and open items are in [conversion-matrix.md](conversion-matrix.md).

## Summary

| Pascal file | Pascal class | Main .NET class | Folder | Status |
| --- | --- | --- | --- | --- |
| `uStoredata 2.pas` | `TStoreData` | `FormDataStore` | `Services/Storage/` | Ported; no endpoint reaches it yet |
| `uAxPEG 1.pas` | `TAxPEG` | `AxPegEngine` | `Services/Peg/` | Ported |
| `uAxPEGActions 1.pas` | `TAxPEGActions` | `AxPegActionsEngine` | `Services/Peg/Actions/` | Ported; blocked by the Pending stubs |
| `uAxPEGActions_utf8.pas` | `TAxPEGActions` | (none) | (none) | Not ported separately: it differs from `uAxPEGActions 1.pas` by one encoding character |
| `uASBPegRestObj.pas` | `TASBPegObj` | `AsbPegRestEngine` + `SBPegRestController` | `Services/PegRest/`, `Controllers/` | Ported and wired to endpoints; blocked by the Pending stubs |

---

## uStoredata 2.pas (TStoreData)

### Port files

| .NET file | What it holds |
| --- | --- |
| `Services/Storage/FormDataStore.cs` | Constructor, `SetTransType` / `LoadFields`, shared state |
| `Services/Storage/FormDataStore.Fields.cs` | Field records: SubmitValue, finding and reading values, sort orders |
| `Services/Storage/FormDataStore.Rows.cs` | Row counting, row insert/delete, DataRows |
| `Services/Storage/FormDataStore.Load.cs` | LoadTrans and the load of grids, child transactions and images |
| `Services/Storage/FormDataStore.Save.cs` | SaveData / the save sequence, save state the form runtime sets |
| `Services/Storage/FormDataStore.Delete.cs` | DeleteTrans, IsTransRecord, cancel |
| `Services/Storage/FormDataStore.AutoGen.cs` | Auto-numbered fields (AutoGenFields, prefixes, NoAutoGenStr) |
| `Services/Storage/FormDataStore.History.cs` | History records, UndoAmendment |
| `Services/Storage/FormDataStore.Outbound.cs` | Outbound / site packets (SendTransid, SyncAction) |
| `Services/Storage/FormDataStore.Peg.cs` | The TAxPEG calls made from the store data (InitPEG, FetchAmendForLoadData, IsPegTaskInitiated hooks) |

### Helper files

| .NET file | Role |
| --- | --- |
| `Services/Storage/FormDataStoreTypes.cs` | TFieldRec / row / auto-gen records (`FieldRec`, `RowRec`, `FieldData`, `AutoGenRec`, `AutoGenSession`), `FormDataStoreSettings`, `FormDataStoreException`, `IFormDataStoreMDMap`, Delphi list helpers (`DelphiStringList`, `DelphiList`) |
| `Services/Storage/StructDef.cs` | `StructDef`, `StructField`, `StructFrame`: rebuilt stand-in for Axpert's `TStructDef` (no Pascal source) |
| Shared helpers | `PegSqlBase`, `PegLegacy`, `PegJson`, `IAxRuntime`, `IAxPegRepository` (see [Shared helpers](#shared-helpers)) |

---

## uAxPEG 1.pas (TAxPEG)

### Port files

| .NET file | What it holds |
| --- | --- |
| `Services/Peg/AxPegEngine.cs` | Constructor, host callbacks (EvalExpr, GetFieldValue) |
| `Services/Peg/AxPegEngine.Flow.cs` | PEG start on save, command evaluation, next-task selection (V1 and V2: `CheckAxProcessDef*`, `EVALProcessSet`, `GetNextTask*`, `PegInit*`) |
| `Services/Peg/AxPegEngine.Lookups.cs` | Read-only lookups (FillDynamicParams, GetReportingManager, ...) |
| `Services/Peg/AxPegEngine.Records.cs` | Writes of workflow records (tasks, task status, process, task params) |
| `Services/Peg/AxPegEngine.Status.cs` | Load-time state: IsPegTaskInitiated, GetProcessStatusNew, GetTaskPendingWithUsers, CreatePEGorAmendDataJSON, AddPEGConfigs, HasPegActiveTasks |
| `Services/Peg/AxPegEngine.Routes.cs` | Entry points of the `CanInitiate` and `IsV2Process` routes (CanInitiatePEG, IsPEGV2Process on their own connection) |
| `Services/Peg/AxPegEngine.Amendment.cs` | GetNextProcessAmendmentTask, SaveAmend, GetProcessStatusForAmend, GetAmendmentConfirmation, FetchAmendForLoadData, ConvertDataStringToJson; `IPegAmendmentStore` + `PendingPegAmendmentStore` (test-only) |
| `Services/Peg/AxAmend.cs` | `uAxAmend.pas` TAxAmend: SaveAmend, AcceptAmend, DiscardAmend (implements `IPegAmendmentStore` and `IPegAmendRuntime`) |
| `Services/Peg/AxAmend.Save.cs` | StoreFieldList, UpdateRowPositions, ParseDelRowsXML, EscapeCRLF, StoreParserList, StoreOtherLists, WriteStringList, PushDataIntoAxAmend |
| `Services/Peg/AxAmend.Restore.cs` | ReStoreData, LoadDataFromAxAmend, LoadFieldValueToStringList, ReStoreFieldList, RestoreParserList, RestoreOtherLists, PrepareNewMaxRowsList, DiscardAmendData |
| `Services/Peg/AxAmendContext.cs` | Request-local TAxAmend state (host objects and slFieldList / slParserList / slRecordIdList) |
| `Services/Peg/IAxAmendFormSession.cs` | What AcceptAmend uses of the TDbCall (store data, parser variables, NewMaxRows, DeleteRow, SubmitValue); implemented by `ArmFormSession` |
| `Services/Interfaces/IAxPegEngine.cs` | Interface registered in DI |

### Helper files

| .NET file | Role |
| --- | --- |
| `Services/Peg/PegContext.cs` | Request-local state that replaces TAxPEG instance fields (`PegContext`, `PegFormField`, `PegNotification`) |
| `Services/Peg/PegCollaborators.cs` | Seams to other modules: `IPegTaskActions` (TAxPEGActions calls), `IPegNotificationPublisher` (RMQ) + Pending stubs |
| `Services/Peg/PegJson.cs` | `PegJsonObject`: builds JSON text the way the Pascal string building did |
| Shared helpers | `PegSqlBase`, `PegLegacy`, `IAxRuntime`, `IAxPegRepository` |

---

## uAxPEGActions 1.pas (TAxPEGActions)

### Port files

| .NET file | What it holds |
| --- | --- |
| `Services/Peg/Actions/AxPegActionsEngine.cs` | Constructor, request JSON reading (`GetJsonValue`) |
| `Services/Peg/Actions/AxPegActionsEngine.Actions.cs` | AxApprove, AxReject, AxForward, AxCheck, AxReturn, AxSend, AxWithdraw, AxSkip, AxRecall, bulk / auto approval, auto forward, transfer, escalation |
| `Services/Peg/Actions/AxPegActionsEngine.Tasks.cs` | Next-task selection and task creation |
| `Services/Peg/Actions/AxPegActionsEngine.Records.cs` | Writes of workflow records |
| `Services/Peg/Actions/AxPegActionsEngine.Lookups.cs` | Read-only lookups; `PegRowCursor` (TXDS-style cursor) |
| `Services/Peg/Actions/AxPegActionsEngine.FormSave.cs` | SaveForm and the userdata save (`sDataDef` wrapper, CallValidateAndSave) |
| `Services/Peg/Actions/AxPegActionsEngine.Notifications.cs` | RabbitMQ task messages and e-mail notifications |
| `Services/Peg/Actions/PegTaskActions.cs` | `IPegTaskActions` implementation used by `AxPegEngine` (DoAutoForwardForSameUser, CallPEGApproveUsingTaskId, DoAutoApprovalForOrphanTasks) |

### Helper files

| .NET file | Role |
| --- | --- |
| `Services/Peg/Actions/PegActionsContext.cs` | Request-local state that replaces TAxPEGActions instance fields (`PegActionsContext`, `PegStructInfo`) |
| `Services/Peg/Actions/IPegFormRuntime.cs` | Seam for TASBDataObj / TDbCall / TStructDef / TEval: `IPegFormRuntime`, `IPegFormSession` (implemented by `Services/FormRuntime/`, see below) |
| `Services/Peg/Actions/IPegAmendRuntime.cs` | Seam for uAxAmend (AcceptAmend, DiscardAmend): `IPegAmendRuntime` (implemented by `AxAmend`), `PendingPegAmendRuntime` (test-only) |
| `Services/Peg/Actions/IPegActionsMessaging.cs` | Seam for uPublishToRMQ and uXSMTP: `IPegActionsMessaging`, `PendingPegActionsMessaging` (test-only) |
| `Services/Peg/Actions/PublishToRMQ.cs` | TPublishToRMQ over ARM's ARMPushToQueue: implements `IPegActionsMessaging` and `IPegNotificationPublisher` (`scriptsapi` notification payload and template lookup follow the legacy logs; mail goes to `PegMailQueue`) |
| `Services/Peg/Actions/ArmQueueClient.cs` | The ARMPushToQueue call shared by notifications and mail |
| `Services/Peg/Actions/PegMailQueue.cs` | Replaces uXSMTP: queues the mail; OTPService posts it to the AxMessageHub service |
| `Services/Peg/Actions/AxPegActionsEngine.TemplateMail.cs` | Mail of a task's notification template (`axnotificationdef`); no Pascal counterpart |
| Shared helpers | `PegSqlBase`, `PegLegacy`, `IAxRuntime`, `IAxPegRepository` |

---

## uASBPegRestObj.pas (TASBPegObj)

### Port files

| .NET file | What it holds |
| --- | --- |
| `Services/PegRest/AsbPegRestEngine.cs` | TASBPegObj.Create defaults, request parsing, error answers (`CreateErrNode`), GetMetaData |
| `Services/PegRest/AsbPegRestEngine.Actions.cs` | REST AxApprove, AxReject, AxCheck, AxForward, AxReturn, AxSend, AxWithdraw, AxSkip, AxRecall, bulk approve |
| `Services/PegRest/AsbPegRestEngine.Tasks.cs` | REST variants of task creation and navigation |
| `Services/PegRest/AsbPegRestEngine.FormSave.cs` | REST SaveForm, save and amendment routines |
| `Controllers/SBPegRestController.cs` | HTTP routes under `/api/v1/SBPegRest` (GetMetaData, AxApprove, AxReject, AxCheck, AxForward, AxReturn, AxSend, AxWithdraw, AxSkip, AxRecall, plus CanInitiate and IsV2Process) |

### Helper files

| .NET file | Role |
| --- | --- |
| `Services/PegRest/PegRestCollaborators.cs` | `PegRestContext` (request-local state), `IAsbSession` (uASBCommonObj `ValidateSessionForMob`; ARM AxPut request → legacy request), `IStompPublisher` + `StompPublisher` |
| `Services/PegRest/AsbCommonObj.cs` | `AsbCommonObj`: uASBCommonObj `ValidateSessionForMob`, rebuilt on Axpert's `axloggedUser` Redis hash (the Pascal is not in the sources) |
| Reused from uAxPEGActions | `AxPegActionsEngine`, `PegActionsContext` (with `AsbRestCopy = true`), `PegRowCursor`, the form / amend / messaging seams |
| Shared helpers | `PegSqlBase`, `PegLegacy`, `IAxRuntime`, `IAxPegRepository` |

---

## Shared helpers

Used by more than one port.

| .NET file | Role | Used by |
| --- | --- | --- |
| `Services/Peg/PegSqlBase.cs` | Base class: DB type (`oracle` / `postgre` / `ms sql` / `mysql`), `Gen_id`, SQL execution over the caller's connection | FormDataStore, AxPegEngine, AxPegActionsEngine, AsbPegRestEngine |
| `Services/Peg/PegLegacy.cs` | Delphi / Axpert function equivalents (`QuotedStr`, `sqllower`, string and date conversions, `GetJsonValue`, ...) | All four ports |
| `Services/Peg/PegJson.cs` | `PegJsonObject` JSON text builder | AxPegEngine, FormDataStore.Peg |
| `Lib/AxRuntime.cs`, `Lib/Interfaces/IAxRuntime.cs` | Axpert runtime helpers with no Pascal source here: `dbm.Gen_id` (new numeric id, from `FN_AXDBPUT_GETRECID`) and `gf.GetDateTimeStampString` | All four ports |
| `Repositories/AxPegRepository.cs`, `Repositories/Interfaces/IAxPegRepository.cs` | Raw SQL over `IAxExtend`, returns `DataTable` (the TXDS stand-in) | All four ports |
| `Program.cs` | DI registration of the engines and the Pending stubs | — |

## Form runtime on ARM (no Pascal source)

TStructDef, TEval and TDbCall / TASBDataObj are not in `PegModulesPascal/`. They are provided by the ARM microservice libraries (`D:\dotnet\Arm\ARM-11.4`, referenced read-only through `ArmRoot` in `AxPeg.csproj`).

| .NET file | Role |
| --- | --- |
| `Services/FormRuntime/ArmFormRuntime.cs` | `IPegFormRuntime`: loads the form definition (ARM `StructDef`), builds the parser (ARM `AxParser`), validation (ARM `Validate`) and the ported `FormDataStore` per session |
| `Services/FormRuntime/ArmFormSession.cs` | `IPegFormSession`: LoadData, Submit, Evaluate / RegisterVar / GetVarValue, ValidateAndSave; keeps `FormDataStore` and the ARM definition in step |
| `Services/FormRuntime/ArmStructDefMapper.cs` | ARM `StructDef` → AxPeg `StructDef` (for FormDataStore) and `PegStructInfo` (for the actions) |
| `Services/FormRuntime/ArmAxpertRuntime.cs` | Builds ARM `Utils` from the request (app, user, globalvars) on AxPeg's open connection |

| ARM library used | Replaces |
| --- | --- |
| `AxStructDef` | TStructDef |
| `AxParserApp` (`AxParser`) | TEval / TProfitEval |
| `AxValidate` (`Validate`) | TDbCall field validation and expressions |
| `ARMCommon`, `AxExtend` | Now built from the ARM checkout (were prebuilt DLLs in `AxExtend/`) |

## Pending stubs (missing Pascal units)

These throw `NotSupportedException` (or only log) until the missing Axpert unit is supplied and ported.

| Stub | File | Missing Pascal unit |
| --- | --- | --- |
| `PendingPegActionsMessaging` (test-only) | `Services/Peg/Actions/IPegActionsMessaging.cs` | uPublishToRMQ, uXSMTP |

## Earlier partial ports (before this migration)

These were simplified versions of the Pascal (ADR 0003). `AxPegActionsService`, `FormPersistenceService` and `SBPegRestService` were removed on 2026-12-03 once the parity ports replaced them. The last one, `Services/AxPegService.cs`, was removed on 2026-12-15 (#26): the `CanInitiate` and `IsV2Process` routes now call `AxPegEngine` (`AxPegEngine.Routes.cs`).
