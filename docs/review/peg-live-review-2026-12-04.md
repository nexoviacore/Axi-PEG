# AxPeg PEG live review — 2026-12-04

Steps followed on 2026-12-04 to check AxPeg (the .NET port of the legacy ASBPegRest PEG service) against the live Axpert dev environment, what each step showed, the bug found and fixed, and what is still open. Every step can be repeated for the review.

- Axpert web: `http://localhost/Axpert11.4_DEV/aspx/signin.aspx`, project **devpgbase114**
- AxPeg: `http://localhost:5012` (routes under `/api/v1/SBPegRest`)
- Postman collection: `AxPeg/postman/AxPeg.postman_collection.json`, environment `AxPeg/postman/AxPeg.local.postman_environment.json`
- Users: **salmansheriff9944** (initiator) and **admin** (approver). Passwords are not written here.

---

## 1. Inventory: PEG scenarios in Axpert vs. the Postman collection

1. Signed in to Axpert as admin and opened **Active List** (the PEG inbox, `ProcessFlowTemplate.html`). The inbox offers Bulk Approve, Timeline, filters and read/unread.
2. Read the form script (`Js/tstruct.min.js`) to list the PEG buttons on a task: **Approve, Reject, Return, Check, Approve & Forward / Review & Forward, ReCall, Withdraw**, plus the amendment versions (AmdApproveWS, AmdRejectWS, AmdReturnWS).
3. Read the 42 process definitions in `axprocessdefv2` (read-only SQL) to see which features the dev workflows use: Make / Approve / Check levels, If / Else / End branches, returnable levels, return to prior index, forward, send, orphan auto-approval, amendments.
4. Compared with the routes in `Controllers/SBPegRestController.cs` and the legacy `uASBPegRestObj.pas`: AxApprove, AxReject, AxCheck, AxForward, AxReturn, AxSend, AxWithdraw, AxSkip, AxRecall, GetMetaData, CanInitiate, IsV2Process.

**Result:** the collection had one request per route but missed scenario variants.

## 2. Requests added to the Postman collection

| Folder | Added |
| --- | --- |
| 1. Validation (no database) | missing-axpapp for AxCheck, AxForward, AxReturn, AxWithdraw, AxSkip, AxRecall, GetMetaData; missing-status for AxCheck, AxForward, AxReturn; GetMetaData missing processname (11 requests) |
| 2. PEG actions | AxApprove - bulk approve (`bulkapprove: "true"`, comma list of task ids); AxApprove - with reason and userdata; AxReturn - to prior index (`returnto: "1"`); AxReturn - to named level (`returnleveltask`); AxApprove - branched process (If/Else) |
| 3. Amendment | AxReturn - amendment; AxCheck - amendment |

Also:
- AxCheck, AxForward, AxReturn and the amendment requests got their own fixture variables (`check_*`, `forward_*`, `return_*`, `retprior_*`, `branch_*`, `bulk_*`, `amend_*`) pointing at open dev tasks on levels that allow the action.
- `sendtouser` set to `admin`.
- AxRecall now sends `"status": "recalled"` (the legacy service requires it).
- Every Reject / Check / Forward / Return / Send / Skip body now sends `"userdata": {}`, as ARM does (`ARM_APIs/Model/ARMPEG.cs`).

## 3. Start AxPeg and run the no-database checks

```powershell
cd D:\dotnet\PegDotnetConversion\AxPeg
dotnet run --urls http://localhost:5012
```

```powershell
cd D:\dotnet\PegDotnetConversion\AxPeg\postman
postman collection run AxPeg.postman_collection.json -e AxPeg.local.postman_environment.json -i "1. Validation (no database)"
```

**Result:** 19 requests, 57 assertions, 0 failures.

```powershell
postman collection run AxPeg.postman_collection.json -e AxPeg.local.postman_environment.json -i "4. Older routes"
```

**Result:** both pass. CanInitiate answers "Active record already exists"; IsV2Process answers V2 = True for PEG TEST. (See open item 2: CanInitiate hides a database error.)

## 4. How each action call is authenticated

AxPeg checks the request's `s` against the user's live Axpert session (`AsbCommonObj`, Redis hash `devpgbase114~axpertdb-axloggedUser`). So for each action:

