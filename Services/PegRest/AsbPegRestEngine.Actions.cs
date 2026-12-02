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
    /// The REST calls AxApprove, AxReject and AxCheck of TASBPegObj, and DoBulkAxApprove. Each
    /// call validates the request, opens the project, checks the session, runs the action in a
    /// transaction (rolled back on error), publishes the queued RMQ messages after the commit and
    /// closes the project. The workflow steps run on <see cref="AxPegActionsEngine"/> with the
    /// TASBPegObj variants (<see cref="PegActionsContext.AsbRestCopy"/>).
    /// </summary>
    public sealed partial class AsbPegRestEngine
    {
        private enum TaskAction
        {
            Approve,
            Reject,
            Check,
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

        private async Task<JsonObject?> RunTaskActionAsync(JsonObject request, string serviceCall, string serviceName, TaskAction action)
        {
            PegRestContext rctx = Create();
            PegActionsContext ctx = rctx.Actions;
            JsonObject? result;
            bool inTransaction = false;
            string J(string key) => GetJsonValue(request, serviceCall, key);
            try
            {
                ctx.ServiceName = serviceName;
                WriteLog("JSON input received: " + request.ToJsonString());
                ctx.Request = request;

                string axpapp = J("axpapp").Trim();
                if (axpapp == string.Empty)
                {
                    return AppMissing(ctx.ServiceName);
                }

                ctx.UserName = J("username").Trim();
                if (ctx.UserName == string.Empty)
                {
                    return NotSpecified(ctx, "Username");
                }

                ctx.Password = J("password").Trim();
                if (ctx.Password == string.Empty)
                {
                    return NotSpecified(ctx, "Password");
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

                rctx.Seed = J("seed").Trim();
                ctx.Trace = J("trace").Trim();
                if (action != TaskAction.Approve)
                {
                    ctx.Trace = "true";
                }

                rctx.OpenConnect = true;
                WriteLog("Connecting the DB: " + axpapp);
                await ConnectToProjectAsync(rctx, axpapp);
                WriteLog("Connected the DB");
                Log.Debug("Executing {ServiceName} webservice", ctx.ServiceName);
                Log.Debug("Received JSON : {Json}", request.ToJsonString());
                await ValidateSessionAsync(rctx);

                await _db.BeginTransactionAsync();
                inTransaction = true;
                string jsonResult;
                if (bulkApprove)
                {
                    await DoBulkAxApproveAsync(rctx, request);
                }
                else
                {
                    await RunTaskActionCoreAsync(rctx, request, serviceCall, action, transId, taskId, taskName, processName, actionStatus);
                }

                jsonResult = "{\"status\":\"success\",\"msg\":\"" + serviceName + " completed successfully.\"}";
                try
                {
                    inTransaction = false;
                    await _db.CommitTransactionAsync();
                }
                catch (Exception e)
                {
                    Log.Debug("{ServiceName}/Error in Commit : {Message}", serviceName, e.Message);
                }

                // The notifications queued during the action are published after the commit.
                if (ctx.AddPublishRMQObjToList)
                {
                    await _actions.PushMessagesToRMQAsync(ctx);
                }

                result = ParseAsciiJson(AxPegActionsEngine.RemoveSplitCharAndMakeValidJsonStr(jsonResult));
            }
            catch (Exception e)
            {
                result = ErrorResult(rctx, e);
                if (inTransaction)
                {
                    try
                    {
                        await _db.RollbackTransactionAsync();
                    }
                    catch (Exception rollbackError)
                    {
                        Log.Debug(rollbackError, "{ServiceName}/Error in Rollback", serviceName);
                    }
                }
            }

            ctx.Struct = null;
            return await FinishAsync(rctx, result);
        }

        /// <summary>The body of AxApprove / AxReject / AxCheck between StartTransaction and Commit.</summary>
        private async Task RunTaskActionCoreAsync(PegRestContext rctx, JsonObject request, string serviceCall, TaskAction action,
            string transId, string taskId, string taskName, string processName, string actionStatus)
        {
            PegActionsContext ctx = rctx.Actions;
            string J(string key) => GetJsonValue(request, serviceCall, key);

            // TstructDef.Create plus the amendment flags of the request.
            PegStructInfo sdef = await _forms.LoadStructAsync(transId);
            ctx.Struct = sdef;
            ctx.IsAmendmentProcess = J("isamendment").Trim().ToLowerInvariant() == "true";
            if (action == TaskAction.Approve)
            {
                ctx.PEGAprvNfwdNextTaskName = J("nextleveltask");
            }

            if (ctx.IsAmendmentProcess)
            {
                ctx.AxRecordId = J("recordid").Trim();
            }

            sdef.IsAmendmentEnabled = ctx.IsAmendmentProcess;
            sdef.IsPegAttached = J("ispeg").Trim().ToLowerInvariant() == "true";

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

            await _actions.AddRecToAxActiveTaskStatusAsync(ctx, request, serviceCall);
            string keyField = J("keyfield");
            if (action == TaskAction.Reject)
            {
                ctx.GlobKeyValue = J("keyvalue");
                string rejectTaskType = await _actions.GetTaskTypeAsync(taskId);
                await _actions.AddRecToAxProcessAsync(ctx, processName, taskName, rejectTaskType, taskId, transId, ctx.GlobKeyValue, actionStatus);
                if (ctx.IsAmendmentProcess)
                {
                    await DiscardAmendAsync(rctx);
                }

                await _actions.PushNotificationNewAsync(ctx, taskId, processName, taskName, transId, keyField, ctx.GlobKeyValue);
                return;
            }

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
