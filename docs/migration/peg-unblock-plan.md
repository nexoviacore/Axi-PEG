# Plan: making PEG work in AxPeg

All four Pascal modules are ported (see [pascal-to-dotnet-file-map.md](pascal-to-dotnet-file-map.md)), but AxPeg cannot run a real workflow yet. This file lists each blocker, what it stops, and the fix. Work them in the order given: each one unblocks the next.

## Blockers at a glance

| # | Blocker | What it stops | Needs | Size |
| --- | --- | --- | --- | --- |
| B1 | Session check (`IAsbSession`) | Every REST call | `uASBCommonObj.pas`, or a decision to use `AxExtend.ValidateSession` | S |
| B2 | Form definition (`TStructDef`) | Every action that loads or saves a form | ✅ Built on ARM `AxStructDef` (not run yet) | Done* |
| B3 | Expression parser (`TEval`) | Expressions in forms and process definitions | ✅ Built on ARM `AxParser` (not run yet) | Done* |
| B4 | Form session (`TASBDataObj`, `TDbCall`) | Saving userdata in every action; SaveForm | ✅ Built on ARM `Validate` + ported `StoreData` (not run yet); CheckForAccess still needs `uASBDataObj.pas` | Done* |
| B5 | Amendments (`uAxAmend`) | AcceptAmend, DiscardAmend, SaveAmend | ✅ Ported as `AxAmend` (not run yet) | Done* |
| B6 | RabbitMQ and mail | Notifications (actions still succeed without them) | `uPublishToRMQ.pas`, `uXSMTP.pas` | M |
| B7 | PEG start on save | Starting a new process from AxPeg | A decision on who saves the form | Decision |
| B8 | Parity environment | Proving any of it matches the legacy service | Legacy service URL, a non-production DB copy | Setup |

---

## B1. Session check — blocks every REST call

**Today:** each REST action calls `IAsbSession.ValidateSessionForMobAsync` first. `PendingAsbSession` (`Services/PegRest/PegRestCollaborators.cs`) refuses, so every call answers `{"error":{"status":"Failed","msg":"The Axpert session check ... has not been migrated."}}`.

**What the Pascal does:** `TASBCommonObj.ValidateSessionForMob` checks the user, password and seed from the request (and the licence when `licCheck` is set) and returns `''` or `{"error":"..."}`.

**Fix options:**
1. **Port `uASBCommonObj.pas`** (preferred). Add it to `PegModulesPascal/`; port `ValidateSessionForMob` into an `AsbSession` class and register it instead of `PendingAsbSession`.
2. **Use `AxExtend.ValidateSession(sessionId)`.** `AxExtend.dll` (and `ARMCommon.dll`) already have `ValidateSession` / `GetSessionData`. They check an ARM session id, not user + password + seed, so this changes the request contract; it needs a decision and must be recorded as an intentional parity deviation.
3. **Development-only bypass** (to start testing now). An `IAsbSession` that accepts the request user, registered only when `ASPNETCORE_ENVIRONMENT=Development`. Never for production.

**Done when:** `GetMetaData` and the read-only parts of the actions answer real data in Postman.

---

\* Done = implemented and building; not yet run against a database or compared with the legacy service. See "Form runtime on ARM" in [conversion-matrix.md](conversion-matrix.md).

## B2. Form definition (TStructDef) — blocks form load and save

**Status (2026-12-03):** implemented in `Services/FormRuntime/` on ARM's `AxStructDef.StructDef` (ARM-11.4, read-only). The plan below is kept for reference.

**Today:** `Services/Storage/StructDef.cs` is a shape rebuilt from how `uStoredata 2.pas` uses it, but nothing fills it from the database. `IPegFormRuntime.LoadStructAsync` throws.

**Fix:**
1. Get `uStructDef.pas` (or document the Axpert metadata tables it reads: fields, frames/DCs, grids, auto-gen, table names).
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

**Status (2026-12-03):** implemented by `ArmFormSession` (ARM `Validate` + ported `StoreData`). Still open: `CheckForAccess` (reported as unchecked), the GetJSON result format, value-format checks.

**Today:** every action (AxApprove, AxReject, AxForward, AxSend, SaveForm, ...) loads the form, submits the user's values and validates and saves before it writes the task status. `PendingPegFormRuntime` throws at that point, so no action writes anything.