1. Sign in to Axpert web as the acting user (only one user can be signed in per browser; signing in as another user ends the previous session).
2. Read that user's session id from Redis:
   ```powershell
   & "C:\Program Files\Redis\redis-cli.exe" -a <redis password> --csv HGET "devpgbase114~axpertdb-axloggedUser" admin
   ```
   The session id is the text between `\xe2\x99\xa6` (♦) and `\xe2\x99\xa3` (♣).
3. Pass it to the run with `--env-var "s=<session id>"`, together with the task's fixture:
   ```powershell
   postman collection run AxPeg.postman_collection.json -e AxPeg.local.postman_environment.json -i "AxApprove" --env-var "username=admin" --env-var "password=<password>" --env-var "s=<session id>" --env-var "transid=pthy" --env-var "processname=PEG TEST" --env-var "keyfield=status" --env-var "keyvalue=<record status text>" --env-var "taskid=<task id>" --env-var "taskname=Approve - PEG Test Form"
   ```

## 5. Test setup: process PEG TEST (form pthy)

| Level | Task | Goes to |
| --- | --- | --- |
| 1 | Make - PEG Test Form | the initiator |
| 2 | Approve - PEG Test Form | initiator's reporting manager (forward and send allowed) |
| 3 | Approver2 - PEG Test Form | admin's reporting manager |

Reporting lines in `axusers` (changed on 2026-12-03 for this review): salmansheriff9944 → **admin**, admin → **salmansheriff9944**. So both levels can be approved with the two logins.

Check these before starting:

```sql
set search_path=devpgbase114;
select username, reportingto from axusers where username in ('admin','salmansheriff9944');
```

## 6. Full approval flow (end to end)

| Step | Who | How | Result |
| --- | --- | --- | --- |
| 1 | salmansheriff9944 | Axpert web: PEG Test Form → add → Status "AxPeg full flow test 04-12-2026" → Submit | record 1076010000003; Make task recorded; level 2 task 1076010000005 to admin |
| 2 | admin | Postman: `AxApprove`, taskid 1076010000005, taskname "Approve - PEG Test Form" | `success`; level 3 task 100000000024443 created for salmansheriff9944 |
| 3 | salmansheriff9944 | Postman: `AxApprove`, taskid 100000000024443, taskname "Approver2 - PEG Test Form" | `success`; final approval |
| 4 | — | Axpert web: Active List | record shows **Approved** |

Verify with:

```sql
set search_path=devpgbase114;
select a.indexno, a.taskname, a.touser, a.taskid,
       (select string_agg(taskstatus||'/'||coalesce(username,''), ',') from axactivetaskstatus s where s.taskid = a.taskid) as status
from axactivetasks a
where a.keyvalue = 'AxPeg full flow test 04-12-2026'
order by a.eventdatetime, a.indexno;
```

## 7. Each remaining action (one new record per action)

Each record was raised by salmansheriff9944 in Axpert web (PEG Test Form → add → Status → Submit; click **New** before the next one), which put level 2 with admin.

| Record (Status) | Action | Who | Task id | Result |
| --- | --- | --- | --- | --- |
| AxPeg withdraw test 04-12-2026 | AxWithdraw | salmansheriff9944 | 1076880000003 | ✅ `withdrawn`; inbox shows **Withdrawn** |
| AxPeg reject test 04-12-2026 | AxReject | admin | 1076110000039 | ❌ without userdata: "the form runtime (dbCall) is not assigned", rolled back. ✅ with `userdata: {}`: `rejected`; inbox shows **Rejected** |
| AxPeg forward test 04-12-2026 | AxForward | admin | 1076220000002 | ❌ same error after non-transactional writes: task marked `forwarded`, no next task (record stuck) |
| AxPeg return test 04-12-2026 | AxReturn (to initiator) | admin | 1076440000003 | ❌ without userdata, rolled back. ✅ with `userdata: {}`: `returned`, new Make task 100000000024444 to salmansheriff9944 |
| AxPeg send test 04-12-2026 | AxSend to salmansheriff9944 | admin | 1076330000003 | ✅ `transferred`; new level-2 task 100000000024445 for salmansheriff9944 |
| AxPeg skip test 04-12-2026 | AxSkip | admin | 1077010000002 | ⚠️ said success, marked `skipped`, but no level 3 (error swallowed; record stuck) |
| AxPeg recall test 04-12-2026 | AxApprove level 2, then AxRecall level 3 | admin | 1076990000003, then 100000000024446 | ✅ level 3 `recalled`; new level-2 task 100000000024447 back with admin |

