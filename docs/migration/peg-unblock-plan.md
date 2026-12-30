# Plan: making PEG work in AxPeg

All four Pascal modules are ported (see [pascal-to-dotnet-file-map.md](pascal-to-dotnet-file-map.md)), but AxPeg cannot run a real workflow yet. This file lists each blocker, what it stops, and the fix. Work them in the order given: each one unblocks the next.

## Blockers at a glance

| # | Blocker | What it stops | Needs | Size |
| --- | --- | --- | --- | --- |
| B1 | Session check (`IAsbSession`) | Every REST call | ✅ Built as `AsbCommonObj` on Axpert's logged-in users in Redis (checked against a live login) | Done* |
| B2 | Form definition (`TStructDef`) | Every action that loads or saves a form | ✅ Built on ARM `AxStructDef` (not run yet) | Done* |
| B3 | Expression parser (`TEval`) | Expressions in forms and process definitions | ✅ Built on ARM `AxParser` (not run yet) | Done* |
| B4 | Form session (`TASBDataObj`, `TDbCall`) | Saving userdata in every action; SaveForm | ✅ Built on ARM `Validate` + ported `FormDataStore` (not run yet); CheckForAccess still needs `uASBDataObj.pas` | Done* |
| B5 | Amendments (`uAxAmend`) | AcceptAmend, DiscardAmend, SaveAmend | ✅ Ported as `AxAmend` (not run yet) | Done* |
| B6 | RabbitMQ (working) and mail (open) | Mail (actions still succeed without it) | `uPublishToRMQ.pas`, `uXSMTP.pas` | M |
| B7 | PEG start on save | Starting a new process from AxPeg | Manager's OK for the AxTstructData change | Built 2026-12-29 |
| B8 | Parity environment | Proving any of it matches the legacy service | Legacy service URL, a non-production DB copy | Setup |

---

## B1. Session check — done (rebuilt, not ported)

