# AxPeg milestones

As of 2026-12-17. Built from the AxPeg git history (79 commits since 2026-06-16), `docs/migration/*`, `docs/review/*` and the earlier AxPeg working sessions.

**Goal:** AxPeg replaces the legacy Delphi PEG service (`uStoredata 2.pas`, `uAxPEG 1.pas`, `uAxPEGActions 1.pas`, `uASBPegRestObj.pas`, `uAxAmend.pas`), runs every PEG action under ARM, matches legacy behaviour, and takes real traffic.

## Summary

| # | Milestone | Dates | Status |
|---|---|---|---|
| M1 | Project bootstrap and first conversion | 2026-06-16 → 07-27 | ✅ Done |
| M2 | Parity harness and transactional fixes | 2026-09-07 | ✅ Done |
| M3 | REST helpers, metadata and FormDataStore persistence | 2026-09-21 → 09-22 | ✅ Done |
| M4 | Full Pascal port, module by module | 2026-12-02 → 12-03 | ✅ Done |
| M5 | Runtime on ARM (form runtime, session, ids) | 2026-12-03 | ✅ Done |
| M6 | First live end-to-end run on devpgbase114 | 2026-12-03 → 12-05 | ✅ Done |
| M7 | Migration docs and review status | 2026-12-14 → 12-16 | ✅ Done |
| M8 | ARM AxPut auth and payload | 2026-12-16 → 12-17 | ✅ Done (PR #28), not re-tested live |
| M9 | Re-verify under ARM auth | | ⏳ Next |
| M10 | Close the untested actions | | ⏳ |
| M11 | Business decisions | | ⏳ Waiting on owners |
| M12 | Save path and amendments end to end | | ⏳ Blocked by M11 |
| M13 | Notifications (RabbitMQ + SMTP) | | ⏳ RabbitMQ and bell done 2026-12-25, mail through AxMessageHub implemented 2026-12-26, first real mail sent |
| M14 | ARM parity and cleanup | | ⏳ |
| M15 | Parity with legacy | | ⏳ |
| M16 | Release | | ⏳ |

---

## Completed

### M1. Project bootstrap and first conversion (2026-06-16 → 07-27) ✅

- .NET 8 Web API created from the Pascal modules; first parallel migration of logic and actions
- Helpers from `uASBPegRestObj.pas` converted; routes prefixed `api/v1`
- `CheckAxProcessDefAsync` implemented; first integration tests for `SBPegRestController`
- README and agent skills setup

### M2. Parity harness and transactional fixes (2026-09-07) ✅

- CanInitiate contract parity harness (`Parity/PublicContractParityHarness.cs`) and tests
- FormDataStore: transactional sequence / prefix allocation, outbound defaults, history numbering, portable timestamps
- Actions: transactional task status changes, atomic grouped skip, SQL literal escaping, status kept on notification failure
- Initiation: transactional same-index task creation

### M3. REST helpers, metadata and FormDataStore persistence (2026-09-21 → 09-22) ✅

- JSON compatibility helpers, JSON-to-XML transaction conversion, legacy SaveForm payload
- PEG metadata lookup (GetMetaData); workflow user email resolution
- FormDataStore: transactional field persistence, cancellation, post-save field state, primary transaction load
- Grouped task skip endpoint; transactional AxCheck

### M4. Full Pascal port, module by module (2026-12-02 → 12-03) ✅

- `uAxPEG 1.pas` → `AxPegEngine` (TAxPEG)
- `uAxPEGActions 1.pas` → `AxPegActionsEngine` (TAxPEGActions)
- `uStoredata 2.pas` → `FormDataStore` in 6 groups: field/row store, load, save, delete/cancel/history, outbound/site sync, PEG calls
- `uASBPegRestObj.pas` → `AsbPegRestEngine` in 6 groups: shell, save + amendment, task creation/navigation, approve/reject/check/bulk, forward/return/send/withdraw/skip/recall, endpoints
- `uAxAmend.pas` → `AxAmend` (SaveAmend, AcceptAmend, DiscardAmend)
- Superseded partial-port services removed

### M5. Runtime on ARM (2026-12-03) ✅

- Form runtime backed by ARM `AxStructDef`, `AxParser` and `Validate` (`ArmFormRuntime`)
- Session check against Axpert logged-in users in Redis
- Record ids from the Axpert record-id sequence; PEG V2 check against `axprocessdefv2`
- Logging fixes; Postman collection and local environment added

### M6. First live end-to-end run on devpgbase114 (2026-12-03 → 12-05) ✅

- **Passed live:** AxApprove (2 levels), bulk approve, AxReject, AxReturn (initiator / prior index / named level), AxSend, AxWithdraw, AxSkip, AxRecall
- **Amendments passed live:** AxApprove with AcceptAmend, AxReject with DiscardAmend
- **Fixes found by the run:** form session opened when an action has no userdata; control characters escaped in error answers; AxForward fails before writing when there is no forward target
- PEG notifications published to RabbitMQ through ARM's ARMPushToQueue (record id fix included)

### M7. Migration docs and review status (2026-12-14 → 12-16) ✅

- `conversion-matrix.md`, `pascal-to-dotnet-file-map.md`, `peg-unblock-plan.md`, `remaining-work.md`, `review-status-2026-12-15.md`, review points
- GitHub issues updated (#16 closed; #7–#10, #21 progress notes)
- `global.json` pins SDK 8 (SDK 11 broke the build)

### M8. ARM AxPut auth and payload (2026-12-16 → 12-17) ✅

- Every route requires the AxAuth bearer token; action routes take `{"ARMSessionId": "...", "<servicecall>": {...}}`
- Typed request DTOs (`Dtos/Request/PegActionRequests.cs`); status values match ARM's `ARMPEG.cs`
- CanInitiate / IsV2Process take `ARMSessionId`
- ARM-style trace files (`GetTrace`), accepting `"trace": "true"` or `"Trace": true`
- Postman: AxAuth Signin for salmansheriff001, salmansheriff9944, admin (seed `123456`)
- Merged as PR #28 (`feat-payload-change`)

---

## Remaining

### M9. Re-verify under ARM auth

Every earlier live pass was on the old session check. Prove nothing broke.

- [ ] Get sessions for salmansheriff001, salmansheriff9944, admin (AxAuth Signin)
- [ ] Re-run in Postman: AxApprove (2 levels), bulk approve, AxReject, AxReturn (0 / 1 / named level), AxSend, AxWithdraw, AxSkip, AxRecall
- [ ] Re-run amendment AxApprove and AxReject (needs fresh amendments saved in Axpert)
- [ ] Confirm the trace link comes back
- [ ] Fix Postman AxRecall to send `statustext` instead of `comments`
- [ ] Commit the Postman collection/session changes

**Done when:** every action above passes with ARM sessions, DB rows checked, results noted in `docs/review/`.

### M10. Close the untested actions

- [ ] **AxForward success:** V1 process with two tasks at the same index (salmansheriff001 → salmansheriff9944 forwards → admin)
- [ ] **AxCheck:** process with a Check level
- [ ] Amendment AxReturn and AxCheck
- [ ] Approve to a chosen next task; If/Else branching processes
- [ ] Resubmit after return; return to a named Make level
- [ ] Bulk approve with a task owned by another user; investigate the 27 s bulk approve

**Done when:** `review-points.md` "Pending" list is empty for actions.

### M11. Business decisions (need owner sign-off)

- [ ] **B7: who saves forms / starts PEG** (A: legacy Axpert keeps saving, B: AxPeg takes over) — #23
- [ ] **Forward on V2** (`approve_forwardto`): support or reject — #8
- [ ] **Repeat action on finished task**: block or keep Pascal behaviour — #7
- [ ] **Returnable flag**: enforce in API or UI only — #8

**Done when:** each decision recorded as an ADR and reflected in the code.

### M12. Save path and amendments end to end

Depends on M11 (B7).

- [ ] Assign `FormDataStore.AxPeg` in the form runtime (PEG start on save) — #20
- [ ] Wire PEG V2 engine into save — #6
- [ ] SaveAmend reachable from a form save
- [ ] Wire `FetchAmendForLoadData` / `IsPegTaskInitiated` on record load
- [ ] Port `CheckForAccess` (needs `uASBDataObj.pas`) — #18
- [ ] Verify form runtime value formats and save-result JSON — #19

**Done when:** create record → amend → approve/reject runs entirely through AxPeg/ARM.

### M13. Notifications (RabbitMQ + SMTP)

- [x] Compare `axpeg_notification` payload with a legacy message — #22, #13 (2026-12-25: `scriptsapi` payload from the legacy logs)
- [x] Run `ARMPEGNotificationWorkerService` and confirm `scriptsapi` delivery + Axpert bell (2026-12-25, new-task notification; needs the application variable `AxSignalRapiURL`)
- [ ] Test the `PostNotify`, `PostNotify_reject` and `PostNotify_return` templates live
- [x] **Mail:** `PublishToRMQ.SendMailAsync` queues the mail for OTPService, which sends it through AxMessageHub instead of uXSMTP (`AxPegMail:QueueName`; SMTP from the app's `EmailSettings`)
  - [ ] Attachments, and cc/bcc fields (AxMessageHub has neither: cc goes in To, bcc as separate mails). HTML body works
  - [x] Catch send errors (logged; the action still succeeds)
  - [x] One configured sender for all mail (`EmailPassword` is not used)
  - [x] Real mail from an action (2026-12-26: AxApprove on NT-RCL-1, accepted by the mail server)
  - [ ] Real mail through the queue (`axpeg_email`)
  - [ ] Stop Axpert's scripts service from also mailing the same template, or recipients may get two mails
- [ ] Confirm against `uXSMTP.pas` behaviour once the unit is supplied

**Done when:** an action with email enabled delivers the mail and the RMQ notification, matching legacy.

### M14. ARM parity and cleanup

- [x] ~~Licence check, password/seed logins~~: not needed in AxPeg. AxAuth does both at login (`AxAuth/Service/LoginService.cs`: seed + MD5 password check, ALC licence check via `ALCClient.CallALCFromLoginAPI`), and AxPeg only accepts AxAuth-issued sessions. Close #16 on that basis.
- [ ] Legacy error text: AxPeg answers ARM's errors; confirm callers don't depend on the legacy wording
- [ ] Legacy route alias `ASBPegRest.dll/datasnap/rest/TASBPeg` for ARM callers — #25
- [ ] Move CanInitiate / IsV2Process into `AxPegEngine`, remove `AxPegService` (merge `pending-port` #26 commit `2a9b0a6`)
- [ ] Persistence slices parity: transaction lifecycle, sequence/history/outbound, grid/child/tree/image — #2, #3, #4
- [ ] Update stale docs (conversion-matrix summary #27, review-points.md)

**Done when:** no open parity deviation without an ADR.

### M15. Parity with legacy (B8)

- [ ] Non-production Axpert DB copy with test process definitions
- [ ] Legacy PEG REST URL on that copy
- [ ] Sanitized fixtures per action through `Parity/PublicContractParityHarness.cs` (response + DB changes + messages)
- [ ] Settle: return banner text, empty username on `transferred` row, AxRecall `statustext`

**Done when:** every action matches legacy, or each difference is an accepted ADR. — #24, #1, #12, #14

### M16. Release

- [ ] Publish config: absolute Serilog path, IIS app pool write access to `Logs/`
- [ ] Trace files expose password hashes / mail password: restrict `GetTrace` access
- [ ] Revert test data (admin's reporting manager back to Navin1 in devpgbase114)
- [ ] Do not ship the local AxAuth change that skips the licence check for `devpg*` apps (`LoginService.cs`, uncommitted)
- [ ] Merge `feat/AxPeg-integration` → `main`, switch ARM PEG calls to AxPeg one action at a time

**Done when:** AxPeg is serving production PEG traffic with legacy as fallback.

---

## Pascal units still needed

`uASBDataObj.pas` + `uDbCall.pas` (M12), `uPublishToRMQ.pas` + `uXSMTP.pas` + TPrintDocs (M13), `uStructDef.pas` + TEval unit (M12 verification), `uMDMap.pas` + `Gen_id` (M14).

## Order

M9 → M10 → M11 (start early, it's waiting on people) → M12 → M13 → M14 → M15 → M16. M13 SMTP work can run in parallel with M10.
