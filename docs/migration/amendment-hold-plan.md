# Plan: hold amendment edits made through AxPut

Status: **built and tested live, 2026-12-30, on `pxams`, `amchk` and `gm4s`.** The `AxTstructData` part is not committed and needs the manager's OK.

- Decision 4 is built as suggested: values with `~`, `$$`, quotes, tabs or line breaks are refused.
- Decision 3 is still open: a leftover task after a reject behaves as in Pascal.
- Not tested: opening a record held by AxPut in Axpert Web, date and dropdown values, Oracle and MS SQL.

## Goal

When a user edits a saved record of an amendment form through AxPut, the change is held and sent for approval, as in Axpert. The record and its master change only after the final approval.

Before this change AxPut refused every edit on these forms.

## How Axpert does it

`TStoreData.StoreTrans` (`uStoredata 2.pas`, line 633) checks for a saved record on an amendment form. If it finds one, it calls `SaveAmend` and stops, and nothing is written to the form's tables. `SaveAmend`:

1. writes one row to `axamend`: old and new values, parser variables and record ids;
2. creates the Make and approval tasks.

The final approval reads the latest `axamend` row, puts the values into the form and saves it.

## What already exists

| Part | Where | State |
|---|---|---|
| The decision in `StoreTrans` | AxPeg `FormDataStore.Save.cs` | Ported, never reached |
| Write to `axamend`, create the tasks | AxPeg `AxAmend.Save.cs`, `AxPegEngine.Amendment.cs` | Ported, never run |
| Apply on final approval, MDMap and GenMap included | AxPeg | Working, tested live on amendments saved in Axpert |
| Load a record, submit values, validate | AxPeg `ArmFormSession` | Working for PEG actions |
| Detect amendment forms and pending approvals | AxPut `GetPegProcess`, `GetPegRecordState` | Working |

So this is mainly connecting existing parts, then proving `SaveAmend` works.

## Design

AxPut calls a new AxPeg endpoint **instead of** saving.

```
AxPut edit
  -> permission check, load, lock check, validate     (as today)
  -> amendment form?  POST AxPeg AxPegSaveAmend       (new; AxPut writes nothing)
       -> load the record, submit the values, validate
       -> SaveAmend: axamend row + tasks, one transaction
       -> commit, then send the notification
  <- "sent for approval", or an error with nothing changed
```

**Why the logic stays in AxPeg:** `SaveAmend` needs the loaded form with old and new values, and AxPeg's form session already provides that. Writing `axamend` from AxPut would mean a second copy of the storage format, which the approval must be able to read back.

**If AxPeg is down, the edit fails.** This differs from the PEG start on new records, where the record is saved first. Saving anyway would skip the approval.

## Changes

### AxPeg

1. **`SBPegRestController`, `AsbPegRestEngine`:** new action `AxPegSaveAmend`. Input: `transid`, `recordid` and AxPut's `SubmitData`. Same session check, transaction and error handling as `AxPegInitiate`.
2. **`ArmFormSession`:** a method that submits AxPut's `SubmitData` as it is, and one that holds the edit:
   - it sets the flags for a hold. The existing `ValidateAndSaveAsync` can't be used, because both of its settings turn `SaveAmend` off;
   - it keeps saved auto numbers (`keepSavedAutoNumbers`). Otherwise validation draws a new number, and `gm4s` uses its auto number as the approval key.
3. **Checks before holding, inside the transaction:**
   - lock the record, then check again for a pending approval, so two edits at the same moment can't both be held;
   - refuse a change to the process key field: the tasks would be stored under the new key, and the lock check would not find them.
4. **Checks after holding:** roll back if the engine swallowed an error (`StartError`), or if no approval task was created. Otherwise the user is told "sent for approval" while the change is lost.

### AxTstructData

1. **`PegInitiationService`:** a `SaveAmendAsync` call. No automatic retry.
2. **`AxPutService.SaveData`, edit branch:** for an amendment form, call it after validation instead of building the save SQL. Skip MDMap and GenMap; the final approval runs them.
3. **`PegEditRule`:** use Axpert's amendment rule in place of "always refuse":

   | Record state | Edit |
   |---|---|
   | An approval or check task is open | Refused, as now |
   | No amendment yet, or the last one is finished or returned | Held for approval |
   | The user is the approver who acted last, and not the initiator | Refused (Axpert opens it read-only for them) |

