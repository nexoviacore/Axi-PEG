using System;
using System.Collections.Generic;
using System.Data;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using AxPeg.Services.Peg.Actions;
using Serilog;
using static AxPeg.Services.Peg.PegLegacy;

namespace AxPeg.Services.PegRest
{
    /// <summary>
    /// The workflow REST calls of TASBPegObj. Each call validates the request, opens the project,
    /// checks the session, runs the action and closes the project; errors answer CreateErrNode JSON.
    /// <list type="bullet">
    /// <item>AxApprove, AxReject, AxCheck, AxReturn: TASBPegObj's own bodies in a transaction
    /// (rolled back on error), then the queued RMQ messages are published after the commit.</item>
    /// <item>AxForward: TASBPegObj's own body without a transaction; queued messages are not published.</item>
    /// <item>AxSend, AxWithdraw, AxSkip, AxRecall: the TAxPEGActions copy on a new actions object
    /// (DoAxSend ...). AxSend, AxWithdraw and AxSkip run in a REST transaction; AxRecall in the
    /// transaction the TAxPEGActions copy opened. AxSend and AxRecall publish after the commit.</item>
    /// </list>
    /// The workflow steps run on <see cref="AxPegActionsEngine"/> with the TASBPegObj variants
    /// (<see cref="PegActionsContext.AsbRestCopy"/>).
    /// </summary>
    public sealed partial class AsbPegRestEngine
    {
        private enum TaskAction
        {
            Approve,
            Reject,
            Check,
            Forward,
            Return,
        }

        private enum DelegatedAction
        {
            Send,
            Withdraw,
            Skip,
            Recall,
        }

        /// <summary>
        /// AxApprove: approves a task (or, with bulkapprove 'true', the comma list of task ids in
        /// taskid), saves its userdata, creates the next tasks and accepts a finally approved amendment.
        /// </summary>
        public Task<JsonObject?> AxApproveAsync(JsonObject request) =>
            RunTaskActionAsync(request, "axapprove", "AxApprove", TaskAction.Approve);

        /// <summary>AxReject: rejects a task, saves its userdata and discards a pending amendment.</summary>
        public Task<JsonObject?> AxRejectAsync(JsonObject request) =>
            RunTaskActionAsync(request, "axreject", "AxReject", TaskAction.Reject);

        /// <summary>AxCheck: marks a task checked, saves its userdata and creates the next tasks.</summary>
        public Task<JsonObject?> AxCheckAsync(JsonObject request) =>
            RunTaskActionAsync(request, "axcheck", "AxCheck", TaskAction.Check);

        /// <summary>
        /// AxForward: forwards a task to the next task of the same index (the flow continues from
        /// this index when it comes back). No transaction; the notifications queued while adding
        /// the task are not published, as in the Pascal.
        /// </summary>
        public Task<JsonObject?> AxForwardAsync(JsonObject request) =>
            RunTaskActionAsync(request, "axforward", "AxForward", TaskAction.Forward);

        /// <summary>
        /// AxReturn: returns a task to the initiator (returnto 0, the default), the prior index
        /// (returnto 1) or a named level (returnleveltask).
        /// </summary>
        public Task<JsonObject?> AxReturnAsync(JsonObject request) =>
            RunTaskActionAsync(request, "axreturn", "AxReturn", TaskAction.Return);

        /// <summary>AxSend: DoAxSend, the TAxPEGActions AxSend on a new actions object.</summary>
        public Task<JsonObject?> AxSendAsync(JsonObject request) =>
            RunDelegatedActionAsync(request, "axsend", "AxSend", DelegatedAction.Send);

        /// <summary>AxWithdraw: DoAxWithdraw, the TAxPEGActions AxWithdraw on a new actions object.</summary>
        public Task<JsonObject?> AxWithdrawAsync(JsonObject request) =>
            RunDelegatedActionAsync(request, "axwithdraw", "AxWithdraw", DelegatedAction.Withdraw);