**Fix:** implement `IPegFormRuntime` / `IPegFormSession` (`Services/Peg/Actions/IPegFormRuntime.cs`) on the ported `StoreData`:

| Method | Built on |
| --- | --- |
| `CreateSessionAsync` | new `StoreData` + `StructDef` from B2 |
| `LoadDataAsync` | `StoreData.LoadTrans` |
| `SubmitAsync` | parse the transaction XML into `StoreData.SubmitValue` (RemoveDeletedWebRowsFromStoreDate, SubmitClientValuesToSDForPEG) |
| `ValidateAndSaveAsync`, `ValidateAndSaveInOwnTransactionAsync` | validation (needs B3) + `StoreData` save + `GetJSON` result |
| `CheckForAccessAsync` | user's form access rights (from `uASBDataObj.pas`) |
| `GetFieldValue` | `StoreData.GetFieldValue` |
| `Evaluate`, `GetVarValue`, `RegisterVar` | parser from B3 |

Needs `uASBDataObj.pas` and `uDbCall.pas` for the exact load, validate and save order.

**Done when:** AxApprove on a test task saves the userdata, records the status and creates the next task, matching the legacy database changes.

---

## B5. Amendments (uAxAmend) — blocks amendment flows only

**Today:** ported as `AxAmend` (`Services/Peg/AxAmend*.cs`) and registered for both `IPegAmendRuntime` and `IPegAmendmentStore`; the Pending stubs remain only for the tests. Open items are in conversion-matrix.md ("uAxAmend.pas - open items"): the host must supply gf.sessionid, and SaveAmend is reachable only once B7 assigns `StoreData.AxPeg`.

**Done when:** a form with amendment enabled can be amended, approved and discarded.

---

## B6. RabbitMQ and mail — not blocking, but no notifications go out

**Today:** `PendingPegActionsMessaging` and `PendingPegNotificationPublisher` only log; mail returns `''`. Actions still complete.

**Fix:** port `uPublishToRMQ.pas` (message format, queue names) and `uXSMTP.pas` (mail build, attachments via TPrintDocs). Send through the existing `Lib/RabbitMQPublisher` / `Lib/EmailService`, pointed at non-production infrastructure for testing (ADR 0010). No outbox or retries (ADR 0011).

**Done when:** the captured messages and mails match the legacy ones for the same action.

---

## B7. PEG start on save — needs a decision

**Today:** a process starts when a form is saved (`StoreData` save → `AxPegEngine` PegInit). AxPeg has no form-save endpoint, and the V2 engine is not hooked into the `StoreData` save path, so AxPeg can only act on tasks that the legacy Axpert save already created.

**Decide:**
- **Option A:** legacy Axpert keeps saving forms and starting processes; AxPeg only serves the task actions. Smallest step, works once B1–B4 are done.
- **Option B:** AxPeg takes over the form save too. Hook `AxPegEngine` into `StoreData` save (`StoreData.Peg.cs`) and add a save endpoint. Needs B2–B4.

---

## B8. Parity environment — needed before any real traffic

**Fix:**
1. A non-production copy of the Axpert database with test process definitions.
2. The URL of the legacy PEG REST service on that database.
3. Sanitized fixtures (request + starting data) per action; run them through `Parity/PublicContractParityHarness.cs` and compare responses, database changes and captured messages.

**Done when:** each action passes its fixtures; then switch that action to AxPeg (keeping the legacy path for rollback).

---

## Suggested order

1. **B1** with the Development-only bypass, so testing can start now; replace it with the real port when `uASBCommonObj.pas` arrives.
2. **B7** decision (Option A recommended to start).
3. **B2 → B3 → B4**: the form runtime. This is the main work and unblocks every action.
4. **B5** amendments.
5. **B6** notifications.
6. **B8** parity runs, action by action.

## Pascal units to collect

Add these to `PegModulesPascal/`:

- `uASBCommonObj.pas` (B1)
- `uStructDef.pas` (B2)
- The TEval / TProfitEval parser unit (B3)
- `uASBDataObj.pas`, `uDbCall.pas` (B4)
- ~~`uAxAmend.pas` (B5)~~ received and ported
- `uPublishToRMQ.pas`, `uXSMTP.pas`, TPrintDocs (B6)
