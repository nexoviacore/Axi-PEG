# AxPeg: remaining work

As of 2026-12-14. Sources: [peg-unblock-plan.md](peg-unblock-plan.md), [conversion-matrix.md](conversion-matrix.md), the open GitHub issues, and the end-to-end test runs of 2026-12-04 to 2026-12-06.

## Where it stands

All four Pascal modules are ported. AxPeg runs the PEG task actions end to end on the PEG TEST process against devpgbase114: approve, bulk approve, reject, return (initiator, prior index, named level), send, withdraw, skip and recall pass, and forward fails safely. Nothing has been compared with the legacy Delphi service yet, so no action is ready to take real traffic.

## 1. Decisions needed

| Item | Why it matters | Issue |
| --- | --- | --- |
| **AxTstructData change for PEG start on save (B7).** Built 2026-12-29: AxPut calls AxPeg `AxPegInitiate` after the save. | It changes ARM code, so it needs the manager's OK. | #23 |
| **Forward on V2 processes.** `GetNextTaskForAxForward` reads only V1 `AxProcessDef`, so forward on a V2 level (`approve_forwardto`) always fails "no task to forward to". | Forward is unusable on V2 processes. Needs business-owner input. | #8 |
| **Repeat actions on a finished task.** Neither Pascal nor AxPeg blocks a second approve on an already approved task (creates duplicate next tasks, reopens the process). | Data integrity for direct API callers. | #7 |
| **Returnable / return-to-prior-index flags.** AxPeg accepts a return from a level marked `returnable = F`; only the Axpert UI hides the button. | Confirm the legacy service behaves the same before calling it parity. | #8 |

## 2. Pascal units still to collect

Needed in `PegModulesPascal/` before the related parts can be finished or checked:

- `uASBCommonObj.pas`: licence check, user + password + seed logins, legacy error text (B1)
- The TEval / TProfitEval parser unit (B3): to confirm the ARM `AxParser`-based expression runtime. StructDef (B2) comes from ARM `AxStructDef`; `uStructDef.pas` is not needed
- `uASBDataObj.pas`, `uDbCall.pas` (B4): `CheckForAccess`, exact load / validate / save order
- `uXSMTP.pas`, TPrintDocs (B6): mail. `uPublishToRMQ.pas` is only needed to confirm the notification template column choice
- `uMDMap.pas`, `Gen_id` (uDBManager): map definitions and id generation

## 3. Porting and code work

| Work | Status | Issue |
| --- | --- | --- |
| Port uPublishToRMQ (compare `axpeg_notification` payload with legacy) | Done 2026-12-25 from the legacy logs; new-task notification reached the Axpert bell. `PostNotify*` templates (approve, reject, return) not tested live | #22, #13 |
| Template mail (uXSMTP) | Not sent by AxPeg (decided 2026-12-29): `ARMPEGNotificationWorkerService` passes the notification to Axpert's scripts service, which mails the template. Still to check: that this mail arrives (it was refused once, SendAsDenied) | #22, #13 |
| Port `CheckForAccess` | Form access is unchecked | #18 |
| Verify form runtime value formats and save-result JSON | Built on ARM, not compared | #19 |
| PEG start on save (`AxPegInitiate`, called by AxPut) | Done 2026-12-29, tested live on `pgnty` | #20, #6 |
| SaveAmend from a save (edit held as an amendment) | Done 2026-12-30: AxPut calls `AxPegSaveAmend`; tested live on `pxams`, `amchk`, `gm4s`; needs the manager's OK | #20 |
| Block AxPut edits while a record is under approval | Done 2026-12-30 in ARM `AxTstructData` (`PegEditRule`), tested live on `pgnty`, `pthy`, `pxsrc`, `pxams`; needs the manager's OK | #20 |
| Session check: licence check, password/seed logins, legacy error text | Rebuilt on Redis; parity deviations recorded | #16 |
| Legacy `ASBPegRest.dll/datasnap/rest/TASBPeg` route alias for ARM | Not started | #25 |
| Move CanInitiate / IsV2Process into `AxPegEngine`, remove `AxPegService` | Done 2026-12-15 | #26 |
| Fix `AxPegActionsEngineTests` compile errors | Open (tests are on hold during conversion) | #15 |
| Update the stale summary table in conversion-matrix.md | Open | #27 |
| Persistence slices: transaction lifecycle, sequence/history/outbound, grid/child/tree/image | Pending parity checks | #2, #3, #4 |

## 4. End-to-end tests not run yet

Run the same way as before (Axpert web for records, Postman for AxPeg, `postman/Get-AxSessionId.ps1` for `s`):

- Approve to a chosen next task, and processes that branch on If/Else conditions
- AxCheck (needs a process with a Check level)
- Amendments: save, accept, discard, return, check
- Resubmit after a return (bulk1 / bulk2 records are ready for it)
- Notifications: the approve, reject and return templates (`PostNotify*`), and mail. New-task notification to the Axpert bell passed on 2026-12-25
- Return to a named Make level (only an Approve level was named)
- Bulk approve with a task that belongs to another user in the list
- Why bulk approve of two tasks took 27 s

## 5. Parity with the legacy service (B8)

Required before switching any action to AxPeg:

1. A non-production copy of the Axpert database with test process definitions.
2. The URL of the legacy PEG REST service on that copy.
3. Sanitized fixtures per action, run through `Parity/PublicContractParityHarness.cs`, comparing responses, database changes and captured messages.

Open questions to settle in those runs: the banner text after return to prior index / named level ("Make ... returned by admin"), the empty username on the `transferred` row, and AxRecall reading `statustext` (the Postman request sends `comments`).

Issues: #24, #1, #12, #14.

## 6. Housekeeping

- Push commit `86e8907` (AxForward fix) on `feat/peg-engine-port`.
- Commit `postman/Get-AxSessionId.ps1`.
- Fix the Postman "AxRecall" request to send `statustext` instead of `comments`.
- Revert admin's reporting manager in devpgbase114 to Navin1 once testing is done (changed to salmansheriff9944 for the tests).
- Close or update issues the work has overtaken: #10 (withdraw/skip/recall run end to end), #16 (session check built), and the "no endpoint calls the actions yet" row in conversion-matrix.md.