        /// <summary>AxSkip: DoAxSkip, the TAxPEGActions AxSkip on a new actions object, in a transaction.</summary>
        public Task<JsonObject?> AxSkipAsync(JsonObject request) =>
            RunDelegatedActionAsync(request, "axskip", "AxSkip", DelegatedAction.Skip);

        /// <summary>AxRecall: DoAxRecall, the TAxPEGActions AxRecall on a new actions object.</summary>
        public Task<JsonObject?> AxRecallAsync(JsonObject request) =>
            RunDelegatedActionAsync(request, "axrecall", "AxRecall", DelegatedAction.Recall);

        // ---- TASBPegObj's own action bodies -----------------------------------------------

        private async Task<JsonObject?> RunTaskActionAsync(JsonObject request, string serviceCall, string serviceName, TaskAction action)
        {
            PegRestContext rctx = Create();
            PegActionsContext ctx = rctx.Actions;
            JsonObject? result;
            bool transactional = action != TaskAction.Forward;
            bool inTransaction = false;
            string J(string key) => GetJsonValue(request, serviceCall, key);
            try
            {
                ctx.ServiceName = serviceName;
                WriteLog("JSON input received: " + request.ToJsonString());
                ctx.Request = request;
                JsonObject? failure = ValidateUser(rctx, request, serviceCall, out string axpapp);
                if (failure != null)
                {
                    return failure;
                }

                // Only AxApprove reads bulkapprove; a bulk approval skips the task validations.
                bool bulkApprove = action == TaskAction.Approve && J("bulkapprove").Trim().ToLowerInvariant() == "true";
                string transId = string.Empty;
                string taskId = string.Empty;
                string taskName = string.Empty;
                string processName = string.Empty;
                string actionStatus = string.Empty;
                if (!bulkApprove)
                {
                    transId = J("transid").Trim();
                    if (transId == string.Empty)
                    {
                        return NotSpecified(ctx, "Transid");
                    }

                    taskId = J("taskid").Trim();
                    if (taskId == string.Empty)
                    {
                        return NotSpecified(ctx, "TaskId");
                    }

                    ctx.GlobTaskId = taskId;
                    taskName = J("taskname").Trim();
                    if (taskName == string.Empty)
                    {
                        return NotSpecified(ctx, "TaskName");
                    }

                    processName = J("processname").Trim();
                    if (processName == string.Empty)
                    {
                        return NotSpecified(ctx, "ProcessName");
                    }

                    actionStatus = J("status").Trim();
                    if (actionStatus == string.Empty)
                    {
                        return NotSpecified(ctx, "Status");
                    }
                }

                // returnto: 0 return to the initiator (default), 1 to the prior index.
                string returnToIndex = J("returnto").Trim();
                if (returnToIndex == string.Empty)
                {
                    returnToIndex = "0";
                }

                rctx.Seed = J("seed").Trim();
                ctx.Trace = J("trace").Trim();
                if (action != TaskAction.Approve)
                {
                    ctx.Trace = "true";
                }

                await ConnectAndValidateAsync(rctx, request, axpapp);
                if (transactional)
                {
                    await _db.BeginTransactionAsync();
                    inTransaction = true;
                }

                if (bulkApprove)
                {
                    await DoBulkAxApproveAsync(rctx, request);
                }
                else
                {
                    await RunTaskActionCoreAsync(rctx, request, serviceCall, action, transId, taskId, taskName, processName, actionStatus, returnToIndex);
                }

                string jsonResult = "{\"status\":\"success\",\"msg\":\"" + serviceName + " completed successfully.\"}";
                if (transactional)
                {
                    try
                    {
                        inTransaction = false;
                        await _db.CommitTransactionAsync();
                    }
                    catch (Exception e)
                    {
                        Log.Debug("{ServiceName}/Error in Commit : {Message}", serviceName, e.Message);
                        ctx.MailOutbox.Held.Clear();
                        ctx.MailOutbox.Closed = true;
                    }

                    // The notifications queued during the action are published after the commit.
                    if (ctx.AddPublishRMQObjToList)
                    {
                        await _actions.PushMessagesToRMQAsync(ctx);
                    }

                    await _actions.SendHeldMailsAsync(ctx);
                }

                result = ParseAsciiJson(AxPegActionsEngine.RemoveSplitCharAndMakeValidJsonStr(jsonResult));
            }
            catch (Exception e)
            {
                result = ErrorResult(rctx, e);
                await RollbackAsync(inTransaction, serviceName);
            }

            ctx.Struct = null;
            return await FinishAsync(rctx, result);
        }

