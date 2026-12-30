# How to test the AxPeg endpoints

Which form to use for each test: [AxPeg-Test-Forms.xlsx](AxPeg-Test-Forms.xlsx). Record results in [AxPeg-Test-Status.xlsx](AxPeg-Test-Status.xlsx).

## 1. Endpoints

Base URL: `http://localhost:5012/api/v1`

| # | Method and route | Body section | Form to test with | Go to |
|---|---|---|---|---|
| 1 | POST `/SBPegRest/GetMetaData` | `getmetadata` | `pthy` | [5.1](#51-getmetadata) |
| 2 | GET `/SBPegRest/IsV2Process` | none (query) | `pthy` | [5.2](#52-isv2process) |
| 3 | POST `/SBPegRest/CanInitiate` | none (flat body) | `pthy` | [5.3](#53-caninitiate) |
| 4 | POST `/SBPegRest/AxApprove` | `axapprove` | `pthy` | [5.4](#54-axapprove) |
| 5 | POST `/SBPegRest/AxApprove` (bulk) | `axapprove` | `pthy` | [5.5](#55-axapprove-bulk) |
| 6 | POST `/SBPegRest/AxReject` | `axreject` | `pthy` | [5.6](#56-axreject) |
| 7 | POST `/SBPegRest/AxCheck` | `axcheck` | `chkpg` | [5.7](#57-axcheck) |
| 8 | POST `/SBPegRest/AxReturn` | `axreturn` | `pthy` | [5.8](#58-axreturn) |
| 9 | POST `/SBPegRest/AxSend` | `axsend` | `pthy` | [5.9](#59-axsend) |
| 10 | POST `/SBPegRest/AxSkip` | `axskip` | `pthy` | [5.10](#510-axskip) |
| 11 | POST `/SBPegRest/AxWithdraw` | `axwithdraw` | `pthy` | [5.11](#511-axwithdraw) |
| 12 | POST `/SBPegRest/AxRecall` | `axrecall` | `pthy` | [5.12](#512-axrecall) |
| 13 | POST `/SBPegRest/AxForward` | `axforward` | `pthy` | [5.13](#513-axforward) |
| 14 | GET `/GetTrace/{fileName}` | none | any | [5.14](#514-gettrace) |
| 15 | POST `/SBPegRest/AxPegInitiate` | `axpeginitiate` | `pgnty` | [5.15](#515-axpeginitiate-and-axput) |
| 16 | POST `/SBPegRest/AxPegSaveAmend` | `axpegsaveamend` | `pxams` | [5.16](#516-axpegsaveamend-amendment-edits-from-axput) |

## 2. Setup (once)

1. Start AxPeg (port 5012) and AxAuth (port 5142) from the `ARM-11.4` folder, each in its own terminal:

   ```powershell
   dotnet run --project AxPeg/AxPeg.csproj --launch-profile http
   ```

   ```powershell
   dotnet run --project AxAuth/AxAuth.csproj --launch-profile http
   ```

   `AppSettings.ini` must be in each project's `bin/Debug/` folder.
2. In Postman, import both files from `AxPeg/postman/`:
   - `AxPeg.postman_collection.json`
   - `AxPeg.local.postman_environment.json`
3. Select the environment and set `pwd_salmansheriff001`, `pwd_salmansheriff9944` and `pwd_admin`. Keep passwords in your local environment only; do not commit them.

Swagger is at `http://localhost:5012/swagger` if you prefer it: click **Authorize** and paste the token.

## 3. Steps for every action test

**Step 1. Create a record.** In Axpert Web, sign in as `salmansheriff001`, open the form and save a new record with a unique key value.

- `pthy`, `chkpg`: saving creates the task straight away.
- `amchk`, `amdpg`, `pxams`, `gm4s`: saving creates no task. Edit the record and save again, in Axpert Web or through AxPut (5.16).

**Step 2. Find the open task.** Run this on the `devpgbase114` schema:

```sql
select a.taskid, a.taskname, a.tasktype, a.processname, a.keyfield, a.keyvalue, a.touser, a.indexno
from axactivetasks a
where a.transid = 'pthy'
  and a.keyvalue = '<your key value>'
  and not exists (select 1 from axactivetaskstatus s where s.taskid = a.taskid)
order by a.eventdatetime desc;
```

**Step 3. Sign in as the task's `touser`.** Run `0. Session / AxAuth Signin - <user>` in Postman. It fills `ARMSessionId` and `armToken`. This can log the same user out of Axpert Web; that is expected.

If the user is already signed in to Axpert Web, you can read their session instead and paste both values into the environment:

```powershell
.\AxPeg\postman\Get-ArmSession.ps1 salmansheriff9944
```

**Step 4. Fill the environment** with the values from step 2: `transid`, `taskid`, `taskname`, `processname`, `keyfield`, `keyvalue` (and `recordid` for amendments). The values saved in the environment file are old, used tasks.

**Step 5. Send the request** (section 5).

**Step 6. Check the response body, not only the HTTP status.** Actions answer HTTP 200 even when they fail:

| Body | Meaning |
|---|---|
| `{"status":"success","msg":"AxApprove completed successfully."}` | Worked |
| `{"status":"failed","msg":"TaskId not specified in the AxApprove service request."}` | A required field is missing |
| `{"error":{"status":"Failed","msg":"..."}}` | The action failed |
| `null` or empty | Nothing was done, e.g. AxWithdraw did not find the task |

**Step 7. Check the database:**

```sql
-- What happened to each task
select taskid, taskname, taskstatus, username, statustext, eventdatetime
from axactivetaskstatus
where transid = 'pthy' and keyvalue = '<your key value>'
order by eventdatetime;

-- All tasks of the record, including the new ones
select taskid, taskname, tasktype, touser, indexno, eventdatetime
from axactivetasks
where transid = 'pthy' and keyvalue = '<your key value>'
order by eventdatetime;
```

An action uses up its task. Use a new record, or the next open task, for the next test.

## 4. Request rules

- Header: `Authorization: Bearer <armToken>`. The Postman collection adds it.
- Body: `ARMSessionId`, then one section named after the action, in lower case.
- Do not send `username`, `password`, `axpapp` or `status`: they come from the session and the route.
- `userdata` holds form values to save with the action. Use names with the DC: `{"dc1.stext": "New"}`. With plain names (`stext`) the action succeeds but **the values are not saved**. `{}` saves nothing.
- For an amendment add `"isamendment": "true"` and `"recordid": "<record id>"`.
- `"Trace": true` at the top level adds a `trace` link to a log of the request.

## 5. Test each endpoint

All bodies below use values from step 2. The fields shown as `...common...` are:

```json
"transid": "pthy",
"taskid": "<taskid>",
"taskname": "Approve - PEG Test Form",
"processname": "PEG TEST",
"keyfield": "status",
"keyvalue": "<your key value>"
```

`pthy` flow: Make → Approve (`salmansheriff9944`) → Approver2 (`admin`).

### 5.1 GetMetaData

Sign in as any user. No task needed.

```json
{
  "ARMSessionId": "<ARMSessionId>",
  "getmetadata": { "processname": "PEG TEST", "taskname": "Approve - PEG Test Form" }
}
```

**Expect:** the level's details, with no `error` in the body.

### 5.2 IsV2Process

```
GET /api/v1/SBPegRest/IsV2Process?ARMSessionId=<ARMSessionId>&processName=PEG TEST
```

**Expect:** HTTP 200, `success: true` and `data: true` (the test database has only V2 processes).

### 5.3 CanInitiate

```json
{
  "ARMSessionId": "<ARMSessionId>",
  "processName": "PEG TEST",
  "taskName": "Approve - PEG Test Form",
  "indexNo": "1",
  "keyValue": "<your key value>"
}
```

**Expect:** HTTP 200 `Can initiate PEG task.`, or HTTP 400 `PEG task cannot be initiated (Active record already exists).` Try it with a key value that was never used and with one that has a task.

### 5.4 AxApprove

Sign in as `salmansheriff9944` with an open **Approve** task.

```json
{
  "ARMSessionId": "<ARMSessionId>",
  "axapprove": {
    ...common...,
    "statusreason": "",
    "statustext": "Approved from Postman",
    "nextleveltask": "",
    "ispeg": "true",
    "userdata": {}
  }
}
```

**Expect:** the task has status `approved`, and a new open **Approver2** task exists for `admin`. Sign in as `admin` and approve that one too to finish the process.

**Also test:** changed `userdata` (the form value is saved).

### 5.5 AxApprove (bulk)

Create two or more records so one user has several open Approve tasks. Put no spaces between the task ids.

```json
{
  "ARMSessionId": "<ARMSessionId>",
  "axapprove": {
    "bulkapprove": "true",
    "taskid": "<taskid1>,<taskid2>",
    "statustext": "Bulk approved from Postman"
  }
}
```

**Expect:** every listed task is `approved`. Tasks that belong to another user are skipped and the answer is still success, so **always check the database**.

### 5.6 AxReject

Sign in as the task's user.

```json
{
  "ARMSessionId": "<ARMSessionId>",
  "axreject": {
    ...common...,
    "statusreason": "",
    "statustext": "Rejected from Postman",
    "ispeg": "true",
    "userdata": {}
  }
}
```

**Expect:** status `rejected` and no next task.

### 5.7 AxCheck

Use form `chkpg`, process `Check PEG Test`, task name `Check - Check PEG Test`, key field `field1`. Sign in as `salmansheriff9944` with an open **Check** task.

```json
{
  "ARMSessionId": "<ARMSessionId>",
  "axcheck": {
    ...common...,
    "statustext": "Checked from Postman",
    "ispeg": "true",
    "userdata": {}
  }
}
```

**Expect:** status `checked` and a new open **Approve** task for `admin`.

### 5.8 AxReturn

Test three ways, each with its own open task:

| Return to | `returnto` | `returnleveltask` | Use task |
|---|---|---|---|
| Initiator | `"0"` | `""` | Approve |
| Previous level | `"1"` | `""` | Approver2 |
| A named level | `"0"` | `"Approve - PEG Test Form"` | Approver2 |

```json
{
  "ARMSessionId": "<ARMSessionId>",
  "axreturn": {
    ...common...,
    "statustext": "Returned from Postman",
    "returnto": "0",
    "returnleveltask": "",
    "ispeg": "true",
    "userdata": {}
  }
}
```

**Expect:** status `returned` and a new open task at the level you returned to. Send `userdata`, even as `{}`: without it the return has no key value to find the next task.

### 5.9 AxSend

Sign in as the task's user. `sendtouser` is required and can be a comma list.

```json
{
  "ARMSessionId": "<ARMSessionId>",
  "axsend": {
    ...common...,
    "sendtouser": "admin",
    "sendtoactor": "",
    "comments": "Sent from Postman",
    "userdata": {}
  }
}
```

**Expect:** `Task Transferred successfully.`, the old task has status `transferred`, and each user in `sendtouser` has a new open task.

### 5.10 AxSkip

```json
{
  "ARMSessionId": "<ARMSessionId>",
  "axskip": {
    ...common...,
    "userdata": {}
  }
}
```

**Expect:** status `skipped` and a new open task at the next level.

### 5.11 AxWithdraw

Sign in as the **initiator** (`salmansheriff001`), using the id of a task that is still open.

```json
{
  "ARMSessionId": "<ARMSessionId>",
  "axwithdraw": {
    ...common...,
    "statusreason": "",
    "statustext": "Withdrawn from Postman"
  }
}
```

**Expect:** every open task of the record has status `withdrawn`, and none is left open.

### 5.12 AxRecall

1. Approve the **Approve** task as `salmansheriff9944`.
2. Find the new open **Approver2** task.
3. Still as `salmansheriff9944`, recall it: use the **Approver2** `taskid` and `taskname`.

```json
{
  "ARMSessionId": "<ARMSessionId>",
  "axrecall": {
    ...common...,
    "statustext": "Recalled from Postman"
  }
}
```

**Expect:** the Approver2 task has status `recalled` and a new open **Approve** task exists. The comment is read from `statustext`; the Postman request still sends `comments`, so change it before running.

### 5.13 AxForward

```json
{
  "ARMSessionId": "<ARMSessionId>",
  "axforward": {
    ...common...,
    "statustext": "Forwarded from Postman",
    "userdata": {}
  }
}
```

**Expect a failure:** the body holds an error saying there is no task to forward to, and the task stays open. Forward only works on V1 processes, and the test database has none.

### 5.14 GetTrace

1. Send any request with `"Trace": true` at the top level.
2. Open the `trace` link from the response in a browser. No token is needed.

**Expect:** a page with the request and its SQL. A file name that does not exist answers HTTP 400.

### 5.15 AxPegInitiate (and AxPut)

Starts the PEG process of a saved record. AxPut (`AxTstructData`) calls it after the save when `AxPeg:BaseUrl` is set in its `appsettings.json`, for example `http://localhost:5012`. Blank means off.

```json
{
  "ARMSessionId": "<ARMSessionId>",
  "axpeginitiate": { "transid": "pgnty", "recordid": "<record id>", "action": "create" }
}
```

| `pegstatus` | Meaning |
|---|---|
| `started` | New record: the Make task is done and the next task is open |
| `resumed` | Edit of a returned, recalled or withdrawn record: a new task is open |
| `alreadystarted` | The record already has tasks; nothing was added |
| `notapplicable` | No active process on the form, or an edit that does not restart it |
| `onhold` | The form's `Axp_ProcessHold` is set |
| `failed` | Nothing was started; the reason is in the message |

**Test through AxPut:** run Postman folder **5. PEG start on save (AxPut)**. Each record in the AxPut answer has `pegstatus` and `pegmessage`. If AxPeg is stopped, the record is still saved and `pegstatus` is `failed`; then call `AxPegInitiate` with `create` for that record.

**Edits through AxPut:** when `AxPeg:BaseUrl` is set, AxPut refuses to edit a record that Axpert would open read-only. It reads `AxActiveTasks`, `AxActiveTaskStatus` and `axpeg_<transid>`. One locked record refuses the whole request.

| Record | AxPut edit |
|---|---|
| Approval pending, or approved | Refused |
| Returned or rejected | Initiator only; a returned record resumes PEG |
| Withdrawn | Saved, PEG resumes |
| Amendment form | Held for approval, see 5.16. Refused while an amendment is waiting, and for the approver who acted last |

### 5.16 AxPegSaveAmend (amendment edits from AxPut)

AxPut calls this for an edit on an amendment form **instead of** saving. It writes the change to `axamend` and creates the approval tasks. The record changes only at the final approval.

```json
{
  "ARMSessionId": "<ARMSessionId>",
  "axpegsaveamend": {
    "transid": "pxams",
    "recordid": "<record id>",
    "submitdata": { "dc1": { "row1": { "axrow_action": "edit", "axp_recid": "<record id>", "pxtext": "new" } } }
  }
}
```

**Expect:** `pegstatus` `amended`, or `failed` with the reason; nothing is written on `failed`.

**Test through AxPut:** Postman folder **7. Amendment through AxPut**, then approve with folder 3. The approval must send `"isamendment": "true"` and `recordid`; without them the last approval finishes the process and the change is **not** applied.

**Refused:** a changed key field, deleted grid rows, images or attachments, several records in one request, forms with both an approval and an amendment process (`sord1`), and records with a value that contains `~`, `$$`, double quotes, tabs or line breaks. If AxPeg is stopped, the edit fails and nothing is saved.

Called directly, this route does not check the form permissions that AxPut checks. It can only create a pending change.

## 6. Amendments

Use `amdpg` (Approve only) or `amchk` (Check, then Approve). Key field: `field1`.

1. Save a new record in Axpert Web, then edit it and save again. The change is held and a task is created.
2. Find the open task (section 3, step 2).
3. Find the record id. Approve tasks leave `recordid` empty, so read it from the Make task:

   ```sql
   select recordid from axactivetasks
   where transid = 'amdpg' and keyvalue = '<your key value>' and recordid is not null
   order by eventdatetime desc limit 1;
   ```

4. Check the held change:

   ```sql
   select amendno, amendedby, amendedon, fieldlist
   from axamend
   where transid = 'amdpg' and primaryrecordid = <recordid>;
   ```

5. Send the action from section 5 with these two fields added:

   ```json
   "isamendment": "true",
   "recordid": "<recordid>"
   ```

| Action | Expect |
|---|---|
| AxCheck, or AxApprove before the last level | Record unchanged; next task opens |
| AxApprove on the last level | The change is applied to the record |
| AxReject | Record unchanged. The `axamend` row stays; that is expected. Later approval tasks can stay open: see [Known problems](#10-known-problems) |
| AxReturn | Record unchanged; the change stays held |

## 7. MDMap and GenMap

These run when an action saves the form. Take a copy of the source and target rows before and after each action. The exact steps are in [AxPeg-Test-Forms.xlsx](AxPeg-Test-Forms.xlsx).

| Feature | Source form | Check these tables |
|---|---|---|
| MDMap | `pxsrc`, `pxams` (amendment) | master `pxmas` |
| GenMap, grids and nested maps | `gm4s` | `gm4a1`, `gm4b1` + `gm4b2`, `gm4c1`, `gm4d1` |
| GenMap, header only | `tgenm` | `ttrgf` form |
| GenMap, control field | `spggn` | `tpggn1` |

Find the GenMap targets of a `gm4s` record:

```sql
with src as (
  select gm4s1id as id from gm4s1 where sauto = '<GMS number>'
  union all
  select g.gm4s2id from gm4s2 g join gm4s1 s using (gm4s1id) where s.sauto = '<GMS number>'
)
select 'gm4a' as form, gm4a1id as id, aitem as item, aqty as qty from gm4a1 where sourceid in (select id from src)
union all
select 'gm4b', b.gm4b1id, g.bitem, g.bqty from gm4b1 b left join gm4b2 g using (gm4b1id) where b.sourceid in (select id from src)
union all
select 'gm4c', gm4c1id, citem, cqty from gm4c1 where sourceid in (select id from src)
union all
select 'gm4d', gm4d1id, ditem, dqty from gm4d1 where sourceid in (select gm4c1id from gm4c1 where sourceid in (select id from src));
```

`gm4s` flow: edit and save → **GMT Approve1** (`salmansheriff001`) → **GMT Approve2** (`salmansheriff9944`). Process `GMT Process`, key field `sauto`.

| Test | Expect |
|---|---|
| Approve level 1 of an amendment | Targets unchanged |
| Approve the last level | Targets created or updated, no duplicates |
| Reject an amendment | Targets unchanged |
| Reject **without** `isamendment`, with changed `userdata` | Targets are posted |
| `userdata` is `{}` and there is no amendment | Targets unchanged |

In Axpert Web, wait for the page after each field. Do not press Tab in the last grid cell: it adds a blank row, which is also posted.

## 8. Error tests (every POST action)

| Test | Expect |
|---|---|
| No token, or a wrong one | HTTP 401 |
| No `ARMSessionId` | HTTP 400, `Required fields : 'ARMSessionId' cannot be empty.` |
| Wrong `ARMSessionId` | HTTP 400, `SessionId is not valid` |
| Empty `transid`, `taskid`, `taskname` or `processname` (approve, reject, check, return, forward) | HTTP 200, `<field> not specified in the <action> service request.` |
| AxSend without `sendtouser` | HTTP 200, error naming `sendtouser` |

Folder **1. Validation** of the Postman collection covers most of these. Sign in first.

## 9. Run with Postman CLI

Run the sign-in and the action together, so the session carries over. `-i` picks a request or folder:

```powershell
postman collection run AxPeg/postman/AxPeg.postman_collection.json -e AxPeg/postman/AxPeg.local.postman_environment.json -i "AxAuth Signin - salmansheriff9944" -i "1. Validation (no database)" --env-var "pwd_salmansheriff9944=<password>"
```

For an action, replace the folder with the request name and pass the task:

```powershell
postman collection run AxPeg/postman/AxPeg.postman_collection.json -e AxPeg/postman/AxPeg.local.postman_environment.json -i "AxAuth Signin - salmansheriff9944" -i "AxApprove" --env-var "pwd_salmansheriff9944=<password>" --env-var "taskid=<taskid>" --env-var "taskname=Approve - PEG Test Form" --env-var "keyvalue=<your key value>"
```

## 10. Known problems

| What you see | Reason |
|---|---|
| Success, but form values did not change | `userdata` names have no `dc1.` prefix |
| `SessionId is not valid` | The session expired or the user signed in again. Repeat step 3 |
| A second approve on a finished task succeeds | Neither AxPeg nor Pascal blocks it. Use each task once |
| After an amendment is rejected at level 1, the level 2 task is still open and the record stays locked in Axpert Web. **Approving that task applies the rejected change** to the form and its GenMap targets | Seen on `gm4s`, where both approval tasks are created at once. The reject closes only its own task; the Pascal code does the same, so it is left as is. Do not approve the leftover task |
| Axpert Web shows a wrong time in "This task has been approved by … on 24/12/026 12:45:29" | Display only; AxPeg saves the right time. The ARM query `GETPROCESSTASK` (PostgreSQL) shows when the task was created, not approved, and formats the seconds and year wrongly. Left as is. For the real time, read `eventdatetime` in `axactivetaskstatus` (`yyyyMMddHHmmssfff`) |
| Another user can act on the task | Seen on AxSend: the assignee was not checked. Always sign in as `touser` |
| Build fails because files are locked | AxPeg is running. Stop it, or build with `--artifacts-path <temp folder>` |