**Today (2026-12-16, ARM auth):** `AsbCommonObj` (`Services/PegRest/AsbCommonObj.cs`) implements `IAsbSession`: every route requires the AxAuth bearer token (JWT validated with the `Jwt` settings ARM's AxTstructData uses), and the action routes take the ARM AxPut shape, `{"ARMSessionId": "...", "<servicecall>": {...fields}}` (typed request classes in `Dtos/Request/PegActionRequests.cs`; unlisted fields are passed through). Each route sets `status` itself with the values ARM's `ARMPEG.cs` sends (approved, rejected, checked, forwarded, returned, `checked` for AxSend, skipped; withdrawn and recalled, which ARM never calls, from the 2026-12-04 live fixtures). `AsbCommonObj.FromArmRequestAsync` reads the ARM session hash (Redis key = the ARMSessionId, written by AxAuth at login), fills axpapp, username and password from it, puts its GLOBALVARS / USERVARS at the top level for the form runtime, and rebuilds the legacy `{"<servicecall>":{...}}` request (field keys lowercased). ValidateSessionForMob then checks the session still exists (ARM `Utils.ValidateSession`). `CanInitiate` and `IsV2Process` also take `ARMSessionId` instead of `appName`. No auth logic of AxPeg's own: token and session are checked exactly as ARM's AxPut does, with its error answers (HTTP 400).

**Checked:** build only. The earlier live check (2026-12-04) was against the old `s` / axloggedUser check, which is gone; re-run the Postman collection with `ARMSessionId` and `armToken` from `postman/Get-ArmSession.ps1`.

**Still open (needs `uASBCommonObj.pas`):** the licence check (`licCheck`), user + password + seed logins, and the legacy error text (AxPeg now answers ARM's). Recorded as intentional parity deviations in [conversion-matrix.md](conversion-matrix.md).

---

\* Done = implemented and building; not yet run against a database or compared with the legacy service. See "Form runtime on ARM" in [conversion-matrix.md](conversion-matrix.md).

## B2. Form definition (TStructDef) — blocks form load and save

**Status (2026-12-03):** implemented in `Services/FormRuntime/` on ARM's `AxStructDef.StructDef` (ARM-11.4, read-only). The plan below is kept for reference.

**Today:** `Services/Storage/StructDef.cs` is a shape rebuilt from how `uStoredata 2.pas` uses it, but nothing fills it from the database. `IPegFormRuntime.LoadStructAsync` throws.

**Fix:**
1. ~~Get `uStructDef.pas`~~ (not needed: ARM `AxStructDef` provides it) (or document the Axpert metadata tables it reads: fields, frames/DCs, grids, auto-gen, table names).
2. Add a `StructDefLoader` that reads a transid's definition from those tables into `StructDef`, keeping the Oracle and Postgres SQL.
3. Implement `IPegFormRuntime.LoadStructAsync` with it (fills `PegStructInfo`: isPegAttached, IsAmendmentEnabled and so on).

**Done when:** `LoadStructAsync(transid)` returns the full field list for a real form.

---

## B3. Expression parser (TEval) — blocks expressions

**Status (2026-12-03):** implemented on ARM's `AxParserApp.AxParser`.

**Today:** the ported code calls `Evaluate`, `GetVarValue`, `RegisterVar` on `IPegFormSession` and takes `EvalExpr` callbacks in `AxPegEngine`. Nothing implements them.

**Why it matters:** process conditions, dynamic task parameters, validation and computed fields all run through the parser. Without it, PEG cannot pick the next task correctly.

**Fix:**
1. Get the TEval / TProfitEval source (preferred), and port the functions Axpert forms actually use.
2. If no source: build the parser from Axpert's expression documentation, and list every function the target forms and process definitions use (`SELECT` over the expression columns) so coverage can be checked.

**Done when:** every expression used by the test process definitions evaluates to the same value as in the legacy service.

---

## B4. Form session (TASBDataObj / TDbCall) — blocks saving userdata

**Status (2026-12-03):** implemented by `ArmFormSession` (ARM `Validate` + ported `FormDataStore`). Still open: `CheckForAccess` (reported as unchecked), the GetJSON result format, value-format checks.

**Live run (2026-12-04, PEG TEST, through the Postman collection):** AxApprove (both levels), AxReject, AxReturn, AxSend, AxWithdraw, AxSkip and AxRecall work end to end. Actions without `userdata` used to fail for want of a form session; `EnsureFormSessionAsync` now opens one (intentional parity deviation, see conversion-matrix.md). AxForward on a level with a single task creates no next task, as in the Pascal ("Only one index found").

**Today:** every action (AxApprove, AxReject, AxForward, AxSend, SaveForm, ...) loads the form, submits the user's values and validates and saves before it writes the task status. `PendingPegFormRuntime` throws at that point, so no action writes anything.

**Fix:** implement `IPegFormRuntime` / `IPegFormSession` (`Services/Peg/Actions/IPegFormRuntime.cs`) on the ported `FormDataStore`:

| Method | Built on |
| --- | --- |
| `CreateSessionAsync` | new `FormDataStore` + `StructDef` from B2 |
| `LoadDataAsync` | `FormDataStore.LoadTrans` |
| `SubmitAsync` | parse the transaction XML into `FormDataStore.SubmitValue` (RemoveDeletedWebRowsFromStoreDate, SubmitClientValuesToSDForPEG) |
| `ValidateAndSaveAsync`, `ValidateAndSaveInOwnTransactionAsync` | validation (needs B3) + `FormDataStore` save + `GetJSON` result |
| `CheckForAccessAsync` | user's form access rights (from `uASBDataObj.pas`) |
| `GetFieldValue` | `FormDataStore.GetFieldValue` |
| `Evaluate`, `GetVarValue`, `RegisterVar` | parser from B3 |

Needs `uASBDataObj.pas` and `uDbCall.pas` for the exact load, validate and save order.

**Done when:** AxApprove on a test task saves the userdata, records the status and creates the next task, matching the legacy database changes.

---

## B5. Amendments (uAxAmend) — blocks amendment flows only

**Today:** ported as `AxAmend` (`Services/Peg/AxAmend*.cs`) and registered for both `IPegAmendRuntime` and `IPegAmendmentStore`; the Pending stubs remain only for the tests. Open items are in conversion-matrix.md ("uAxAmend.pas - open items"): the host must supply gf.sessionid, and SaveAmend is still not reachable from a save (AxPut saves the edit itself).

**Done when:** a form with amendment enabled can be amended, approved and discarded.

---

## B6. RabbitMQ and mail — not blocking; RabbitMQ works, AxPeg mail is still open

**Today:** RabbitMQ goes through `PublishToRMQ` → ARM's ARMPushToQueue (transport verified against the Docker RabbitMQ on 2026-12-04). The notification payload (queue `axpeg_notification`, `scriptsapi` body with `notifytemplate`) follows the legacy trace logs, because `uPublishToRMQ.pas` is missing. On 2026-12-25 a new-task notification went from AxApprove through `ARMPEGNotificationWorkerService` to the Axpert popup and bell. This needs a template on the task and the application variable `AxSignalRapiURL`. AxPeg's own mail still only logs and returns `''`. Actions still complete.

**Fix:** port `uXSMTP.pas` (mail build, attachments via TPrintDocs). Send through the existing `Lib/RabbitMQPublisher` / `Lib/EmailService`, pointed at non-production infrastructure for testing (ADR 0010). No outbox or retries (ADR 0011).

**Done when:** the captured messages and mails match the legacy ones for the same action. Still open: test the `PostNotify`, `PostNotify_reject` and `PostNotify_return` templates live, and port uXSMTP. Outside AxPeg, the email that Axpert sends for a template was refused by the mail server (SendAsDenied: the sender may not send as the user's address).

---

## B7. PEG start on save — built 2026-12-29

**Decided:** ARM AxPut saves the form and commits, then calls AxPeg `AxPegInitiate`, which loads the record and runs `CheckAxProcessDef`. It starts new records and resumes returned, recalled or withdrawn ones. If PEG fails, the record stays saved and AxPut answers `pegstatus: failed`.

- **Intentional parity deviations:** PEG runs after the save, not in its transaction; and `isPegAttached` / amendment are read from the active process definitions, because the form's `peg` attribute is often false on forms that have a process (31 of 43 in devpgbase114).
- **Edits under approval (2026-12-30):** AxPut refuses to edit a record that Axpert opens read-only because of PEG. An edit on an amendment form is held for approval through `AxPegSaveAmend`.
- **Not included:** the other save paths (`ARMCachedSaveWorkerService`).

The options considered before the decision:

**Today:** a process starts when a form is saved (`FormDataStore` save → `AxPegEngine` PegInit). AxPeg has no form-save endpoint, and the V2 engine is not hooked into the `FormDataStore` save path, so AxPeg can only act on tasks that the legacy Axpert save already created.

**Decide:**
- **Option A:** legacy Axpert keeps saving forms and starting processes; AxPeg only serves the task actions. Smallest step, works once B1–B4 are done.
- **Option B:** AxPeg takes over the form save too. Hook `AxPegEngine` into `FormDataStore` save (`FormDataStore.Peg.cs`) and add a save endpoint. Needs B2–B4.

---

## B8. Parity environment — needed before any real traffic

**Fix:**
1. A non-production copy of the Axpert database with test process definitions.
2. The URL of the legacy PEG REST service on that database.
3. Sanitized fixtures (request + starting data) per action; run them through `Parity/PublicContractParityHarness.cs` and compare responses, database changes and captured messages.

**Done when:** each action passes its fixtures; then switch that action to AxPeg (keeping the legacy path for rollback).

---

## Suggested order

1. **B1** done with the ARM session check (ARMSessionId + bearer token); compare it with `ValidateSessionForMob` when `uASBCommonObj.pas` arrives.
2. **B7** built (AxPut calls `AxPegInitiate`).
3. **B2 → B3 → B4**: the form runtime. This is the main work and unblocks every action.
4. **B5** amendments.
5. **B6** notifications.
6. **B8** parity runs, action by action.

## Pascal units to collect

Add these to `PegModulesPascal/`:

- `uASBCommonObj.pas` (B1: to confirm the licence check, password/seed logins and the error text)
- ~~`uStructDef.pas` (B2)~~ not needed: StructDef comes from ARM `AxStructDef`
- The TEval / TProfitEval parser unit (B3)
- `uASBDataObj.pas`, `uDbCall.pas` (B4)
- ~~`uAxAmend.pas` (B5)~~ received and ported
- `uPublishToRMQ.pas`, `uXSMTP.pas`, TPrintDocs (B6)