        /// <summary>The body of the TASBPegObj actions between StartTransaction and Commit.</summary>
        private async Task RunTaskActionCoreAsync(PegRestContext rctx, JsonObject request, string serviceCall, TaskAction action,
            string transId, string taskId, string taskName, string processName, string actionStatus, string returnToIndex)
        {
            PegActionsContext ctx = rctx.Actions;
            string J(string key) => GetJsonValue(request, serviceCall, key);

            // Intentional parity deviation (ADR 0007): AxForward has no transaction, so find the
            // forward target before any write; without one the task would close with no next task.
            PegRowCursor? forwardTo = null;
            if (action == TaskAction.Forward)
            {
                forwardTo = await _actions.GetNextTaskForAxForwardAsync(taskName, processName, transId);
                if (forwardTo.Eof)
                {
                    throw new InvalidOperationException(AxPegActionsEngine.NoForwardTaskMessage(taskName, processName));
                }
            }

            // TstructDef.Create, plus the amendment flags of the request (AxForward reads none).
            PegStructInfo sdef = await _forms.LoadStructAsync(ctx, transId);
            ctx.Struct = sdef;
            if (action != TaskAction.Forward)
            {
                ctx.IsAmendmentProcess = J("isamendment").Trim().ToLowerInvariant() == "true";
                if (action == TaskAction.Approve)
                {
                    ctx.PEGAprvNfwdNextTaskName = J("nextleveltask");
                }
                else if (action == TaskAction.Return)
                {
                    ctx.PEGReturnLvlTaskName = J("returnleveltask");
                }

                if (ctx.IsAmendmentProcess)
                {
                    ctx.AxRecordId = J("recordid").Trim();
                }

                sdef.IsAmendmentEnabled = ctx.IsAmendmentProcess;
                sdef.IsPegAttached = J("ispeg").Trim().ToLowerInvariant() == "true";
            }

            JsonObject? data = UserData(request, serviceCall);
            if (data != null)
            {
                await _actions.AddRecToAxTaskDataAsync(ctx, serviceCall, taskId, data.ToJsonString(), request);
                ctx.HasTstructData = AxPegActionsEngine.HasTstructData(ctx, data, transId);
                Log.Debug("Prepare SaveData JSON ");
                var saveInput = new JsonObject
                {
                    ["axpapp"] = J("axpapp").Trim(),
                    ["username"] = ctx.UserName,
                    ["password"] = ctx.Password,
                    ["seed"] = rctx.Seed,
                    ["trace"] = ctx.Trace,
                    ["recordid"] = "0",
                    ["changedrows"] = new JsonObject(),
                };

                if (action == TaskAction.Approve)
                {
                    // The request's key value replaces the form's.
                    string keyFieldName = J("keyfield");
                    data.Remove(keyFieldName);
                    data.Add(keyFieldName, J("keyvalue"));
                }

                string dataDef = "[ {\"axp_recid1\": [  { \"rowno\": \"001\", \"text\": \"0\", \"columns\":" + data.ToJsonString() + "}]}]";
                string saveResult = await SaveFormAsync(rctx, AxPegActionsEngine.GetSaveFormPayLoad(saveInput, transId, dataDef), transId, serviceCall);
                Log.Debug("Result of SaveForm : {Result}", saveResult);
            }
            else
            {
                // No userdata, so no SaveForm: open the form session anyway (intentional parity
                // deviation, see AxPegActionsEngine.EnsureFormSessionAsync).
                await _actions.EnsureFormSessionAsync(ctx, serviceCall, transId);
            }

            await _actions.AddRecToAxActiveTaskStatusAsync(ctx, request, serviceCall);
            switch (action)
            {
                case TaskAction.Reject:
                    await RejectAsync(rctx, J("keyfield"), J("keyvalue"), transId, taskId, taskName, processName, actionStatus);
                    return;
                case TaskAction.Forward:
                    await ForwardAsync(ctx, J("keyfield").Trim(), J("keyvalue").Trim(), transId, taskId, taskName, processName, forwardTo!);
                    return;
                case TaskAction.Return:
                    await ReturnAsync(ctx, J("keyfield").Trim(), J("keyvalue").Trim(), transId, taskId, taskName, processName, actionStatus, returnToIndex);
                    return;
            }

            string keyField = J("keyfield");
            string keyValue = J("keyvalue");
            string status = J("status");
            UpdateStatusInBaseForm(keyField, keyValue, status, ctx.SessionUserName);
            await _actions.PushNotificationNewAsync(ctx, taskId, processName, taskName, transId, keyField, keyValue);
            await _actions.GetAxPriorTaskDataAsync(ctx, taskId, processName, transId);
            List<DataRow>? nextTasks = await _actions.GetNextTaskAsync(ctx, taskName, processName, transId);
            await _actions.AddRecToAxActiveTasksAsync(ctx, nextTasks == null ? null : new PegRowCursor(nextTasks));
            string taskType = await _actions.GetTaskTypeAsync(taskId);
            await _actions.AddRecToAxProcessAsync(ctx, processName, taskName, taskType, taskId, transId, keyValue, status);

            // Auto forward the task when the same user is assigned at the current and next levels.
            await DoAutoForwardForSameUserAsync(rctx, transId, taskId);
            if (action == TaskAction.Approve && ctx.IsAmendmentProcess && ctx.IsFinalApproval)
            {
                await AcceptAmendAsync(rctx);
            }
        }

