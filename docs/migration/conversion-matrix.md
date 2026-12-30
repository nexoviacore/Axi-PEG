# Conversion Matrix

This matrix tracks the executable Pascal capabilities covered by the AxPeg behavioral-parity conversion. A capability is not complete until its public compatibility contract, durable Ax application database effects, and captured side effects have parity evidence from a sanitized parity fixture.

As of 2026-12-15. "Live" means run end to end against devpgbase114 (Axpert web for records, Postman for AxPeg); no row has legacy parity evidence yet (B8, #24).

| Legacy capability | AxPeg capability | Classification | Parity evidence |
| --- | --- | --- | --- |
| `CanInitiatePEG`, `IsPEGV2Process` | `CanInitiate` / `IsV2Process` routes on `AxPegEngine` (`AxPegEngine.Routes.cs`) | Pending legacy-environment verification | Harness and fixture support established, not run. |
| Transaction and primary-form lifecycle (`uStoredata 2.pas` groups 1-3) | `FormDataStore` (`Services/Storage/FormDataStore*.cs`) | Ported; reached only through the actions' form session (`ArmFormSession`); no save endpoint: AxPut saves, then calls `AxPegInitiate` (B7, #23) | Smoke tests; live loads and saves inside action runs. Ticket #2 |
| Sequence, history and outbound persistence (groups 3-5) | `FormDataStore` (autogen, history, outbound, site sync) | Ported; site packet helpers (`gf.nowstringWithPriority`, `gf.LenMaxSiteNo`) missing | Smoke tests only. Ticket #3 |
| Grid, child transaction, tree and image persistence | `FormDataStore` (row store, child trans, tree links, images) | Ported | Smoke tests only. Ticket #4 |
| V1 workflow evaluation and task creation | `AxPegEngine` (`CheckAxProcessDefAsync` V1 path, `PegInitAsync`, `GetNextTaskAsync`) | Ported, unreachable: `bIsPEGV2` is always true in the Pascal; classification needs business-owner approval (ADR 0012) | Engine smoke tests only. Ticket #5 |
| PEG V2, grouped indexes, subtasks and parameters | `AxPegEngine` V2 routines; the actions' V2 task writers | Ported; next-task creation runs inside the actions; PEG start on save through `AxPegInitiate`, called by ARM AxPut (B7, #20) | Live: next tasks created on PEG TEST; start and resume on `pgnty`. Ticket #6 |
| Task actions (`uAxPEGActions 1.pas`, `uASBPegRestObj.pas`) | `AxPegActionsEngine` + `AsbPegRestEngine`, served by `SBPegRestController` (GetMetaData, AxApprove, AxReject, AxCheck, AxForward, AxReturn, AxSend, AxWithdraw, AxSkip, AxRecall) | Ported and served. Open: Forward on V2 (business decision), repeat actions on a finished task (undecided), returnable flag not enforced | Live: approve, bulk approve, reject, return (initiator, prior index, named level), send, withdraw, skip, recall pass; AxForward fails safely; AxCheck untested. Tickets #7-10 |
| Session check (`uASBCommonObj.pas` ValidateSessionForMob) | `AsbCommonObj` on the AxAuth ARM session (ARMSessionId + bearer token) in Redis | Rebuilt, not ported (unit missing): ARM AxPut auth and payload, no licence check, no password + seed logins | Live on every action call. |
| Form runtime (TStructDef, TEval, TDbCall, TASBDataObj) | `Services/FormRuntime/` on ARM AxStructDef / AxParser / AxValidate + `FormDataStore` | Built on ARM, not the Pascal; `CheckForAccess` unchecked (#18); value formats and save JSON unverified (#19) | Live inside action runs. Tickets #17-19 |
| Amendments (`uAxAmend.pas`) | `AxAmend` (SaveAmend, AcceptAmend, DiscardAmend) | Ported, not run; SaveAmend is not reached from AxPut (#20) | None yet. Tickets #11, #21 |
| RabbitMQ (`uPublishToRMQ.pas`) | `PublishToRMQ` via ARM ARMPushToQueue | Ported from the legacy logs and DLL text (unit missing) | `scriptsapi` payload matches legacy logs; new-task notification reached the Axpert bell on 2026-12-25. Approve, reject and return templates (`PostNotify*`) not tested live. Tickets #13, #22 |
| Mail (`uXSMTP.pas`) | none | Not sent by AxPeg (decided 2026-12-29): `ARMPEGNotificationWorkerService` passes the notification to Axpert's scripts service, which mails the template. `SendMailAsync` only logs and returns '' | None. Tickets #13, #22 |
| Legacy route `ASBPegRest.dll/datasnap/rest/TASBPeg` | none | Not started | Ticket #25 |

The complete method-level inventory will be expanded from the canonical Pascal modules as each migration slice is characterized. `uAxPEGActions 1.pas` remains the canonical action-module source until the UTF-8 duplicate is confirmed equivalent.

## uAxPEG 1.pas slice 1 (PEG on save) - open items

`Services/Peg/AxPegEngine*.cs` ports the TAxPEG routines used when a form is saved. The engine runs on the caller's connection and transaction. Before this slice can be classified as parity-verified:

- **Reconstructed SQL:** `TAxProvider.CheckAxProcessDef` is not in the provided sources. `AxProviderCheckAxProcessDefAsync` selects the active make-type rows of `axprocessdef` / `axprocessdefv2` and must be checked against the legacy provider.
- **Id generation (intentional parity deviation):** `Gen_id` (uDBManager) is not in the provided sources. The Delphi engine built 13-digit ids from its connection's ConnectNo and an in-process counter (e.g. `1075990000002`), which a stateless service cannot reproduce. `AxRuntime` takes ids from the database's own record-id generator, `FN_AXDBPUT_GETRECID(site, 1)` (sequence `seq_axdb_recordid`), the one ARM's AxPut uses. Ids are 15 digits (e.g. `100000000024442`), fit `taskid varchar(15)`, and are unique across AxPeg instances and ARM. `AxPeg:SiteNo` sets the site prefix (default 1); `AxPeg:GenIdSql` overrides the SQL. A missing id raises `DatabaseException`. The time-based fallback was removed.
- **IsV2Process (`AxPegEngine.IsPEGV2ProcessAsync`):** follows TASBPegObj.IsPEGV2Process (CheckAxProcessDef(transid, 'v2')): V2 when an active `axprocessdefv2` row matches the process name (the route passes no transid). The 1-hour Redis cache of the old `AxPegService` was dropped, so a definition change shows at once. The schema has no V1/V2 flag (no `axprocessdef.version`, no `axpdef_peg_processmaster.IsPEGV2`), so the process-name lookup is reconstructed. `active` is compared case-insensitively ('T'/'F'), and inputs are escaped (ADR 0007).
- **CanInitiate (`AxPegEngine.CanInitiateAsync`):** runs TAxPEG.CanInitiatePEG in its own transaction, so the missing same-index tasks are created by the ported `AddRecToAxActiveTasks` (actors, initiator, Gen_id ids) instead of the old simplified insert. As in the Pascal, a failure inside CanInitiatePEG is logged and answers true; a failure to open or commit answers false (HTTP 400).
- **RabbitMQ:** `PublishToRMQ` (`Services/Peg/Actions/PublishToRMQ.cs`) posts to ARM's ARMPushToQueue (`AxRMQAPIURL` from the ini's InternalResources). Task/post notifications go to queue `axpeg_notification` as `{url: AxScriptsAPIURL, method: POST, payload: {"scriptsapi": {...}, "varlist": {"row": {}}}}`; PushSaveDataToQueue goes to the form's queue with `AxRapidSaveURL`. `uPublishToRMQ.pas` is still missing: the queue envelope is the one ARM's consumers read, and the payload follows the messages in the legacy trace logs (June and July 2026). The template comes from the task's row in `axprocessdefv2` (V1: `axprocessdef`): `TaskNotification` for a new task, otherwise `PostNotify`, `PostNotify_reject` (AxReject) or `PostNotify_return` (AxReturn). No template, or a failed lookup, means nothing is published. The column choice and the `istasknotification` field are **inferred** from the text of `ASBPegRest.dll`. The Axpert bell also needs the application variable `AxSignalRapiURL`: a queued request carries no global variables, and `ASBScriptRest.dll` then falls back to `http://localhost/arm/api/v1/SendSignalR`. Notifications are collected in `PegContext.PendingNotifications`.
- **TAxPEGActions calls:** `DoAutoForwardForSameUser`, `CallPEGApproveUsingTaskId` and `DoAutoApprovalForOrphanTasks` go to `PegTaskActions`, which runs them on `AxPegActionsEngine`. The nested AxApprove now runs on the ARM-backed form runtime (see "Form runtime on ARM").
- **Field sort for load reconstructed:** `sortfldsload` and `sortfldsDefault` are in uStructDef. `StructDef.SortFldsLoad` groups fields by the first frame of their table (fields with no table follow their frame's group), and `SortFldsDefault` restores the definition order. LoadTrans calls RowCount before the order is restored, so HasDataRows depends on this order when a definition interleaves tables across frames.
- **TField conversions approximated:** the cursor (DQLoad) is a `DataTable`. AsString, AsFloat, AsInteger, AsBoolean and AsDateTime follow the Delphi field rules (null is '', 0, false, or 30/12/1899). DateTimeToStr and FormatDateTime use the session short date format with 24-hour time.
- **PEG hooks pending:** the load calls AxPEG.FetchAmendForLoadData and AxPEG.IsPegTaskInitiated through `FetchAmendForLoadDataHook` and `IsPegTaskInitiatedHook`. They are wired in group 6; until then the load logs "AxPEG is not assigned" and goes on, as the Pascal did when AxPEG was nil.
- **Session output:** `gf.bAxPegReadOnlyTrans` is `FormDataStore.AxPegReadOnlyTrans`.
- **Save writes through ModTable:** the Pascal `modtable` cursor (TXDS Edit/Append, Submit, Post) is a nested `ModTable` that builds one UPDATE or INSERT per row with the same literal rules as the rest of the port (`'n'` checked numbers, `'c'`/`'d'` quoted text). How TXDS formatted dates for each database is not in the sources.
- **New-row numeric defaults approximated:** AddRow zeroes columns whose `DataTable` type is Int16, Int32, Single or Double, the closest match to Delphi's ftInteger and ftFloat.
- **Server time:** dbm.getserverdatetime is read with `select sysdate from dual` (Oracle), `select getdate()` (MS SQL) or `select localtimestamp` (Npgsql returns `now()` as UTC).
- **Settings to confirm:** `gf.forupdate` (`FormDataStoreSettings.ForUpdate`, default ` for update`; on MS SQL it is a table hint after the table name) and `Connection.Driver`.
- **External callbacks are delegates:** RefreshAutoGen, the licence check `lm.GetNoOfTrans` and `axprovider.SaveImage` are `RefreshAutoGen`, `LicenseNoOfTrans` and `SaveImageHook`. An image file to save with no `SaveImageHook` raises NotSupportedException.
- **Session auto numbers:** gf.AutoGenData, gf.AutoMemNo and the connection number are `FormDataStoreSettings.AutoGen`, shared by the store data of one session.
- **Not ported, needs a decision (ADR 0012):** SetPrefix over a remote desktop login (`axprovider.RemoteSetPrefix`) raises NotSupportedException.
- **Desktop cache kept:** SetAutoGenList still reads and writes the .pfx/.agf/.pff files when `IsService` is false.
- **Later groups:** StoreTrans calls SendToSites and InsertinOutboundTable (group 5; until then they raise NotImplementedException when a form uses them) and HasPegActiveTasks, SaveAmend, CheckAxProcessDef and CallPEGApproveUsingTaskId (group 6; hooks that log "AxPEG is not assigned" until wired). MDMap.Submit is `IFormDataStoreMDMap.SubmitAsync`.
- **Transactions:** SetPrefix started and committed its own transaction when none was open. The port always runs on the caller's transaction.
- **Axpert helpers not in the sources (group 4):** `gf.bool2str` is assumed to give `T`/`F`. `dbm.ReadMemo`/`WriteMemo` (the ChangedValue memo) are a select and an update with a literal; on Oracle the literal is joined from `TO_CLOB` pieces to stay under the 4000-byte literal limit. `axprovider.FieldFound` reads the database catalog. Check all three against Axpert before parity sign-off.
- **Site packet helpers not in the sources (group 5):** `gf.nowstringWithPriority` and `gf.LenMaxSiteNo` build a packet's pktdate. They are `FormDataStoreSettings.NowStringWithPriority` and `LenMaxSiteNo`, with no default: sending to sites raises NotSupportedException until the Axpert format is supplied.
- **Outbound flag:** the Pascal SetTransType set IsInsertToOutbound from CheckInsertToOutbound. The constructor cannot query, so the caller runs `InitOutboundAsync()` once after creating the store data.
- **CompanyName:** the Pascal property setter (SetCompanyName) appends '.' to a schema name. Group 1 assigned StructDef.SchemaName without it; the setter now matches the Pascal.
- **PEG engine:** TAxPEG is the injected `FormDataStore.AxPeg` (`IAxPegEngine`) plus a `PegContext` that InitPEG creates once per store data, as the Pascal kept one AxPEG object. Null `AxPeg` behaves like an unassigned AxPEG: each call is logged and skipped. The caller sets `AxPeg`, `SDRegVarToParser`, `ParserGetVarValue`, `ObjectAsbDataObj` and `Settings.ConnectionName`. gf.bAxPegReadOnlyTrans and gf.sAxPegStatus are `AxPegReadOnlyTrans` and `AxPegStatus`, copied to and from the context around IsPegTaskInitiated and FetchAmendForLoadData.
- **SaveAmend:** the engine's amendment store is `AxAmend` (uAxAmend). As the Pascal set AxPEG.StoreDataObject, ParserObject and delrowsnode, `FormDataStore.SaveAmendAsync` puts the store data, `ParserVarList` / `ParserGetVarValue` and `DelRowsNode` on the `PegContext` before the call. The caller sets `ParserVarList`, `DelRowsNode` and `Settings.SessionId` (gf.sessionid) along with the other host inputs.
- **Form XML:** PushSaveDataToQueue reads the a31 save-mode node from `StructDef.Xml` (structdef.XML).
- **Not wired yet:** no save path calls `IAxPegEngine` yet (`FormDataStore.AxPeg` is not assigned). `AxPegService` was removed (#26).

Intentional parity deviations (ADR 0007):

- Numeric values concatenated into SQL must be numeric (`PegLegacy.Num`), and table or column names must be plain identifiers (`PegLegacy.Ident`). Other input raises an error and is not sent to the database.
- `GetNextTask` (V1) stops a `NextTask` chain that does not terminate, where the Pascal looped forever.

- `ConvertDataStringToJson` checked for 12 columns but read columns 12 and 13. A short row now reads them as empty.

## uAxPEG 1.pas slice 2 (load status and amendment) - open items

Every routine of `uAxPEG 1.pas` now has a counterpart in `AxPegEngine`. `AxPegEngine.Status.cs` holds IsPegTaskInitiated, GetProcessStatusNew, GetTaskPendingWithUsers, CreatePEGorAmendDataJSON, AddPEGConfigs and HasPegActiveTasks. `AxPegEngine.Amendment.cs` holds GetNextProcessAmendmentTask, SaveAmend, GetProcessStatusForAmend, GetAmendmentConfirmation, FetchAmendForLoadData and ConvertDataStringToJson.

- **Axpert session state:** `gf.bAxPegReadOnlyTrans` and `gf.sAxPegStatus` are now `PegContext.AxPegReadOnlyTrans` and `PegContext.AxPegStatus`. The host passes them in and reads them back. `IsPegEdit` is a host input.
- **uAxAmend:** ported as `AxAmend`, registered as `IPegAmendmentStore` (see "uAxAmend.pas - open items").
- **JSON escaping:** `PegJsonObject` reproduces TJSONObject ordering and duplicate keys. How the legacy RTL escapes `/` and non-ASCII characters needs parity verification.
- **Axpert helpers not in the sources (group 4):** `gf.bool2str` is assumed to give `T`/`F`. `dbm.ReadMemo`/`WriteMemo` (the ChangedValue memo) are a select and an update with a literal; on Oracle the literal is joined from `TO_CLOB` pieces to stay under the 4000-byte literal limit. `axprovider.FieldFound` reads the database catalog. Check all three against Axpert before parity sign-off.
- **Site packet helpers not in the sources (group 5):** `gf.nowstringWithPriority` and `gf.LenMaxSiteNo` build a packet's pktdate. They are `FormDataStoreSettings.NowStringWithPriority` and `LenMaxSiteNo`, with no default: sending to sites raises NotSupportedException until the Axpert format is supplied.
- **Outbound flag:** the Pascal SetTransType set IsInsertToOutbound from CheckInsertToOutbound. The constructor cannot query, so the caller runs `InitOutboundAsync()` once after creating the store data.
- **CompanyName:** the Pascal property setter (SetCompanyName) appends '.' to a schema name. Group 1 assigned StructDef.SchemaName without it; the setter now matches the Pascal.
- **CanCancelTransaction** calls `IsPegActiveTaskExistsHook` (InitPEG + `AxPEG.IsPegActiveTaskExists`), wired with the PEG hooks group. Without it the cancel is allowed, as when AxPEG was not assigned.
- **Record load:** `AxPegLoadStatus` runs `FetchAmendForLoadDataAsync` and `IsPegTaskInitiatedAsync` and answers LoadData's `axamend` and `axpeg` objects; ARM's AxGet adds them to its response. `IsPegEdit` has no source in ARM and stays false. Checked live through AxGet on 2026-12-30 (`pgnty`, `pxams`).

## uAxPEGActions 1.pas - open items

`Services/Peg/Actions/AxPegActionsEngine*.cs` ports every routine of TAxPEGActions. `PegActionsContext` holds the instance fields (ADR 0004). The engine runs on the caller's connection and transaction, like `AxPegEngine`.

- **Form runtime:** TASBDataObj, TDbCall, TStoreData, TProfitEval and TStructDef sit behind `IPegFormRuntime` / `IPegFormSession`, now implemented by `ArmFormRuntime` (see "Form runtime on ARM"). CallValidateAndSave, SaveTrans, LoadTrans, CopyTransAndSave, EndTrans and SendMail belong to that implementation.
- **uAxAmend:** AcceptAmend and DiscardAmend go through `IPegAmendRuntime`, implemented by `AxAmend`. The form session must implement `IAxAmendFormSession` (`ArmFormSession` does).
- **uPublishToRMQ and uXSMTP missing:** `IPegActionsMessaging` is implemented by `PublishToRMQ` (ARMPushToQueue; notification payload taken from legacy logs, see above). Mail (uXSMTP) still only logs and returns ''. `PendingPegActionsMessaging` remains for the tests.
- **Reconstructed helper:** Axpert `GetJsonValue` is not in the sources. `PegLegacy.GetJsonValue` returns `json[section][key]` as text and '' when either is missing.
- **AxForward and AxReturn never worked:** both set `dbm := nil` before their first query, so every legacy call raised an access violation. AxForward swallowed the error and returned nil. AxReturn raised from its except handler. The port runs both routines as written, so their behavior has no legacy evidence. **Needs business-owner confirmation** before AxForward or AxReturn is exposed.
- **Auto forward of check tasks never worked:** AutoForwardTaskIfSameUserFound sends an `axcheck` request to AxApprove, which reads the `axapprove` section, finds no username and raises. DoAutoForwardForSameUser logs the failure. The port keeps this behavior.
- **Unreachable or unused paths kept (ADR 0012):** the V1 paths (`bIsPEGV2` is always true), PushNotification (its callers are commented out), IsAmendmentProcess (its callers are commented out), and ChangeFormatForSplitresult, MakeValidJsonString and MakeValidXMLString.
- **Axpert helpers not in the sources (group 4):** `gf.bool2str` is assumed to give `T`/`F`. `dbm.ReadMemo`/`WriteMemo` (the ChangedValue memo) are a select and an update with a literal; on Oracle the literal is joined from `TO_CLOB` pieces to stay under the 4000-byte literal limit. `axprovider.FieldFound` reads the database catalog. Check all three against Axpert before parity sign-off.
- **Site packet helpers not in the sources (group 5):** `gf.nowstringWithPriority` and `gf.LenMaxSiteNo` build a packet's pktdate. They are `FormDataStoreSettings.NowStringWithPriority` and `LenMaxSiteNo`, with no default: sending to sites raises NotSupportedException until the Axpert format is supplied.
- **Outbound flag:** the Pascal SetTransType set IsInsertToOutbound from CheckInsertToOutbound. The constructor cannot query, so the caller runs `InitOutboundAsync()` once after creating the store data.
- **CompanyName:** the Pascal property setter (SetCompanyName) appends '.' to a schema name. Group 1 assigned StructDef.SchemaName without it; the setter now matches the Pascal.
- **CanCancelTransaction** calls `IsPegActiveTaskExistsHook` (InitPEG + `AxPEG.IsPegActiveTaskExists`), wired with the PEG hooks group. Without it the cancel is allowed, as when AxPEG was not assigned.
- **Wiring:** the SBPegRest routes call the actions (see "uASBPegRestObj.pas" group 6). For PEG on save, `PegContext.AppName` and `PegContext.HostFormSession` must be set by the host before PEG on save can hand them to the actions.

Intentional parity deviations (ADR 0007):

- **Caller-owned transaction:** the Pascal started, committed and rolled back its own transaction in AxReject, AxCheck, AxReturn and AxRecall. The engine runs on the caller's transaction, so those calls are dropped.
- **Failures reach the caller:** AxForward, AxReturn and AxRecall swallowed their failures after the rollback and returned nil. They now raise, so the caller can roll back. Their validation failures still return the legacy failure JSON.
- **Missing objects raise a clear error:** routines that dereferenced `dbCall` or `Sdef` without a check raised an access violation. They now raise an `InvalidOperationException` that names the routine.
- **GetBulkTaskDataset** quotes and escapes each id of the comma list. The Pascal spliced the raw list into the IN clause (SQL injection).
- **GetNextTaskForAxReturnToPriorIndex:** the Oracle fallback had an unterminated string literal. It now uses `(ToUser IS NULL)`.
- **SkipAndUpdateAllOtherTasksWithSameGroup** returns when the group is empty, and otherwise compares the quoted value.
- **GetNotifyDef** builds its JSON with a JSON writer and base64-encodes UTF-8.
- **GetUserMailID** does not add a column to `axusers` (no DDL, ADR 0001). It reads EmailPassword only when the column exists.
- **AddRecToAxActiveTasks_PEGV2** returns when the task row is missing.
- **HasTstructData:** TJSONObject allowed duplicate keys. JsonObject keeps one pair per name, with the first value of a repeated rewritten key.
- **GetSaveFormPayLoad** detaches the save input from its old parent before wrapping it. The Pascal gave one object two parents.

## uStoredata 2.pas - ported, not wired to an endpoint yet

`Services/Storage/FormDataStore*.cs` ports TStoreData group by group. One `FormDataStore` instance belongs to one form session, as the Pascal object did. It runs on the caller's connection and transaction.

| Group | Routines | Status |
| --- | --- | --- |
| 1. In-memory field and row store | SetFieldValue, DirectSubmitValue, SubmitValue, SetRecFieldValue, Get*Index, GetFieldValue/Rec/Data, Get/SetParentDocId, GetParentRowNo, RowCount, GetRowCount, InsertRow, InsertFrameRow, DeleteRow (both), DeleteSubFormRow, sub-grid helpers, AddGridRow, row maps (Sg2Pg ... DeleteRowList), AfterSort, SetCurrencyDec, SetPrimaryTablename, SetParentFrames | Ported; smoke tests only |
| 2. Load | LoadTrans, LoadIntoDataSet, LoadTransForWeb, LoadIntoDataSetForWeb, GetValueFromTable, LoadNotSavedFields, LoadChildTrans, LoadTrackDetails, RowCountForWeb, GetTableId | Ported; smoke tests only |
| 3. Save | StoreTrans, SaveRow, AddRow, RemoveDeletedRows, EndSave, UpdateNonGridRecordId, StoreParentRecordId, StoreChildTrans, CloseCursors, autogen numbering (SetAutoGenList, GetLastNo, GetPrefixFieldValue, SetPrefix, CheckAutoGen, NoAutoGen, RemoveNoAutoGen, GetUserActivePrefix, GetActivePrefix, UpdateRecIdInAutoGenData), tree links, images (SaveImages, DeleteImages, RemoveImagesForDeletedRows, DeleteAllImages, GetString, CountNumberOfAt), IsProcessOnHold | Ported; smoke tests only |
| 4. Delete, cancel and history | DeleteTrans, CanDeleteTrans, IsTransRecord, CancelTrans, CanCancelTransaction, IsTransChanged, MakeList, SaveToHistory, SaveHistoryToDB, SaveHistoryToTable, PrepareHistoryDetails, SaveCancelRemarksToHistotyTable, SetChildTrackListToParent, GetNoofTimesModified | Ported; smoke tests only |
| 5. Outbound and site sync | InsertinOutboundTable, CheckInsertToOutbound, SendToSites, DoSend, Writepkt, SaveList, ShowProgress, SetCompanyName | Ported; smoke tests only |
| 6. PEG hooks | InitPEG, RegisterFieldList, CheckAxProcessDef, IsPegTaskInitiated, CancelPEGActiveTasks, CallPEGApproveUsingTaskId, CanCancelTransaction, ConvertSDtoRapidSaveInputJSON, PushSaveDataToQueue, ReadA31NodesFromXML, SaveAmend, FetchAmendForLoadData, HasPegActiveTasks (IsProcessOnHold is in group 3) | Ported; build only, no tests (testing via Postman) |

Open items:

- **Form definition reconstructed:** uStructDef (`TStructDef`, `pFld`, `pFrm`) is not in the sources. `StructDef` holds only the members TStoreData reads, named as in the Pascal.
- **Map definitions missing:** uMDMap (`TMDMap`) is not in the sources. DeleteRow calls it through `IFormDataStoreMDMap`. `ArmFormDataStoreMDMap` implements it with ARM `StructDef.DoMDMapAsync` (same results as AxPut: grid row 1 only, Add / Less post the full value on edit, no reversal on delete).
- **GenMap on form save:** `ArmGenMapPoster` posts the saved record to the targets of the form's GenMaps, using ARM's `StructDef` mapping and `Validate`, and `FormDataStore` for the target saves. Intentional parity deviations: a cyclic map stops with a warning, and an amendment that deletes every row of a grid does not submit the Pascal's blank row 1 (`AxAmend.Restore.cs`). Tested live on forms `gm4s` and `gm4a` to `gm4d`; the targets were not compared with an Axpert Web save.
- **Reconstructed helpers:** `gf.Pad` is taken as left-justified to the width. `gf.MaxRecid` is 15, which is the only width that puts the table name at column 24 as SetParentDocId reads it. `StrToDateTime` follows the session's short date format (`PegLegacy.StrToDateTime`).
- **Axpert helpers not in the sources (group 4):** `gf.bool2str` is assumed to give `T`/`F`. `dbm.ReadMemo`/`WriteMemo` (the ChangedValue memo) are a select and an update with a literal; on Oracle the literal is joined from `TO_CLOB` pieces to stay under the 4000-byte literal limit. `axprovider.FieldFound` reads the database catalog. Check all three against Axpert before parity sign-off.
- **Site packet helpers not in the sources (group 5):** `gf.nowstringWithPriority` and `gf.LenMaxSiteNo` build a packet's pktdate. They are `FormDataStoreSettings.NowStringWithPriority` and `LenMaxSiteNo`, with no default: sending to sites raises NotSupportedException until the Axpert format is supplied.
- **Outbound flag:** the Pascal SetTransType set IsInsertToOutbound from CheckInsertToOutbound. The constructor cannot query, so the caller runs `InitOutboundAsync()` once after creating the store data.
- **CompanyName:** the Pascal property setter (SetCompanyName) appends '.' to a schema name. Group 1 assigned StructDef.SchemaName without it; the setter now matches the Pascal.
- **CanCancelTransaction** calls `IsPegActiveTaskExistsHook` (InitPEG + `AxPEG.IsPegActiveTaskExists`), wired with the PEG hooks group. Without it the cancel is allowed, as when AxPEG was not assigned.
- **Wiring:** `ArmFormSession` (Services/FormRuntime) creates the `FormDataStore` for the actions; no endpoint saves a form on its own yet.

Kept as in the Pascal (behavior, not a fix):

- `TList.Sort` is an unstable quicksort, and each field's DataRows stores list indexes. `DelphiList.QuickSort` reproduces the RTL algorithm so equal records end in the same order.
- AddGridRow submits only the frame's first field for the new row (its inner loop indexes with `k`, not `j`).
- DeleteRow (without init) adds one more `DC<frame>=d<row>,` entry for every existing entry of another frame.
- DeletedSubgridRedids and DeleteRow test the lists with substring matches, so `1,` also matches `11,`.
- LoadTransForWeb does not reset RowCountList, fill fields without a table, or sort FieldList, unlike LoadTrans.
- LoadIntoDataSetForWeb selects every field of the frame's table from the frame's first field to the end of the definition, so a table used by several frames is read once with all its fields.
- StoreTrans writes rows in SortFieldListSave order (primary table first, then table name, row and record id). Columns of a row are submitted in FieldList order, so the column order of the generated SQL follows that sort.
- RemoveDeletedRows renumbered rows only when RowNo > 0, which a deleted row never is, so it renumbers nothing.
- RemoveImagesForDeletedRows deletes from `<transid><field>` without the schema prefix the other image routines use.
- CountNumberOfAt never counts the last character, and GetString returns the text after the last reference's closing bracket and one more character.
- RemoveNoAutoGen leaves the trailing ';' of the removed entry in NoAutoGenStr.
- CheckAutoGen looks for used numbers in the table without the schema prefix.
- GetPrefixFieldValue stores a single quote as the prefixfield of a new dynamic-prefix row. In the PostAutoGen insert path the memory number it records is replaced by the formatted number it returns.
- A failed dynamic-prefix insert that is not a unique-key error is raised; on Postgres a unique-key failure also aborts the caller's transaction, as it did in the Pascal.
- DeleteTrans ignores its RecordId argument and deletes by `<primary table>id = PrimaryTableId` in every table of the form. It leaves TableName at the last table deleted from.
- CancelTrans probes each table for the cancel columns on the caller's transaction and skips a table whose probe or update fails; on Postgres that failure also aborts the caller's transaction. Cancel history is written before the "Error in cancellation" check, and the map submit runs even when the transaction was already cancelled.
- CancelTrans applies the time zone shift only to a caller-set ModifiedOn, and only to its date part (`strtodate`).
- MakeList's condition is `((tracked) and (has table)) or DetailStruct`, so a detail structure records every field. Numeric fields are compared with StrToFloat, which raises on an empty value.
- The history memo adds the existing ChangedValue lines after the new ones, and SaveHistoryToTable's modno is stored as text, so `max(modno)` compares text.
- SaveHistoryToDB's `rowno = -1` branch runs only when OldRow is -1, since a deleted row's rowno was already replaced by OldRow. A detail structure's field line has Parent_Row_Field_Caption appended without a comma.
- IsTransChanged compares each record with the first record of the same name and row, so only deleted rows (all at row -1) can differ. An empty number keeps the previous numeric field's value (0 at the start here; the Pascal's locals were uninitialised).
- Writepkt writes to `SendPkts` and `sendpkts` without the schema prefix. SendToSites matches 'sendtosite' and 'sendtransid' case-sensitively, and a site number that is not a number raises.
- InsertinOutboundTable stamps modifiedon with the application server's clock as text, logs and ignores a failed update or insert (on Postgres the failure still aborts the caller's transaction), and does nothing for a database other than MS SQL, MySQL, Postgres and Oracle. The remote-login `open` instead of `execsql` runs the same statement.
- SaveList appends its dump to `slist.txt` in the process's working folder.
- - ConvertSDtoRapidSaveInputJSON starts a new 'rowN' object only when the row number changes, so a frame whose first row has the same number as the previous frame's last row adds its fields to the previous frame's row object and leaves its own 'dcN' empty. Deleted rows appear as 'row-1'.
- PushSaveDataToQueue logs a form XML without a usable a31 node (including a missing savemode attribute) and sends nothing.
- CallPEGApproveUsingTaskId leaves DoNotInitPeg set after it runs.
- A popup row whose parent row comes before the previous popup row's parent raises "Improper RowOrder in Sub form".

Intentional parity deviations (ADR 0007), group 2:

- GetValueFromTable builds its SQL from a stored id and, when the company field has a value, a schema name taken from that field value. Both are checked (numeric id, identifier schema) before the query runs; a failed check raises the same "Unable to load. SQL : ..." error the failed query did.
- A failed LoadTrans restores the definition field order. The Pascal left the fields in load order for the next call on the same object.
- LoadTrans and LoadTransForWeb no longer log every loaded field value.

Intentional parity deviations (ADR 0007), group 3:

- GetPrefixFieldValue read the sequence row and then locked it, so two sessions could read the same lastno and save the same number. The row is now read by the locking query (`... for update`).
- GetPrefixFieldValue ran its lock query twice; it runs once.
- SaveImages exited early without restoring AxpImagePath when it had cleared it for a frame without an image path. It is restored.
- Group 4 table, schema and id-column names are checked as identifiers before they are concatenated into delete, cancel and history SQL.
- Values from a form field or a stored row that are concatenated into save SQL as numbers (record ids, generated ids) are checked as numbers; text values are quoted.

Intentional parity deviations (ADR 0007), undefined Pascal behavior made defined:

- GetPRow left its result unset when no record matched. It returns 0.
- DelRowRecWithSdRow read an uninitialized screen row when no map matched. It then moves only the rows after the store data row.
- SetRowRec left the frame and screen row of a new map uninitialized. They are 0.
- StoreTrans and UpdateNonGridRecordId read `AsGrid` and `EncryptValue` of a record with no form field (for example a table id field) and failed. Such a record is treated as not a grid row and not encrypted.
- RefreshAutoGen was called without checking it was assigned. When the form gives none, nothing is refreshed.
- ConvertSDtoRapidSaveInputJSON sorted FieldList without rebuilding each field's DataRows, leaving them pointing at the wrong records. It now calls AfterSort after the sort.
- SaveToHistory dereferenced a missing field definition; it raises "Field <name> is not defined in <transid>". SaveHistoryToDB treats a record with no form field as not a grid row (row 0).
- PrepareHistoryDetails passed uninitialised locals to SaveHistoryToDB for a new transaction; that path does not read them, so 0 is passed.
- LoadIntoDataSet read `ParentRowDefined[n]` past the end of the string when it was shorter than the popup frame list. A missing entry reads as not 't' (the frame stores ParentRecordId).

## uASBPegRestObj.pas

`Services/PegRest/AsbPegRestEngine*.cs` ports TASBPegObj, the PEG REST web service. 51 of its routines are the same code as in uAxPEGActions 1.pas (TASBPegObj is a variant of TAxPEGActions). Those routines run on `AxPegActionsEngine` with the shared `PegActionsContext`. `PegRestContext` adds the fields that only the REST object has. 55 shared routines differ from the uAxPEG/uAxPEGActions copies and 15 exist only here; those are ported in the groups below. Testing is via Postman once the endpoints are wired; no unit tests are written for this file.

| Group | Routines | Status |
| --- | --- | --- |
| 1. Service shell | Create, ConnectToProject, CloseProject, LoadXMLDataFromWS, CreateErrNode, GetMetaData, UpdateStatusInBaseForm, BeforeSendFrame, PublishMessage, ReadRMQServerConfig, ConnectRMQServer, PushMessageToRMQ | Ported; build only |
| 2. Save and amendment (differing copies) | `AsbPegRestEngine.FormSave.cs`: SaveForm, CallValidateAndSave, AcceptAmend, CallPEGApproveUsingTaskId. GetSaveFormPayLoad, DiscardAmend, IsAmendmentProcess, UpdatedRecIDinJSON, GetFieldDataFromDB, GetValue, GetPegStatusIndex, AddRecToAxTaskData, UpdateIntermediateMakeTasksPEGTables, UpdateSkippedTask, GetAxPriorTaskData and PrepareXMLForMail differ only cosmetically (or by `gf.username`, which is `SessionUserName`, set to the request user after the session check) and run on the actions engine | Ported (build only) |
| 3. Task creation and navigation (differing copies) | Run on the actions engine with `PegActionsContext.AsbRestCopy` (set by `AsbPegRestEngine.Create`), which selects the TASBPegObj variants: axrecall is not treated as a return; V2 task inserts submit no usebusinessdatelogic and ignore assigntoflg 7; GetSameGroupedIndexTaskNames / IsSameGroupedIndexTaskExistsAndActive also filter by transid; GetMaxIndexNo orders by indexno only; GetGroupWithPriorIndexNo has no order by; GetNextTaskForAxReturn_New retries without the transid filter; UpdatePEGStatusInAxPegTransTable has no WithDrawn column, uses the form's LastSavedRecordId, writes withdrawal as status 6 and re-raises errors; orphan auto approval runs on a child context. `AsbPegRestEngine.Tasks.cs`: DoAutoForwardForSameUser and DoAutoApprovalForOrphanTasks on a new actions context. The rest (AddRecToAxProcess, AddRecToAxActiveTaskStatus, AddRecToAxActiveTaskParams, EVALProcessSet, GetNextTask*, GetActorFilter, FillDynamicParams, GetMaxSubIndexNo, IsSameIndexTaskExistsAndActive, RegisterAxActiveParams, UpdateWFstatusInPrimaryTable) is identical in effect. The V1 insert and IsPEGV2Process are unreachable (bIsPEGV2 is always true) | Ported (build only) |
| 4. Approve, reject, check | `AsbPegRestEngine.Actions.cs`: AxApprove, AxReject, AxCheck (shared pipeline: validation answers, ConnectToProject, session check, transaction with rollback on error, RMQ publish after commit, CloseProject) and DoBulkAxApprove (TAxPEGActions.DoBulkAxApprove on a new actions context, so bulk approvals use the TAxPEGActions AxApprove). The workflow steps run on the actions engine with the REST variants; the userdata save is the REST SaveForm, AcceptAmend copies the struct flags, auto forward runs on a new context, and V2 auto approval inside the task insert runs TASBPegObj.CallPEGApproveUsingTaskId (new context, errors logged) | Ported (build only) |
| 5. Forward, return, send, withdraw, skip, recall | `AsbPegRestEngine.Actions.cs`: AxForward (own body, no transaction, queued notifications not published) and AxReturn (own body: returnto 0 initiator / 1 prior index / returnleveltask, in a transaction with RMQ publish after commit) share the approve pipeline. AxSend, AxWithdraw, AxSkip and AxRecall validate axpapp / username / password, then run the TAxPEGActions copy on a new actions context (DoAxSend, DoAxWithdraw, DoAxSkip, DoAxRecall); AxSend, AxWithdraw and AxSkip run in a REST transaction (AxSend and AxWithdraw: intentional parity deviation, ADR 0007, so the form save, GenMap posts and task writes roll back together; AxSend's notifications are published after the commit; on PostgreSQL an aborted transaction is detected before the commit and answered as an error), AxRecall in a transaction committed before its notifications are published (`PegActionsContext.HoldQueuedNotifications`) | Ported (build only) |
| 6. Endpoints | `SBPegRestController`: POST `/api/v1/SBPegRest/` GetMetaData, AxApprove, AxReject, AxCheck, AxForward, AxReturn, AxSend, AxWithdraw, AxSkip, AxRecall on `AsbPegRestEngine`. Each takes the Pascal request JSON (`{"<servicecall>":{...}}`) and answers the engine JSON unwrapped (no `ServiceResponse`), status 200 with errors in the body, non-ASCII unescaped as Delphi TJSONObject.ToString; a nil result is `null`. The simplified Approve, Reject, Forward, Return, Skip and Check routes and the DTO GetMetaData are removed; CanInitiate and IsV2Process stay | Ported (build only) |

Open items:

- **Session check rebuilt, not ported (ARM auth):** every route requires the AxAuth bearer token (JWT validated with the `Jwt` settings ARM's AxTstructData uses), and the action routes take the ARM AxPut shape, `{"ARMSessionId": "...", "<servicecall>": {...fields}}` (typed request classes in `Dtos/Request/PegActionRequests.cs`; unlisted fields are passed through). Each route sets `status` itself with the values ARM's `ARMPEG.cs` sends (approved, rejected, checked, forwarded, returned, `checked` for AxSend, skipped; withdrawn and recalled, which ARM never calls, from the 2026-12-04 live fixtures). `AsbCommonObj.FromArmRequestAsync` reads the ARM session hash (Redis key = the ARMSessionId, written by AxAuth at login), fills axpapp, username and password from it, puts its GLOBALVARS / USERVARS at the top level for the form runtime, and rebuilds the legacy `{"<servicecall>":{...}}` request (field keys lowercased). ValidateSessionForMob then checks the session still exists (ARM `Utils.ValidateSession`). `CanInitiate` and `IsV2Process` likewise take `ARMSessionId` instead of `appName` and use the session's `APPNAME` (`IAsbSession.SessionAppNameAsync`), with the same AxPut errors. Intentional parity deviations: the request no longer names axpapp / username / password / seed / s (they come from the ARM session) or status (set by the route); `licCheck` is not evaluated; auth is ARM AxPut's with no logic of AxPeg's own: `[Authorize]` with ARM's JWT setup (missing or invalid token: 401), and `Utils.ValidateSession(ARMSessionId)` through IAxExtend; a missing ARMSessionId answers HTTP 400 `{"result":{"status":false,"messagetype":"Custom","message":"Required fields : 'ARMSessionId' cannot be empty."}}` and an invalid one `{"result":{"messagetype":"Custom","message":"SessionId is not valid"}}`, as AxPut does. TASBCommonObj's API logging (serviceresult, restApiError, restApiResponse) is not ported for the same reason.
- **STOMP client:** StompClient.pas is not in the sources. `StompPublisher` is a minimal STOMP 1.0 client (CONNECT, SEND, DISCONNECT) used by PushMessageToRMQ. Only PushNotification calls PushMessageToRMQ, and no action calls PushNotification.
- **Redis config:** ReadRMQServerConfig reads `axpegrmqconfig` through `IRedisCacheService`. The Pascal's check that the session has a Redis host and password is the Redis service's configuration here.
- **Form runtime for SaveForm:** the REST SaveForm needs `IPegFormRuntime.CheckForAccessAsync` (ASBDataObj.CheckForAccess) and `IPegFormSession.ValidateAndSaveInOwnTransactionAsync` (the REST CallValidateAndSave: own transaction, no InTransaction check, rolled back on failure (ADR 0007), bCallFromAcceptAmend on the final approval of an amendment). `IPegAmendRuntime.AcceptAmendAsync(..., copyStructFlags: true)` copies isPegAttached and IsAmendmentEnabled to the store data first. The form runtime is `ArmFormRuntime`; CheckForAccess is reported as unchecked until uASBDataObj is supplied, and the amendment runtime still throws.
- **CloseProject timing:** the database time (`gf.dbtimetaken`) is not measured and is reported as 0. The REST calls discard this result.

Kept as in the Pascal (behavior, not a fix):

- Responses are parsed with `TEncoding.ASCII`, so characters outside ASCII become '?'. A response that is not valid JSON (for example DataFields with quotes in GetMetaData) is answered as null.
- Validation failures answer `{"status":"failed",...}`, except a missing axpapp, which answers `{"error":{"status":"failed",...}}`; exceptions answer `{"error":{"status":"Failed",...}}`.
- GetMetaData always traces (`trace` is overwritten with 'true').
- UpdateStatusInBaseForm returns at its first line.
- CallValidateAndSave does not roll back when the save fails, and CallPEGApproveUsingTaskId only logs its errors.
- SaveForm does not submit the request data when the user has no save access (the TAxPEGActions copy submits it without saving).
- GetGroupWithPriorIndexNo has no order by in the REST copy, so with several rows of the task it takes whichever the database returns first.
- A REST withdrawal writes status 6 to axpeg_<transid> (the actions copy writes 3 and withdrawn 'T').
- AxApprove takes `trace` from the request; AxReject and AxCheck always trace. The save input carries the request's seed.
- A failed commit is only logged and the call still answers success.
- AxForward queues its task notifications (AddPublishRMQObjToList is true) but never publishes them.
- AxReturn finds the next task by the record key set by SaveForm, so without userdata the key value is ''.
- AxRecall: the TAxPEGActions copy swallowed its errors and returned nil, which TASBPegObj then dereferenced (an access-violation error answer). The port answers the actual error.

## Form runtime on ARM (TStructDef, TEval, TDbCall) - built, not run

`Services/FormRuntime/` implements `IPegFormRuntime` / `IPegFormSession` on the ARM microservice libraries (`D:\dotnet\Arm\ARM-11.4`, referenced read-only through `ArmRoot` in `AxPeg.csproj`; nothing in ARM is changed). It replaces `PendingPegFormRuntime`.

| Pascal piece | Implemented by |
| --- | --- |
| TStructDef | ARM `AxStructDef.StructDef.CreateAsync`, copied into AxPeg's `StructDef` / `PegStructInfo` by `ArmStructDefMapper` |
| TEval / TProfitEval (Evaluate, RegisterVar, GetVarValue) | ARM `AxParserApp.AxParser` |
| Field validation and expressions (CallValidateAndSave) | ARM `AxValidate.Validate` (SubmitValueOnLoad, SubmitValue, ValidateData) |
| TDbCall LoadData / save | the ported `FormDataStore` (LoadTransAsync, StoreTransAsync) on AxPeg's connection |
| ARM session (Utils) | `ArmAxpertRuntime`: application, user, globalvars and uservars from the request (filled from the ARM session by `AsbCommonObj`); database = the IAxExtend connection AxPeg opened |

Open items before parity:
- **Not the Pascal source.** ARM's StructDef, AxParser and Validate are Axpert's own .NET ports; their behavior is not compared with TStructDef / TEval / TDbCall yet. Parity runs decide.
- **CheckForAccess (uASBDataObj) not migrated:** `ArmFormRuntime.CheckForAccessAsync` reports '' (unchecked), which the callers treat as full access, and logs a warning. ARM's own permission model (ARM session roles and dimensions) is not the Axpert one.
- **Value formats:** loaded values go from `FormDataStore` to ARM as stored; client date formats are not converted. To verify with real forms.
- **Save result JSON:** `ASBDataObj.GetJSON` is not in the sources; the session answers `{"result":[{"message":"Saved","recordid":"..."}]}` and `{"error":{"msg":"...","save":"failure"}}`. The actions only log this result.
- **Intentional parity deviation (ADR 0007):** the REST CallValidateAndSave rolls back a failed save instead of leaving partial writes.
- **Intentional parity deviation (ADR 0007): form session without userdata.** The Pascal created dbCall only in SaveForm, so an action without `userdata` ran on a nil dbCall (task params, next-task conditions and field lookups empty; AxActiveTaskParams given the request's record id). The port's form callers raised instead: AxReject / AxCheck / AxReturn failed and rolled back, AxForward failed after its non-transactional writes, and AxSkip swallowed the error and created no next task (found in live runs on PEG TEST, 2026-12-04). `AxPegActionsEngine.EnsureFormSessionAsync` now opens the form session and loads the task's record when no userdata came, saving nothing. ARM always sends `"userdata": {}`, so its calls are unaffected. Verified live: AxReject, AxReturn, AxSkip (level 3 created) and AxForward without userdata.
- **Intentional parity deviation (ADR 0007): control characters in error answers.** `CreateErrNode` escaped only backslashes and quotes, as the Pascal does. Npgsql messages carry line breaks (`... does not exist\n\nPOSITION: 8`), so the error JSON did not parse and the route answered `null` instead of `{"error":...}` (found live on GetMetaData, 2026-12-04, whose `select DataFields from AxProcessDef` fails on devpgbase114: the column does not exist there, for the Pascal query too). `AsbPegRestEngine.CreateErrNode` now also escapes characters below U+0020. Verified live: GetMetaData answers `{"error":{"status":"Failed","msg":"Database query execution failed: 42703: column \"datafields\" does not exist..."}}`.
- **Intentional parity deviation (ADR 0007): AxForward with no task to forward to.** `GetNextTaskForAxForward` reads only V1 `AxProcessDef` and returns the next task at the same index. On a V2 process, or a level with a single task, it finds none, yet AxForward wrote the 'forwarded' AxActiveTaskStatus row (outside any transaction) and created no task, so the record was left with no open task (found in a live run on PEG TEST, 2026-12-05, record 1083550000000). The Pascal never reached this: it set `dbm := nil` first and failed before any write. Both the REST AxForward and `AxPegActionsEngine.AxForwardAsync` now look the target up first and fail with "AxForward: no task to forward to ..." before writing anything. Forward on V2 processes (`approve_forwardto`) is still not supported; needs business-owner input.
- **Open (data integrity, not yet decided): repeat actions on a finished task.** Neither the Pascal REST actions nor the port check whether the task already has an AxActiveTaskStatus row. A second AxApprove on an approved level-2 task (live, 2026-12-04, task 1081330000002) added a second `approved` row, created a duplicate level-3 task and set the finished process back to "in progress". ARM and the Axpert inbox list only open tasks, so they do not send repeats; direct API callers can.
- **PEG on save:** `FormDataStore.AxPeg` is not assigned, so a save from an action logs "AxPEG is not assigned" instead of initiating PEG (initiation is suppressed for actions anyway, except the final approval of an amendment, which still needs uAxAmend).
- **ARMCommon from source:** AxPeg now builds ARMCommon and AxExtend from the ARM checkout instead of the prebuilt `AxExtend/*.dll`, so all ARM libraries share one copy.

## uAxAmend.pas (TAxAmend) - open items

`Services/Peg/AxAmend*.cs` ports TAxAmend: `AxAmend.cs` (SaveAmend, AcceptAmend, DiscardAmend), `AxAmend.Save.cs` (StoreFieldList, UpdateRowPositions, ParseDelRowsXML, EscapeCRLF, StoreParserList, StoreOtherLists, WriteStringList, PushDataIntoAxAmend) and `AxAmend.Restore.cs` (ReStoreData, LoadDataFromAxAmend, LoadFieldValueToStringList, ReStoreFieldList, RestoreParserList, RestoreOtherLists, PrepareNewMaxRowsList, DiscardAmendData). One scoped `AxAmend` serves both seams (`IPegAmendmentStore`, `IPegAmendRuntime`); the TAxAmend fields are request-local in `AxAmendContext`. It runs on the caller's connection and transaction. Built, not run yet.

- **Form session access:** AcceptAmend needs the session's store data, parser and NewMaxRows (`IAxAmendFormSession`, implemented by `ArmFormSession`). The restored row deletes and values are applied to both the store data and the ARM definition, because the save copies the ARM values into the store data.
- **Frame captions:** `StructFrame.Caption` (from ARM `TFrame.Caption`) supplies the dc caption of each stored field.
- **Deleted rows:** `ArmFormSession.SubmitAsync` keeps the request's `<delrows>` node as `FormDataStore.DelRowsNode` (the Pascal read it from ASBDataObj.XMLDoc).
- **AxAmend insert:** the Pascal used AddOrEdit with ' 1=2 ' (always an insert); this inserts directly. AmendedOn is the database's current time (sysdate / getdate() / now()) instead of gf.convertToDBDateTime(getserverdatetime), which is not in the sources. The memo lists are written as memo literals (`FormDataStore.MemoLiteral`), not a bound parameter.
- **Session id:** gf.sessionid is `FormDataStoreSettings.SessionId`; nothing sets it yet, so `usersession` is '' until the host supplies it.
- **Amender as user:** LoadDataFromAxAmend made AmendedBy the session user (gf.Username) for the rest of the request. Here it becomes the store data's UserName and the parser's UserName variable only; later code of the same request (for example the action's status record) keeps the acting user. Needs parity verification.
- **Intentional parity deviations (ADR 0007):** stored lists are read back as text (the Pascal decoded the UTF-8 bytes with the ANSI code page, garbling non-ASCII values); a parser entry without a type is registered as 'c' (the Pascal read past the empty string); a field without a definition counts as visible when the changed flag is set (the Pascal dereferenced nil).
- **Escaped values kept (decided 2026-12-03, keep Pascal parity):** AcceptAmend does not unescape restored values, so values with double quotes, tabs or line breaks are saved with '^^dq', '&#9;' or '<br>', as in the Pascal.
- **Kept as in the Pascal (needs business review):** values containing '~' (field list) or ',' (parser list) split wrongly on restore; ReStoreFieldList takes the frame and auto-value record from the store data at the same index as the stored line, and submits '' to row 1 for each deleted row's field; DiscardAmend returns before deleting, so DiscardAmendData is unreachable (kept under ADR 0012).
- **Not wired yet:** `AxPegInitiate` assigns `FormDataStore.AxPeg` only after the record is saved, so SaveAmend is still not reachable from a save.

