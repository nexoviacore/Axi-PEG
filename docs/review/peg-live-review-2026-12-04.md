# AxPeg PEG review steps — 2026-12-04

1. Sign in to Axpert web (`http://localhost/Axpert11.4_DEV/aspx/signin.aspx`) as admin and open **Active List** to see the PEG actions.
2. Check that the Postman collection (`AxPeg/postman/`) has a request for each action, and add the missing ones.
3. Set the reporting managers: salmansheriff9944 → admin, admin → salmansheriff9944.
4. Start AxPeg: `dotnet run --urls http://localhost:5012`.
5. In Postman, run the **Validation** and **Older routes** folders. All passed.
6. Sign in to Axpert web as salmansheriff9944 and raise a **PEG Test Form** record. It goes to admin.
7. Sign in as admin, take admin's session id, and run **AxApprove** in Postman. The task moves to salmansheriff9944.
8. Sign in as salmansheriff9944 and run **AxApprove** again. The record shows **Approved** in Active List.
9. Raise one new record for each remaining action and run it in Postman: **Withdraw, Reject, Return, Send, Skip, Recall, Forward**. Check the result in Active List.
10. Bug found: Reject, Return, Forward and Skip failed when the request had no `userdata`. Fixed in AxPeg, rebuilt, and tested again. All worked.
11. After the review, set admin's reporting manager back to Navin1.