        private async Task RejectAsync(PegRestContext rctx, string keyField, string keyValue, string transId, string taskId,
            string taskName, string processName, string actionStatus)
        {
            PegActionsContext ctx = rctx.Actions;
            ctx.GlobKeyValue = keyValue;
            string taskType = await _actions.GetTaskTypeAsync(taskId);
            await _actions.AddRecToAxProcessAsync(ctx, processName, taskName, taskType, taskId, transId, ctx.GlobKeyValue, actionStatus);
            if (ctx.IsAmendmentProcess)
            {
                await DiscardAmendAsync(rctx);
            }

            await _actions.PushNotificationNewAsync(ctx, taskId, processName, taskName, transId, keyField, ctx.GlobKeyValue);
        }

        private async Task ForwardAsync(PegActionsContext ctx, string keyField, string keyValue, string transId, string taskId,
            string taskName, string processName, PegRowCursor forwardTo)
        {
            await _actions.PushNotificationNewAsync(ctx, taskId, processName, taskName, transId, keyField, keyValue);

            // The forwarded task keeps the active index, so the flow continues from it on return.
            await _actions.AddRecToAxActiveTasksAsync(ctx, forwardTo);
        }

        /// <summary>
        /// The AxReturn steps. The next task is found by the record's sGlobKeyValue, which only
        /// SaveForm sets: without userdata it is '', as in the Pascal.
        /// </summary>
        private async Task ReturnAsync(PegActionsContext ctx, string keyField, string keyValue, string transId, string taskId,
            string taskName, string processName, string actionStatus, string returnToIndex)
        {
            await _actions.PushNotificationNewAsync(ctx, taskId, processName, taskName, transId, keyField, keyValue);
            await _actions.GetPriorTaskAsync(ctx, taskId, taskName, processName, transId, returnToIndex);
            List<DataRow> nextTasks;
            if (ctx.PEGReturnLvlTaskName.Trim() != string.Empty)
            {
                nextTasks = await _actions.GetAnyLevelTaskForAxReturnAsync(ctx, processName, ctx.PEGReturnLvlTaskName, ctx.GlobKeyValue);
            }
            else if (returnToIndex == "0")
            {
                nextTasks = await _actions.GetNextTaskForAxReturn_NewAsync(ctx, processName, ctx.AxTaskPriorTask, ctx.AxTaskPriorIndex,
                    transId, ctx.GlobKeyValue);
            }
            else
            {
                nextTasks = await _actions.GetNextTaskForAxReturnToPriorIndexAsync(ctx, processName, ctx.AxTaskPriorTask, ctx.AxTaskPriorIndex,
                    transId, ctx.GlobKeyValue);
            }

            await _actions.AddRecToAxActiveTasksAsync(ctx, new PegRowCursor(nextTasks));
            string taskType = await _actions.GetTaskTypeAsync(taskId);
            await _actions.AddRecToAxProcessAsync(ctx, processName, taskName, taskType, taskId, transId, ctx.GlobKeyValue, actionStatus);
        }