## 8. Bug found and fixed: form session missing without userdata

**Cause.** AxPeg opened the form session (Pascal's `dbCall`) only inside SaveForm, which runs only when the request has `userdata`. Without it, the routines that build task params and the next task (`AddRecToAxActiveTaskParams`, `RegisterAxActiveParams`, `GetTaskParamsValues`) threw. Pascal checks `Assigned(dbCall)` and carries on with empty values instead. ARM always sends `"userdata": {}`, so ARM traffic never hit this.

**Fix.** `AxPegActionsEngine.EnsureFormSessionAsync` (`Services/Peg/Actions/AxPegActionsEngine.FormSave.cs`) opens the form session and loads the task's record when no userdata came, and saves nothing. It is called from the REST task actions (`Services/PegRest/AsbPegRestEngine.Actions.cs`) and from AxApprove, AxReject, AxCheck, AxForward, AxReturn, AxSkip and AxRecall in `Services/Peg/Actions/AxPegActionsEngine.Actions.cs`. Recorded as an intentional parity deviation (ADR 0007) in `docs/migration/conversion-matrix.md`.

**Verification after the fix** (AxPeg rebuilt and restarted, four new records, requests sent **without** userdata):

| Record | Action | Task id | Result |
| --- | --- | --- | --- |
| AxPeg fix reject test 04-12-2026 | AxReject | 1077110000002 | ✅ `rejected/admin` |
| AxPeg fix return test 04-12-2026 | AxReturn | 1077220000003 | ✅ `returned/admin`; Make task 100000000024448 to salmansheriff9944 |
| AxPeg fix skip test 04-12-2026 | AxSkip | 1077330000003 | ✅ `skipped/admin`; level 3 task 100000000024449 to salmansheriff9944 |
| AxPeg fix forward test 04-12-2026 | AxForward | 1077440000003 | ✅ no error, `forwarded/admin`; no next task (see note) |

Note on Forward: it hands the task to another task on the **same level**. PEG TEST level 2 has only one, so nothing is created. The Pascal logs the same "GetNextTaskForAxForward/ Only one index found in this task." and does the same, so this is legacy behaviour. A real forward test needs a process with two tasks on one level.

## 9. Checked and found to match legacy (not bugs)

- **Return on a non-returnable level is allowed.** Pascal's REST AxReturn does not check `returnable` either; only the Axpert UI hides the button.
- **15-digit task ids** (`100000000024443`) for tasks AxPeg creates, vs. legacy `1076010000005`. Documented intentional deviation (`conversion-matrix.md`, "Id generation"): ids come from the database's record-id generator.

## 10. Open items

1. **Credentials in the log:** the AxPeg debug log writes each request's password and Axpert session id in clear text.
2. **CanInitiate:** the server log shows `column "status" of relation "axactivetasks" does not exist`; its Postman test accepts any 200/400 answer, so it does not catch it.
3. **AxSend:** the `transferred` row in `axactivetaskstatus` has an empty username (not yet compared with Pascal).
4. **Stuck records** from before the fix: "AxPeg forward test 04-12-2026" and "AxPeg skip test 04-12-2026".
5. **Not tested live:** AxCheck (PEG TEST has no Check level), bulk approve, amendment actions, branched processes, return to prior / named level, GetMetaData with a session.
6. **Older 3 Dec record:** level 3 of "PEG test to admin from salmansheriff9944" sits with Navin1.

## 11. Data left in devpgbase114

12 PEG TEST records were created on 2026-12-04 (Status values starting "AxPeg … 04-12-2026"). Records in a PEG workflow cannot be deleted from Axpert.

## 12. After the review

Revert admin's reporting manager:

```sql
update devpgbase114.axusers set reportingto = 'Navin1' where username = 'admin';
```