4. **`ValidateOnly`:** validate only. Never call AxPeg.
5. **Answer:** `pegstatus: amended`, message "Sent for approval. The record changes after the final approval."

## First version: what stays refused

Each gets a clear message, and can be added later.

| Case | Why |
|---|---|
| An amendment edit together with other records in one request | AxPut and AxPeg use separate transactions, so "all or nothing" can't be kept |
| Deleting grid rows | `SaveAmend` needs Axpert's `delrows` data, which AxPut doesn't send. Affects `gm4s`, `amefm`, `sord1` |
| Images and attachments | They are not part of the held data |
| Forms with an amendment **and** a normal approval process (`sord1`) | How the two work together is untested |

## Risks

| Risk | Handling |
|---|---|
| `SaveAmend` has never run | Step 1 below proves it before AxPut is touched |
| Old values may be missing after a submit. The approver would then see wrong "changed" fields | Compare with a row Axpert wrote |
| AxPeg times out, but the hold went through | AxPut says to check the record. A retry is refused as "waiting for approval", so nothing is held twice |
| **A rejected change can still be applied.** `gm4s` creates both approval tasks at once. After a reject, the second stays open, and approving it applies the rejected change | Already so in Pascal and AxPeg. Needs a decision (below) |
| Values containing `~`, quotes or line breaks are changed or split when the amendment is applied | Same as Pascal. Needs a decision (below) |
| `AxPegSaveAmend` can be called without AxPut, which skips AxPut's form permission check (#18) | It can only create a pending change, never save one. State it in the endpoint guide |

## Steps

Each step can be stopped or reviewed on its own.

| # | Step | Size | Done when |
|---|---|---|---|
| 1 | AxPeg: hold an edit on `pxams`, called from Postman | Medium | The `axamend` row matches one Axpert wrote for the same edit, and approve applies it |
| 2 | AxPeg: the checks, and unit tests | Small | Key change, second edit, no task and forced error all leave the database unchanged |
| 3 | AxTstructData: call it from AxPut, new rule | Small | AxPut edit on `pxams` is held; other forms work as before |
| 4 | Live tests (below) | Medium | All pass |
| 5 | Postman, endpoint guide, Excel | Small | Updated |

Step 1 changes only AxPeg, so it can start before the AxTstructData change is approved. If step 1 fails, nothing in ARM has changed.

## Live tests

New records only, on `pxams` (3 levels, MDMap), `amchk` (Check level) and `gm4s` (auto number, grid, GenMap). Read the record, tasks, `axamend` and master before and after each one.

| Test | Expected |
|---|---|
| Edit with nothing pending | Held: one `axamend` row, first approval task open; record and master unchanged |
| Second edit while pending | Refused |
| Two edits at the same time | One held, one refused |
| Approve all levels | Record and master change only at the last level |
| Reject, then edit again | Unchanged; the new edit is held |
| Return, then the initiator edits | Held again; the open Make task is closed |
| Withdraw, then edit again | Held |
| Same edit in Axpert Web and AxPut | Same `axamend` values and same tasks |
| Record held by AxPut, opened in Axpert Web | Read-only, and the changed values are shown |
| Dates, decimals, empty values, dropdown ids | Applied exactly as entered |
| Key field change, grid row delete, mixed request | Refused, nothing written |
| `ValidateOnly`; AxPeg stopped | Nothing written; clear message |
| Create on an amendment form; edit on `pgnty` | Same as today |

## Decisions needed

1. **Go ahead with the AxTstructData change?**
2. **First release:** are the refused cases above acceptable, grid row deletes in particular?
3. **Leftover task after a reject:** keep it as in Pascal, or close all open tasks when an amendment is rejected? *Suggested: close them, since a rejected change can otherwise be applied.*
4. **Special characters (`~`, quotes, line breaks):** keep it as in Pascal, or refuse such edits in AxPut? *Suggested: refuse with a message, so data is not changed silently.*

## Not included

- Amendments through `ARMCachedSaveWorkerService` or other save paths.
- Cancelling or deleting a record with a pending amendment (AxDelete doesn't check this).
- Showing held values when a record is loaded through AxGet.