        // ---- Actions delegated to TAxPEGActions -------------------------------------------

        private async Task<JsonObject?> RunDelegatedActionAsync(JsonObject request, string serviceCall, string serviceName, DelegatedAction action)
        {
            PegRestContext rctx = Create();
            PegActionsContext ctx = rctx.Actions;
            JsonObject? result;
            bool inTransaction = false;
            try
            {
                ctx.ServiceName = serviceName;
                WriteLog("JSON input received: " + request.ToJsonString());
                ctx.Request = request;
                JsonObject? failure = ValidateUser(rctx, request, serviceCall, out string axpapp);
                if (failure != null)
                {
                    return failure;
                }

                rctx.Seed = GetJsonValue(request, serviceCall, "seed").Trim();
                ctx.Trace = "true";
                await ConnectAndValidateAsync(rctx, request, axpapp);

                // TAxPEGActions.Create with the REST object's ASBDataObj and dbm; TransType unset.
                PegActionsContext actions = AxPegActionsEngine.ChildContext(ctx, string.Empty, ctx.HostFormSession);
                Log.Debug("Do{ServiceName} starts...", serviceName);
                string jsonResult;
                try
                {
                    switch (action)
                    {
                        case DelegatedAction.Send:
                        case DelegatedAction.Withdraw:
                            // Intentional parity deviation (ADR 0007): the Pascal had no transaction
                            // here. The form save, its GenMap posts and the task writes commit or roll
                            // back together, and the queued notifications go out after the commit.
                            actions.AddPublishRMQObjToList = true;
                            await _db.BeginTransactionAsync();
                            inTransaction = true;
                            jsonResult = action == DelegatedAction.Send
                                ? await _actions.AxSendAsync(actions, request)
                                : await _actions.AxWithdrawAsync(actions, request);
                            await _db.EnsureTransactionUsableAsync();
                            inTransaction = false;
                            await _db.CommitTransactionAsync();
                            await _actions.PushMessagesToRMQAsync(actions);
                            break;
                        case DelegatedAction.Skip:
                            await _db.BeginTransactionAsync();
                            inTransaction = true;
                            jsonResult = await _actions.AxSkipAsync(actions, request);
                            inTransaction = false;
                            await _db.CommitTransactionAsync();
                            break;
                        default:
                            // The TAxPEGActions AxRecall committed its own transaction, then published.
                            actions.HoldQueuedNotifications = true;
                            await _db.BeginTransactionAsync();
                            inTransaction = true;
                            JsonObject recall = await _actions.AxRecallAsync(actions, request);
                            inTransaction = false;
                            await _db.CommitTransactionAsync();
                            actions.HoldQueuedNotifications = false;
                            actions.AddPublishRMQObjToList = true;
                            await _actions.PushMessagesToRMQAsync(actions);
                            jsonResult = recall.ToJsonString();
                            break;
                    }
                }
                catch (Exception e)
                {
                    Log.Debug("Error in Do{ServiceName} {Message}", serviceName, e.Message);
                    throw new InvalidOperationException(e.Message, e);
                }

                await _actions.SendHeldMailsAsync(actions);
                Log.Debug("Do{ServiceName} ends.", serviceName);
                result = action == DelegatedAction.Recall
                    ? ParseJson(jsonResult)
                    : ParseAsciiJson(AxPegActionsEngine.RemoveSplitCharAndMakeValidJsonStr(jsonResult));
            }
            catch (Exception e)
            {
                result = ErrorResult(rctx, e);
                await RollbackAsync(inTransaction, serviceName);
            }

            return await FinishAsync(rctx, result);
        }

