# AxPeg review status

As of 14 December 2026.

## In short

We are rebuilding the old approval workflow service (PEG) on newer technology. The new version, AxPeg, now handles all the main approval actions correctly in testing. We found one problem, in forwarding a task, and fixed it.

## What we tested

We created real test records in Axpert, ran each action through AxPeg as a real user, and checked the result.

| Action | Result |
|---|---|
| Checking bad or missing input | Works |
| Approving through every step | Works |
| Approving several tasks at once | Works |
| Rejecting | Works |
| Sending a task back to an earlier step | Works |
| Sending, withdrawing, skipping, recalling | Works |
| Forwarding | Had a problem, now fixed |

Not tested yet: resubmitting after a task is sent back, approval rules that depend on conditions, amendments, and email or message notifications.

## Decisions we need

1. Should saving forms stay in the old system, or move to AxPeg?
2. What should "forward" do in the newer type of workflow?
3. Should we block someone from approving the same task twice?
4. Should a step that is marked "cannot be sent back" actually block it?

## What's still needed

- A side-by-side check against the old service, to prove both give the same results. We need a test copy of the database for this.
- Some of the old source code, for logins, notifications and email.
- One more round of testing for the items not tested yet.