        // ---- Shared steps ---------------------------------------------------------------

        /// <summary>The axpapp, username and password checks every workflow call starts with.</summary>
        private static JsonObject? ValidateUser(PegRestContext rctx, JsonObject request, string serviceCall, out string axpapp)
        {
            PegActionsContext ctx = rctx.Actions;
            axpapp = GetJsonValue(request, serviceCall, "axpapp").Trim();
            if (axpapp == string.Empty)
            {
                return AppMissing(ctx.ServiceName);
            }

            ctx.UserName = GetJsonValue(request, serviceCall, "username").Trim();
            if (ctx.UserName == string.Empty)
            {
                return NotSpecified(ctx, "Username");
            }

            ctx.Password = GetJsonValue(request, serviceCall, "password").Trim();
            return ctx.Password == string.Empty ? NotSpecified(ctx, "Password") : null;
        }

        /// <summary>ConnectToProject, then the session check (raised as the call's error).</summary>
        private async Task ConnectAndValidateAsync(PegRestContext rctx, JsonObject request, string axpapp)
        {
            rctx.OpenConnect = true;
            WriteLog("Connecting the DB: " + axpapp);
            await ConnectToProjectAsync(rctx, axpapp);
            WriteLog("Connected the DB");
            Log.Debug("Executing {ServiceName} webservice", rctx.Actions.ServiceName);
            Log.Debug("Received JSON : {Json}", request.ToJsonString());
            await ValidateSessionAsync(rctx);
        }

        /// <summary>dbm.RollBack in the except block; a failed rollback is only logged.</summary>
        private async Task RollbackAsync(bool inTransaction, string serviceName)
        {
            if (!inTransaction)
            {
                return;
            }

            try
            {
                await _db.RollbackTransactionAsync();
            }
            catch (Exception e)
            {
                Log.Debug(e, "{ServiceName}/Error in Rollback", serviceName);
            }
        }

        /// <summary>
        /// The request's userdata: JsonObject.Get(service).JsonValue as TJSONObject, then its
        /// userdata (null, logged, when absent). A missing or non-object section raised.
        /// </summary>
        private static JsonObject? UserData(JsonObject request, string serviceCall)
        {
            JsonObject section = request[serviceCall] as JsonObject
                ?? throw new InvalidCastException($"The {serviceCall} section of the request is not a JSON object.");
            if (!section.TryGetPropertyValue("userdata", out JsonNode? userData) || userData == null)
            {
                Log.Debug("UserData not available in the {ServiceCall} service request.", serviceCall);
                return null;
            }

            return userData as JsonObject
                ?? throw new InvalidCastException($"userdata in the {serviceCall} service request is not a JSON object.");
        }

        private static JsonObject? NotSpecified(PegActionsContext ctx, string label) =>
            Failed(label + " not specified in the " + ctx.ServiceName + " service request.");

        /// <summary>
        /// TASBPegObj.DoBulkAxApprove: TAxPEGActions.DoBulkAxApprove on a new actions object (the
        /// REST object's ASBDataObj, no TransType), so each task is approved by the TAxPEGActions
        /// copy of AxApprove. Errors are logged and raised.
        /// </summary>
        public async Task DoBulkAxApproveAsync(PegRestContext rctx, JsonObject request)
        {
            Log.Debug("ASBPegObj/DoBulkAxApprove starts...");
            try
            {
                PegActionsContext actions = AxPegActionsEngine.ChildContext(rctx.Actions, string.Empty, rctx.Actions.HostFormSession);
                await _actions.DoBulkAxApproveAsync(actions, request);
            }
            catch (Exception e)
            {
                Log.Debug("ASBPegObj/Error in DoBulkAxApprove {Message}", e.Message);
                throw new InvalidOperationException(e.Message, e);
            }

            Log.Debug("ASBPegObj/DoBulkApprove ends.");
        }
    }
}
