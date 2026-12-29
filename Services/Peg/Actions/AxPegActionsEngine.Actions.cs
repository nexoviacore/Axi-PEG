using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Serilog;
using static AxPeg.Services.Peg.PegLegacy;

namespace AxPeg.Services.Peg.Actions
{
    /// <summary>
    /// The task actions of TAxPEGActions (AxApprove, AxReject, AxForward, AxCheck, AxReturn,
    /// AxSend, AxWithdraw, AxSkip, AxRecall) and the routines that chain them (bulk approval,
    /// auto approval, auto forward, transfer and escalation).
    ///
    /// The Pascal started, committed and rolled back its own transaction in AxReject, AxCheck,
    /// AxReturn and AxRecall. The engine runs on the caller's transaction, so those calls are
    /// dropped and every failure reaches the caller, which rolls back. AxForward, AxReturn and
    /// AxRecall swallowed their failures and returned nil; they now raise (ADR 0007).
    ///
    /// Nested actions (DoPEGApproval, DoBulkAxApprove, AutoForwardTaskIfSameUserFound) run on the
    /// same context, as the Pascal ran them on the same TAxPEGActions instance, so their side
    /// effects on the shared state (request, Sdef, RMQ queueing, status texts) are preserved.
    /// </summary>
    public sealed partial class AxPegActionsEngine
    {
        private sealed record ActionFields(string AxpApp, string TransId, string TaskId, string TaskName, string ProcessName, string Status);

        private static readonly string[] RequiredFieldLabels = { "Username", "Transid", "TaskId", "TaskName", "ProcessName", "Status" };

        /// <summary>
        /// Reads axpapp (when <paramref name="readAxpApp"/>), username, transid, taskid, taskname,
        /// processname and status, raising <paramref name="fail"/>(label) for the first empty one.
        /// </summary>
        private static ActionFields ReadRequiredFields(PegActionsContext ctx, string serviceCall, bool readAxpApp, Func<string, Exception> fail)
        {
            string axpApp = readAxpApp ? J(ctx, serviceCall, "axpapp").Trim() : string.Empty;
            ctx.UserName = Required(ctx, serviceCall, "username", "Username", fail);
            string transId = Required(ctx, serviceCall, "transid", "Transid", fail);
            string taskId = Required(ctx, serviceCall, "taskid", "TaskId", fail);
            ctx.GlobTaskId = taskId;
            string taskName = Required(ctx, serviceCall, "taskname", "TaskName", fail);
            string processName = Required(ctx, serviceCall, "processname", "ProcessName", fail);
            string status = Required(ctx, serviceCall, "status", "Status", fail);
            return new ActionFields(axpApp, transId, taskId, taskName, processName, status);
        }

        private static string Required(PegActionsContext ctx, string serviceCall, string key, string label, Func<string, Exception> fail)
        {
            string value = J(ctx, serviceCall, key).Trim();
            return value != string.Empty ? value : throw fail(label);
        }

        private static Exception NotSpecified(PegActionsContext ctx, string label) =>
            new InvalidOperationException($"{label} not specified in the {ctx.ServiceName} service request.");

        private static Exception NotSpecifiedJson(PegActionsContext ctx, string label) =>
            new InvalidOperationException($"{{\"status\":\"failed\",\"msg\":\"{label} not specified in the {ctx.ServiceName} service request.\"}}");

        /// <summary>
        /// The validation of AxForward, AxReturn and AxRecall: axpapp, username, password and the
        /// task fields. Returns the failure JSON the Pascal returned for the first empty one.
        /// </summary>
        private static JsonObject? ValidateWithPassword(PegActionsContext ctx, string serviceCall, out ActionFields fields)
        {
            fields = new ActionFields(string.Empty, string.Empty, string.Empty, string.Empty, string.Empty, string.Empty);
            string axpApp = J(ctx, serviceCall, "axpapp").Trim();
            if (axpApp == string.Empty)
            {
                return ParseObject($"{{\"error\":{{\"status\":\"failed\",\"msg\":\"application(axpapp) not specified in the {ctx.ServiceName} service request.\"}}}}");
            }

            ctx.UserName = J(ctx, serviceCall, "username").Trim();
            if (ctx.UserName == string.Empty)
            {
                return FailedJson(ctx, "Username");
            }

            ctx.Password = J(ctx, serviceCall, "password").Trim();
            if (ctx.Password == string.Empty)
            {
                return FailedJson(ctx, "Password");
            }

            var values = new string[5];
            string[] keys = { "transid", "taskid", "taskname", "processname", "status" };
            for (int i = 0; i < keys.Length; i++)
            {
                values[i] = J(ctx, serviceCall, keys[i]).Trim();
                if (values[i] == string.Empty)
                {
                    return FailedJson(ctx, RequiredFieldLabels[i + 1]);
                }

                if (i == 1)
                {
                    ctx.GlobTaskId = values[i];
                }
            }

            fields = new ActionFields(axpApp, values[0], values[1], values[2], values[3], values[4]);
            return null;
        }

        private static JsonObject FailedJson(PegActionsContext ctx, string label) =>
            ParseObject($"{{\"status\":\"failed\",\"msg\":\"{label} not specified in the {ctx.ServiceName} service request.\"}}");

        private static JsonObject ParseObject(string json) => (JsonObject)JsonNode.Parse(json)!;

        /// <summary>
        /// TstructDef.Create plus the amendment flags of the request (isamendment, recordid, ispeg).
        /// </summary>
        private async Task LoadStructWithAmendmentFlagsAsync(PegActionsContext ctx, string serviceCall, string transId, bool readNextLevelTask = false)
        {
            PegStructInfo structInfo = await _forms.LoadStructAsync(ctx, transId);
            ctx.Struct = structInfo;
            ctx.IsAmendmentProcess = J(ctx, serviceCall, "isamendment").Trim().ToLowerInvariant() == "true";
            if (readNextLevelTask)
            {
                ctx.PEGAprvNfwdNextTaskName = J(ctx, serviceCall, "nextleveltask");
            }

            if (ctx.IsAmendmentProcess)
            {
                ctx.AxRecordId = J(ctx, serviceCall, "recordid").Trim();
            }

            structInfo.IsAmendmentEnabled = ctx.IsAmendmentProcess;
            structInfo.IsPegAttached = J(ctx, serviceCall, "ispeg").Trim().ToLowerInvariant() == "true";
        }

        /// <summary>The request's userdata object; null (logged) when absent. A non-object raised an invalid cast.</summary>
        private static JsonObject? ReadUserData(PegActionsContext ctx, string serviceCall)
        {
            JsonObject section = ctx.Request[serviceCall] as JsonObject
                ?? throw new InvalidCastException($"The {serviceCall} section of the request is not a JSON object.");
            if (!section.TryGetPropertyValue("userdata", out JsonNode? userData))
            {
                Log.Debug("UserData not available in the {ServiceCall} service request.", serviceCall);
                return null;
            }

            return userData as JsonObject
                ?? throw new InvalidCastException($"userdata in the {serviceCall} service request is not a JSON object.");
        }

        /// <summary>
        /// The userdata save every action shares: optionally records the data (AddRecToAxTaskData)
        /// and checks it for form fields, optionally replaces the key field with the request's key
        /// value, then saves it through SaveForm.
        /// </summary>
        private async Task<string> SaveUserDataAsync(PegActionsContext ctx, string serviceCall, ActionFields fields, JsonObject data,
            bool recordTaskData, bool replaceKeyField)
        {
            if (recordTaskData)
            {
                await AddRecToAxTaskDataAsync(ctx, serviceCall, fields.TaskId, data.ToJsonString(), ctx.Request);
                ctx.HasTstructData = HasTstructData(ctx, data, fields.TransId);
            }

            var saveInput = new JsonObject
            {
                ["axpapp"] = fields.AxpApp,
                ["username"] = ctx.UserName,
                ["password"] = ctx.Password,
                ["seed"] = string.Empty,
                ["trace"] = ctx.Trace,
                ["recordid"] = "0",
                ["changedrows"] = new JsonObject(),
            };

            if (replaceKeyField)
            {
                ReplaceKeyField(ctx, serviceCall, data);
            }

            return await SaveFormAsync(ctx, GetSaveFormPayLoad(saveInput, fields.TransId, UserDataRecData(data)), fields.TransId, serviceCall);
        }

        /// <summary>RemovePair(keyfield) + AddPair(keyfield, keyvalue): the request's key value replaces the form's.</summary>
        private static void ReplaceKeyField(PegActionsContext ctx, string serviceCall, JsonObject data)
        {
            string keyField = J(ctx, serviceCall, "keyfield");
            data.Remove(keyField);
            data.Add(keyField, J(ctx, serviceCall, "keyvalue"));
        }

        private static PegRowCursor? Cursor(List<DataRow>? rows) => rows == null ? null : new PegRowCursor(rows);

        // ---- Actions ----------------------------------------------------------------------

        /// <summary>AxApprove: approves a task, saves its userdata and creates the next tasks.</summary>
        public async Task<string> AxApproveAsync(PegActionsContext ctx, JsonObject request)
        {
            const string ServiceCall = "axapprove";
            try
            {
                ctx.AddPublishRMQObjToList = true;
                ctx.ServiceName = "AxApprove";
                ctx.Request = request;
                ActionFields fields = ReadRequiredFields(ctx, ServiceCall, readAxpApp: true, label => NotSpecified(ctx, label));
                ctx.Trace = "true";

                await LoadStructWithAmendmentFlagsAsync(ctx, ServiceCall, fields.TransId, readNextLevelTask: true);
                JsonObject? data = ReadUserData(ctx, ServiceCall);
                if (data != null)
                {
                    await SaveUserDataAsync(ctx, ServiceCall, fields, data, recordTaskData: true, replaceKeyField: true);
                }
                else
                {
                    await EnsureFormSessionAsync(ctx, ServiceCall, fields.TransId);
                }

                await AddRecToAxActiveTaskStatusAsync(ctx, ctx.Request, ServiceCall);
                string keyField = J(ctx, ServiceCall, "keyfield");
                string keyValue = J(ctx, ServiceCall, "keyvalue");
                string status = J(ctx, ServiceCall, "status");
                await PushNotificationNewAsync(ctx, fields.TaskId, fields.ProcessName, fields.TaskName, fields.TransId, keyField, keyValue);
                await GetAxPriorTaskDataAsync(ctx, fields.TaskId, fields.ProcessName, fields.TransId);
                await AddRecToAxActiveTasksAsync(ctx, Cursor(await GetNextTaskAsync(ctx, fields.TaskName, fields.ProcessName, fields.TransId)));
                string taskType = await GetTaskTypeAsync(fields.TaskId);
                await AddRecToAxProcessAsync(ctx, fields.ProcessName, fields.TaskName, taskType, fields.TaskId, fields.TransId, keyValue, status);
                await DoAutoForwardForSameUserAsync(ctx, fields.TaskId);
                if (ctx.IsAmendmentProcess && ctx.IsFinalApproval)
                {
                    await AcceptAmendAsync(ctx);
                }

                const string result = "{\"status\":\"success\",\"msg\":\"AxApprove completed successfully.\"}";
                if (ctx.AddPublishRMQObjToList)
                {
                    await PushMessagesToRMQAsync(ctx);
                }

                ctx.Struct = null;
                return result;
            }
            finally
            {
                ctx.AddPublishRMQObjToList = false;
            }
        }

        /// <summary>AxReject: rejects a task, saves its userdata and discards a pending amendment.</summary>
        public async Task<string> AxRejectAsync(PegActionsContext ctx, JsonObject request)
        {
            const string ServiceCall = "axreject";
            try
            {
                ctx.AddPublishRMQObjToList = true;
                ctx.ServiceName = "AxReject";
                ctx.Request = request;
                ActionFields fields = ReadRequiredFields(ctx, ServiceCall, readAxpApp: true, label => NotSpecifiedJson(ctx, label));
                ctx.Trace = "true";

                string keyField = J(ctx, ServiceCall, "keyfield");
                ctx.GlobKeyValue = J(ctx, ServiceCall, "keyvalue");
                await LoadStructWithAmendmentFlagsAsync(ctx, ServiceCall, fields.TransId);
                JsonObject? data = ReadUserData(ctx, ServiceCall);
                if (data != null)
                {
                    await SaveUserDataAsync(ctx, ServiceCall, fields, data, recordTaskData: true, replaceKeyField: false);
                }
                else
                {
                    await EnsureFormSessionAsync(ctx, ServiceCall, fields.TransId);
                }

                await AddRecToAxActiveTaskStatusAsync(ctx, ctx.Request, ServiceCall);
                string taskType = await GetTaskTypeAsync(fields.TaskId);
                await AddRecToAxProcessAsync(ctx, fields.ProcessName, fields.TaskName, taskType, fields.TaskId, fields.TransId, ctx.GlobKeyValue, fields.Status);
                if (ctx.IsAmendmentProcess)
                {
                    await DiscardAmendAsync(ctx);
                }

                await PushNotificationNewAsync(ctx, fields.TaskId, fields.ProcessName, fields.TaskName, fields.TransId, keyField, ctx.GlobKeyValue);
                const string result = "{\"status\":\"success\",\"msg\":\"AxReject completed successfully.\"}";
                if (ctx.AddPublishRMQObjToList)
                {
                    await PushMessagesToRMQAsync(ctx);
                }

                ctx.Struct = null;
                return result;
            }
            finally
            {
                ctx.AddPublishRMQObjToList = false;
            }
        }

        /// <summary>
        /// AxForward: forwards a task to the next task of the same index. The Pascal set dbm to nil
        /// before its first query, so every call failed and the failure was swallowed (nil
        /// result); the port runs the routine as written and raises its failures.
        /// </summary>
        public async Task<JsonObject> AxForwardAsync(PegActionsContext ctx, JsonObject request)
        {
            const string ServiceCall = "axforward";
            ctx.ServiceName = "AxForward";
            ctx.Request = request;
            JsonObject? failure = ValidateWithPassword(ctx, ServiceCall, out ActionFields fields);
            if (failure != null)
            {
                return failure;
            }

            // Intentional parity deviation (ADR 0007): find the forward target before any write;
            // without one the task would close as 'forwarded' with no next task.
            PegRowCursor forwardTo = await GetNextTaskForAxForwardAsync(fields.TaskName, fields.ProcessName, fields.TransId);
            if (forwardTo.Eof)
            {
                throw new InvalidOperationException(NoForwardTaskMessage(fields.TaskName, fields.ProcessName));
            }

            ctx.Trace = "true";
            ctx.Struct = await _forms.LoadStructAsync(ctx, fields.TransId);
            JsonObject? data = ReadUserData(ctx, ServiceCall);
            if (data != null)
            {
                await SaveUserDataAsync(ctx, ServiceCall, fields, data, recordTaskData: true, replaceKeyField: false);
            }
            else
            {
                await EnsureFormSessionAsync(ctx, ServiceCall, fields.TransId);
            }

            await AddRecToAxActiveTaskStatusAsync(ctx, ctx.Request, ServiceCall);
            string keyField = J(ctx, ServiceCall, "keyfield").Trim();
            string keyValue = J(ctx, ServiceCall, "keyvalue").Trim();
            await PushNotificationNewAsync(ctx, fields.TaskId, fields.ProcessName, fields.TaskName, fields.TransId, keyField, keyValue);

            // The forwarded task keeps the active index, so the flow continues from it on return.
            await AddRecToAxActiveTasksAsync(ctx, forwardTo);
            ctx.Struct = null;
            return ParseObject("{\"status\":\"success\",\"msg\":\"AxForward completed successfully.\"}");
        }

        /// <summary>AxCheck: marks a task checked, saves its userdata and creates the next tasks.</summary>
        public async Task<string> AxCheckAsync(PegActionsContext ctx, JsonObject request)
        {
            const string ServiceCall = "axcheck";
            try
            {
                ctx.AddPublishRMQObjToList = true;
                ctx.ServiceName = "AxCheck";
                ctx.Request = request;
                ActionFields fields = ReadRequiredFields(ctx, ServiceCall, readAxpApp: false, label => NotSpecified(ctx, label));
                ctx.Trace = "true";

                await LoadStructWithAmendmentFlagsAsync(ctx, ServiceCall, fields.TransId);
                JsonObject? data = ReadUserData(ctx, ServiceCall);
                if (data != null)
                {
                    await SaveUserDataAsync(ctx, ServiceCall, fields, data, recordTaskData: true, replaceKeyField: false);
                }
                else
                {
                    await EnsureFormSessionAsync(ctx, ServiceCall, fields.TransId);
                }

                await AddRecToAxActiveTaskStatusAsync(ctx, ctx.Request, ServiceCall);
                string keyField = J(ctx, ServiceCall, "keyfield");
                string keyValue = J(ctx, ServiceCall, "keyvalue");
                string status = J(ctx, ServiceCall, "status");
                await PushNotificationNewAsync(ctx, fields.TaskId, fields.ProcessName, fields.TaskName, fields.TransId, keyField, keyValue);
                await GetAxPriorTaskDataAsync(ctx, fields.TaskId, fields.ProcessName, fields.TransId);
                await AddRecToAxActiveTasksAsync(ctx, Cursor(await GetNextTaskAsync(ctx, fields.TaskName, fields.ProcessName, fields.TransId)));
                string taskType = await GetTaskTypeAsync(fields.TaskId);
                await AddRecToAxProcessAsync(ctx, fields.ProcessName, fields.TaskName, taskType, fields.TaskId, fields.TransId, keyValue, status);
                await DoAutoForwardForSameUserAsync(ctx, fields.TaskId);
                const string result = "{\"status\":\"success\",\"msg\":\"AxCheck completed successfully.\"}";
                if (ctx.AddPublishRMQObjToList)
                {
                    await PushMessagesToRMQAsync(ctx);
                }

                ctx.Struct = null;
                return result;
            }
            finally
            {
                ctx.AddPublishRMQObjToList = false;
            }
        }

        /// <summary>
        /// AxReturn: returns a task to the initiator (returnto 0), the prior index (returnto 1) or a
        /// named level (returnleveltask). The Pascal set dbm to nil before StartTransaction, so
        /// every call failed; the port runs the routine as written and raises its failures.
        /// </summary>
        public async Task<JsonObject> AxReturnAsync(PegActionsContext ctx, JsonObject request)
        {
            const string ServiceCall = "axreturn";
            try
            {
                ctx.AddPublishRMQObjToList = true;
                ctx.ServiceName = "AxReturn";
                ctx.Request = request;
                JsonObject? failure = ValidateWithPassword(ctx, ServiceCall, out ActionFields fields);
                if (failure != null)
                {
                    return failure;
                }

                // returnto: 0 returns to the initiator, 1 to the prior index / previous level user.
                string returnToIndex = J(ctx, ServiceCall, "returnto").Trim();
                if (returnToIndex == string.Empty)
                {
                    returnToIndex = "0";
                }

                ctx.Trace = "true";
                await LoadStructWithAmendmentFlagsAsync(ctx, ServiceCall, fields.TransId);
                ctx.PEGReturnLvlTaskName = J(ctx, ServiceCall, "returnleveltask");
                JsonObject? data = ReadUserData(ctx, ServiceCall);
                if (data != null)
                {
                    await SaveUserDataAsync(ctx, ServiceCall, fields, data, recordTaskData: true, replaceKeyField: false);
                }
                else
                {
                    await EnsureFormSessionAsync(ctx, ServiceCall, fields.TransId);
                }

                await AddRecToAxActiveTaskStatusAsync(ctx, ctx.Request, ServiceCall);
                string keyField = J(ctx, ServiceCall, "keyfield").Trim();
                string keyValue = J(ctx, ServiceCall, "keyvalue").Trim();
                await PushNotificationNewAsync(ctx, fields.TaskId, fields.ProcessName, fields.TaskName, fields.TransId, keyField, keyValue);
                await GetPriorTaskAsync(ctx, fields.TaskId, fields.TaskName, fields.ProcessName, fields.TransId, returnToIndex);

                List<DataRow> nextTasks;
                if (ctx.PEGReturnLvlTaskName.Trim() != string.Empty)
                {
                    nextTasks = await GetAnyLevelTaskForAxReturnAsync(ctx, fields.ProcessName, ctx.PEGReturnLvlTaskName, ctx.GlobKeyValue);
                }
                else if (returnToIndex == "0")
                {
                    nextTasks = await GetNextTaskForAxReturn_NewAsync(ctx, fields.ProcessName, ctx.AxTaskPriorTask, ctx.AxTaskPriorIndex,
                        fields.TransId, ctx.GlobKeyValue);
                }
                else
                {
                    nextTasks = await GetNextTaskForAxReturnToPriorIndexAsync(ctx, fields.ProcessName, ctx.AxTaskPriorTask, ctx.AxTaskPriorIndex,
                        fields.TransId, ctx.GlobKeyValue);
                }

                await AddRecToAxActiveTasksAsync(ctx, Cursor(nextTasks));
                string taskType = await GetTaskTypeAsync(fields.TaskId);
                await AddRecToAxProcessAsync(ctx, fields.ProcessName, fields.TaskName, taskType, fields.TaskId, fields.TransId, ctx.GlobKeyValue, fields.Status);

                JsonObject result = ParseObject("{\"status\":\"success\",\"msg\":\"AxReturn completed successfully.\"}");
                if (ctx.AddPublishRMQObjToList)
                {
                    await PushMessagesToRMQAsync(ctx);
                }

                ctx.Struct = null;
                return result;
            }
            finally
            {
                ctx.AddPublishRMQObjToList = false;
            }
        }

        /// <summary>AxSkip: skips a task (no notification) and creates the next tasks.</summary>
        public async Task<string> AxSkipAsync(PegActionsContext ctx, JsonObject request)
        {
            const string ServiceCall = "axskip";
            ctx.ServiceName = "AxSkip";
            ctx.Request = request;
            ActionFields fields = ReadRequiredFields(ctx, ServiceCall, readAxpApp: true, label => NotSpecified(ctx, label));
            ctx.Trace = J(ctx, ServiceCall, "trace").Trim();
            if (ctx.DebugActive)
            {
                ctx.Trace = "true";
            }

            await LoadStructWithAmendmentFlagsAsync(ctx, ServiceCall, fields.TransId);
            JsonObject? data = ReadUserData(ctx, ServiceCall);
            if (data != null)
            {
                // AxSkip neither records the data nor re-checks it for form fields.
                await SaveUserDataAsync(ctx, ServiceCall, fields, data, recordTaskData: false, replaceKeyField: true);
            }
            else
            {
                await EnsureFormSessionAsync(ctx, ServiceCall, fields.TransId);
            }

            await AddRecToAxActiveTaskStatusAsync(ctx, ctx.Request, ServiceCall);
            string keyValue = J(ctx, ServiceCall, "keyvalue");
            ctx.GlobKeyValue = keyValue;
            string status = J(ctx, ServiceCall, "status");
            await GetAxPriorTaskDataAsync(ctx, fields.TaskId, fields.ProcessName, fields.TransId);
            await AddRecToAxActiveTasksAsync(ctx, Cursor(await GetNextTaskAsync(ctx, fields.TaskName, fields.ProcessName, fields.TransId)));
            string taskType = await GetTaskTypeAsync(fields.TaskId);
            await AddRecToAxProcessAsync(ctx, fields.ProcessName, fields.TaskName, taskType, fields.TaskId, fields.TransId, keyValue, status);
            await DoAutoForwardForSameUserAsync(ctx, fields.TaskId);
            ctx.Struct = null;
            return "{\"status\":\"success\",\"msg\":\"AxSkip completed successfully.\"}";
        }

        /// <summary>
        /// AxRecall: recalls a task to the prior index (the return routines with returnto 1).
        /// The Pascal swallowed failures after its rollback; the port raises them.
        /// </summary>
        public async Task<JsonObject> AxRecallAsync(PegActionsContext ctx, JsonObject request)
        {
            const string ServiceCall = "axrecall";
            try
            {
                ctx.AddPublishRMQObjToList = true;
                ctx.ServiceName = "AxRecall";
                ctx.Request = request;
                JsonObject? failure = ValidateWithPassword(ctx, ServiceCall, out ActionFields fields);
                if (failure != null)
                {
                    return failure;
                }

                ctx.Trace = "true";
                await LoadStructWithAmendmentFlagsAsync(ctx, ServiceCall, fields.TransId);
                JsonObject? data = ReadUserData(ctx, ServiceCall);
                if (data != null)
                {
                    await SaveUserDataAsync(ctx, ServiceCall, fields, data, recordTaskData: true, replaceKeyField: false);
                }
                else
                {
                    await EnsureFormSessionAsync(ctx, ServiceCall, fields.TransId);
                }

                await AddRecToAxActiveTaskStatusAsync(ctx, ctx.Request, ServiceCall);
                string keyField = J(ctx, ServiceCall, "keyfield").Trim();
                string keyValue = J(ctx, ServiceCall, "keyvalue").Trim();
                await PushNotificationNewAsync(ctx, fields.TaskId, fields.ProcessName, fields.TaskName, fields.TransId, keyField, keyValue);

                const string RecallToIndex = "1"; // reuses the return-to-prior-index routines
                await GetPriorTaskAsync(ctx, fields.TaskId, fields.TaskName, fields.ProcessName, fields.TransId, RecallToIndex);
                List<DataRow> nextTasks = await GetNextTaskForAxReturnToPriorIndexAsync(ctx, fields.ProcessName, ctx.AxTaskPriorTask,
                    ctx.AxTaskPriorIndex, fields.TransId, ctx.GlobKeyValue);
                await AddRecToAxActiveTasksAsync(ctx, Cursor(nextTasks));
                string taskType = await GetTaskTypeAsync(fields.TaskId);
                await AddRecToAxProcessAsync(ctx, fields.ProcessName, fields.TaskName, taskType, fields.TaskId, fields.TransId, ctx.GlobKeyValue, fields.Status);

                JsonObject result = ParseObject("{\"status\":\"success\",\"msg\":\"AxRecall completed successfully.\"}");
                if (ctx.AddPublishRMQObjToList)
                {
                    await PushMessagesToRMQAsync(ctx);
                }

                ctx.Struct = null;
                return result;
            }
            finally
            {
                ctx.AddPublishRMQObjToList = false;
            }
        }

        /// <summary>AxSend: saves the userdata and transfers the task to sendtouser (comma list).</summary>
        public async Task<string> AxSendAsync(PegActionsContext ctx, JsonObject request)
        {
            const string ServiceCall = "axsend";
            try
            {
                ctx.Request = request;
                string transId = J(ctx, ServiceCall, "transid").Trim();
                if (transId == string.Empty)
                {
                    throw NotSpecifiedJson(ctx, "Transid");
                }

                string taskId = J(ctx, ServiceCall, "taskid").Trim();
                if (taskId == string.Empty)
                {
                    throw NotSpecifiedJson(ctx, "TaskId");
                }

                ctx.GlobTaskId = taskId;
                string toActor = J(ctx, ServiceCall, "sendtoactor").Trim();
                string toUser = J(ctx, ServiceCall, "sendtouser").Trim();
                if (toUser == string.Empty)
                {
                    throw NotSpecifiedJson(ctx, "sendtouser");
                }

                string comments = J(ctx, ServiceCall, "comments").Trim();
                ctx.AxSend = true;
                ctx.Struct = await _forms.LoadStructAsync(ctx, transId);
                JsonObject? data = ReadUserData(ctx, ServiceCall);
                if (data != null)
                {
                    ctx.HasTstructData = HasTstructData(ctx, data, transId);
                }

                // AxSend reads 'axapp' (sic), username, password and seed from the request.
                var saveInput = new JsonObject
                {
                    ["axpapp"] = J(ctx, ServiceCall, "axapp"),
                    ["username"] = J(ctx, ServiceCall, "username"),
                    ["password"] = J(ctx, ServiceCall, "password"),
                    ["seed"] = J(ctx, ServiceCall, "seed"),
                    ["trace"] = ctx.Trace,
                    ["recordid"] = "0",
                    ["changedrows"] = new JsonObject(),
                };

                string recData;
                if (data != null)
                {
                    ReplaceKeyField(ctx, ServiceCall, data);
                    recData = UserDataRecData(data);
                }
                else
                {
                    recData = "[]";
                }

                await SaveFormAsync(ctx, GetSaveFormPayLoad(saveInput, transId, recData), transId, ServiceCall);
                return await TransferPEGTaskAsync(ctx, transId, taskId, toUser, toActor, comments);
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException("Error in AxSend " + ex.Message, ex);
            }
            finally
            {
                ctx.Struct = null;
                ctx.AxSend = false;
            }
        }

        /// <summary>
        /// AxWithdraw: closes every open task of the record with the given status and records the
        /// withdrawal. Returns '' when the task is not found.
        /// </summary>
        public async Task<string> AxWithdrawAsync(PegActionsContext ctx, JsonObject? request)
        {
            const string ServiceCall = "axwithdraw";
            if (request == null)
            {
                throw new ArgumentException("Invalid request payload.", nameof(request));
            }

            string taskId = GetJsonValue(request, ServiceCall, "taskid").Trim();
            if (taskId == string.Empty)
            {
                throw new InvalidOperationException("TaskId not specified in the service request.");
            }

            ctx.UserName = GetJsonValue(request, ServiceCall, "username").Trim();
            string status = GetJsonValue(request, ServiceCall, "status").Trim();
            ctx.GlobStatusText = GetJsonValue(request, ServiceCall, "statustext").Trim();
            ctx.GlobStatusReason = GetJsonValue(request, ServiceCall, "statusreason").Trim();

            List<DataRow>? rows = await GetTaskDatasetAsync(taskId, addToUserCond: false);
            if (rows == null || rows.Count == 0)
            {
                return string.Empty;
            }

            DataRow row = rows[0];
            taskId = Str(row, "TaskId");
            string transId = Str(row, "Transid");
            string processName = Str(row, "ProcessName");
            string taskName = Str(row, "TaskName");
            string taskType = Str(row, "Tasktype");
            string keyValue = Str(row, "Keyvalue");
            ctx.GlobTaskId = taskId;
            ctx.TransType = transId;
            ctx.AxRecordId = await GetRecIDUsingTaskIdAsync(taskId);
            ctx.Struct ??= await _forms.LoadStructAsync(ctx, transId);
            await WithDrawProcessAsync(ctx, transId, keyValue, status);
            await AddRecToAxProcessAsync(ctx, processName, taskName, taskType, taskId, transId, keyValue, status);
            return "{\"status\":\"success\",\"msg\":\"AxWithdraw completed successfully.\"}";
        }

        /// <summary>WithDrawProcess: writes <paramref name="status"/> for every open task of the record.</summary>
        public async Task WithDrawProcessAsync(PegActionsContext ctx, string transId, string keyValue, string status)
        {
            List<DataRow> rows = await QueryAsync(
                "SELECT a.* FROM AxActiveTasks a " +
                "LEFT JOIN AxActiveTaskStatus s ON a.taskid = s.taskid " +
                "                               AND a.transid = s.transid " +
                "                               AND a.keyfield = s.keyfield " +
                "                               AND a.keyvalue = s.keyvalue " +
                $"WHERE a.transid = {Q(transId)} " +
                $"  AND a.keyvalue = {Q(keyValue)} " +
                "  AND s.taskstatus IS NULL");
            foreach (DataRow row in rows)
            {
                await AddRecToAxActiveTaskStatusFromXDSAsync(ctx, row, status);
            }
        }

        // ---- Transfer and escalation ---------------------------------------------------

        /// <summary>
        /// TransferPEGTask: closes the task as 'transferred' and assigns a copy to each user of
        /// the comma list <paramref name="toUser"/>.
        /// </summary>
        public async Task<string> TransferPEGTaskAsync(PegActionsContext ctx, string transId, string taskId, string toUser, string toActor, string comments)
        {
            try
            {
                if (toUser.Trim() == string.Empty)
                {
                    throw new InvalidOperationException("TransferPEGTask/ ToUser is empty. Taskid : " + taskId);
                }

                ctx.TransType = transId;
                List<DataRow>? rows = await GetTaskDatasetAsync(taskId);
                if (rows == null || rows.Count == 0)
                {
                    throw new InvalidOperationException("No Task found for the TaskId " + taskId);
                }

                ctx.AxRecordId = await GetRecIDUsingTaskIdAsync(taskId);
                ctx.AxSendToActor = toActor;
                ctx.AxSendToComments = comments;
                await AddRecToAxActiveTaskStatusFromXDSAsync(ctx, rows[0], "transferred");
                for (int index = 1; GetNthString(toUser, index) is var user && user != string.Empty; index++)
                {
                    await AddRecToAxActiveTasksAsync(ctx, rows, string.Empty, user);
                }

                return "{\"status\":\"success\",\"msg\":\"Task Transferred successfully.\"}";
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException("Error in TransferPEGTask " + ex.Message, ex);
            }
        }

        /// <summary>
        /// ForwardPEGTask (reminders and escalations): closes the task as 'forwarded' and assigns
        /// it per <paramref name="actionFlag"/>. With the V2 reminders the escalation target is a
        /// comma list of users, one task each.
        /// </summary>
        public async Task<string> ForwardPEGTaskAsync(PegActionsContext ctx, string taskId, int actionFlag, string escalateToActor = "")
        {
            try
            {
                List<DataRow>? rows = await GetTaskDatasetAsync(taskId);
                if (rows == null || rows.Count == 0)
                {
                    throw new InvalidOperationException("No Task found for the TaskId " + taskId);
                }

                await AddRecToAxActiveTaskStatusFromXDSAsync(ctx, rows[0], "forwarded");
                string flag = actionFlag.ToString(System.Globalization.CultureInfo.InvariantCulture);
                if (ctx.IsPEGRemindEscalateV2)
                {
                    for (int index = 1; GetNthString(escalateToActor, index) is var user && user != string.Empty; index++)
                    {
                        await AddRecToAxActiveTasksAsync(ctx, rows, flag, user);
                    }
                }
                else
                {
                    await AddRecToAxActiveTasksAsync(ctx, rows, flag, escalateToActor);
                }

                return "{\"status\":\"success\",\"msg\":\"Forwarded successfully.\"}";
            }
            catch (Exception ex)
            {
                throw new InvalidOperationException("Error in ForwardPEGTask " + ex.Message, ex);
            }
        }

        // ---- Chained approvals -------------------------------------------------------

        /// <summary>
        /// PreparePEGAxPEGActionsRequestPayload: the request a generated action (auto approval,
        /// bulk approval, auto forward) sends to AxApprove.
        /// </summary>
        public async Task<JsonObject> PreparePEGAxPEGActionsRequestPayloadAsync(PegActionsContext ctx, string service, string status,
            string transId, string taskId, string processName, string taskName, string keyField, string keyValue, string toUser = "")
        {
            var inner = new JsonObject
            {
                ["redisportno"] = string.Empty,
                ["redisserver"] = string.Empty,
                ["redispwd"] = string.Empty,
                ["axpapp"] = ctx.AppName,
                ["username"] = ctx.SessionUserName,
                ["seed"] = ctx.DebugActive ? "True" : string.Empty,
                ["trace"] = string.Empty,
                ["transid"] = transId,
                ["taskid"] = taskId,
                ["taskname"] = taskName,
                ["processname"] = processName,
                ["keyfield"] = keyField,
                ["keyvalue"] = keyValue,
                ["status"] = status,
            };

            if (ctx.IsAmendment)
            {
                inner["isamendment"] = "true";
                inner["recordid"] = await GetRecIDAsync(processName, transId, keyValue);
            }

            if (ctx.IsPEGAttached)
            {
                inner["ispeg"] = "true";
            }

            if (ctx.AxBulkStatusText != string.Empty)
            {
                ctx.GlobStatusText = ctx.AxBulkStatusText;
            }

            inner["statustext"] = ctx.GlobStatusText;
            if (ctx.AxBulkStatusReason != string.Empty)
            {
                ctx.GlobStatusReason = ctx.AxBulkStatusReason;
            }

            inner["statusreason"] = ctx.GlobStatusReason;
            if (toUser.Trim() != string.Empty)
            {
                inner["sendtouser"] = toUser; // only for AxSend
            }

            inner["userdata"] = new JsonObject();
            return new JsonObject
            {
                [service] = inner,
                ["globalvars"] = new JsonObject(),
                ["uservars"] = new JsonObject(),
            };
        }

        /// <summary>DoPEGApproval: approves the task through AxApprove; failures are only logged.</summary>
        public async Task DoPEGApprovalAsync(PegActionsContext ctx, string transId, string taskId, string processName, string taskName,
            string keyField, string keyValue)
        {
            try
            {
                JsonObject request = await PreparePEGAxPEGActionsRequestPayloadAsync(ctx, "axapprove", "approved", transId, taskId,
                    processName, taskName, keyField, keyValue);
                string result = await AxApproveAsync(ctx, request);
                Log.Debug("DoPEGApproval/PEGActionResult : {Result}", result);
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "AxPEGActions/DoPEGApproval Error");
            }
        }

        /// <summary>DoAutoApprovalForOrphanTasks: approves a grouped task nobody was assigned to.</summary>
        public async Task DoAutoApprovalForOrphanTasksAsync(PegActionsContext ctx, string transId, string taskId, string processName,
            string taskName, string keyField, string keyValue)
        {
            try
            {
                if (await IsOrphanApprovalTasksExistsAsync(taskId))
                {
                    await DoPEGApprovalAsync(ctx, transId, taskId, processName, taskName, keyField, keyValue);
                }
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "AxPEGActions/DoAutoApprovalForOrphanTasks Error");
            }
        }

        /// <summary>IsOrphanApprovalTasksExists: the task is grouped and has no user.</summary>
        public async Task<bool> IsOrphanApprovalTasksExistsAsync(string taskId) =>
            await GetDataRowCountAsync("AxActiveTasks", "TaskId",
                $" TaskId = {Q(taskId)} and  ( (ToUser = '') or (ToUser is null) ) and lower(Grouped) = 't' ", string.Empty) > 0;

        /// <summary>
        /// CallPEGApproveUsingTaskId: approves a task by id (auto approval). The status texts and
        /// the auto-approval flag are cleared afterwards.
        /// </summary>
        public async Task CallPEGApproveUsingTaskIdAsync(PegActionsContext ctx, string taskId)
        {
            try
            {
                List<DataRow>? rows = await GetTaskDatasetAsync(taskId, addToUserCond: false);
                if (rows == null || rows.Count == 0)
                {
                    return;
                }

                DataRow row = rows[0];
                string id = Str(row, "TaskId");
                string transId = Str(row, "Transid");
                ctx.GlobTaskId = id;
                ctx.TransType = transId;
                ctx.AxRecordId = await GetRecIDUsingTaskIdAsync(id);
                if (ctx.AutoApproval)
                {
                    ctx.GlobStatusText = "The task was automatically forwarded.";
                    ctx.GlobStatusReason = "The task was automatically forwarded because Auto Approval was enabled for this task.";
                }

                await DoPEGApprovalAsync(ctx, transId, id, Str(row, "ProcessName"), Str(row, "TaskName"), Str(row, "KeyField"), Str(row, "Keyvalue"));
            }
            finally
            {
                ctx.AutoApproval = false;
                ctx.GlobStatusText = string.Empty;
                ctx.GlobStatusReason = string.Empty;
            }
        }

        /// <summary>
        /// TASBPegObj.CallPEGApproveUsingTaskId: approves the task with a new TAxPEGActions for the
        /// form's transid (Sdef). On auto approval the form runtime is recreated (the levels may be
        /// of different transids) and the final-approval flag is copied back. Errors are only logged.
        /// </summary>
        public async Task CallPEGApproveUsingTaskIdOnChildAsync(PegActionsContext ctx, string taskId)
        {
            Log.Debug("CallPEGApproveUsingTaskId starts...");
            try
            {
                PegStructInfo sdef = RequireStruct(ctx, "CallPEGApproveUsingTaskId");
                PegActionsContext actions = ChildContext(ctx, sdef.TransId, ctx.AutoApproval ? null : ctx.HostFormSession);
                actions.IsAmendment = sdef.IsAmendmentEnabled;
                actions.IsPEGAttached = sdef.IsPegAttached;
                actions.AutoApproval = ctx.AutoApproval;
                await CallPEGApproveUsingTaskIdAsync(actions, taskId);
                if (ctx.AutoApproval)
                {
                    ctx.IsFinalApproval = actions.IsFinalApproval;
                }
            }
            catch (Exception e)
            {
                Log.Debug("Error in CallPEGApproveUsingTaskId {Message}", e.Message);
            }

            Log.Debug("CallPEGApproveUsingTaskId ends.");
        }

        /// <summary>
        /// DoAutoForwardForSameUser: after an action, approves the open check/approve tasks of the
        /// record whose user is the user who acted. Failures are only logged.
        /// </summary>
        public async Task DoAutoForwardForSameUserAsync(PegActionsContext ctx, string taskId)
        {
            try
            {
                ctx.UserName = ctx.SessionUserName;
                ctx.GlobStatusText = string.Empty;
                ctx.GlobStatusReason = string.Empty;
                List<DataRow>? rows = await GetTaskDatasetAsync(taskId, addToUserCond: false);
                if (rows == null || rows.Count == 0)
                {
                    return;
                }

                DataRow row = rows[0];
                ctx.GlobTaskId = Str(row, "TaskId");
                ctx.TransType = Str(row, "Transid");
                await AutoForwardTaskIfSameUserFoundAsync(ctx, Str(row, "ProcessName"), Str(row, "Keyvalue"));
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "AxPEGActions/DoAutoForwardForSameUser Error");
            }
        }

        /// <summary>
        /// AutoForwardTaskIfSameUserFound: approves every open check/approve task of the record
        /// whose from-user is its to-user. As in the Pascal, a check task gets an 'axcheck'
        /// request that is still sent to AxApprove, which finds no 'axapprove' section and fails
        /// on the missing username; the failure reaches DoAutoForwardForSameUser, which logs it.
        /// </summary>
        public async Task AutoForwardTaskIfSameUserFoundAsync(PegActionsContext ctx, string processName, string keyValue)
        {
            List<DataRow> rows = await QueryAsync(
                "SELECT a.* FROM AxActiveTasks a LEFT JOIN AxActiveTaskStatus s " +
                "ON a.taskid = s.taskid " +
                "AND a.transid = s.transid " +
                "AND a.keyfield = s.keyfield " +
                "AND a.keyvalue = s.keyvalue WHERE " +
                $"a.processname = {Q(processName)} AND " +
                $"a.keyvalue = {Q(keyValue)} AND " +
                "a.fromuser = a.touser AND " +
                "lower(a.tasktype) in ('check','approve') AND " +
                "s.taskstatus IS null ");

            string service = string.Empty;
            string status = string.Empty;
            foreach (DataRow row in rows)
            {
                string taskType = Str(row, "TaskType").ToLowerInvariant();
                if (taskType == "check")
                {
                    service = "axcheck";
                    status = "checked";
                }
                else if (taskType == "approve")
                {
                    service = "axapprove";
                    status = "approved";
                }

                ctx.GlobStatusText = "The task was automatically forwarded.";
                ctx.GlobStatusReason = "The task was automatically forwarded due to the presence of the same \"To user\" in both the current and next levels.";
                JsonObject request = await PreparePEGAxPEGActionsRequestPayloadAsync(ctx, service, status, Str(row, "Transid"), Str(row, "TaskId"),
                    Str(row, "ProcessName"), Str(row, "TaskName"), Str(row, "KeyField"), Str(row, "Keyvalue"));
                string result = await AxApproveAsync(ctx, request);
                Log.Debug("DoAutoForwardForSameUser/PEGActionResult : {Result}", result);
            }
        }

        // ---- Bulk approval ----------------------------------------------------------------

        /// <summary>
        /// DoBulkAxApprove: approves each task of the comma list in axapprove.taskid assigned to
        /// axapprove.username, with the request's status text and reason.
        /// </summary>
        public async Task DoBulkAxApproveAsync(PegActionsContext ctx, JsonObject? request)
        {
            const string ServiceCall = "axapprove";
            if (request == null)
            {
                throw new ArgumentException("Invalid request payload.", nameof(request));
            }

            try
            {
                string taskIds = GetJsonValue(request, ServiceCall, "taskid").Trim();
                if (taskIds == string.Empty)
                {
                    throw new InvalidOperationException("TaskId not specified in the service request.");
                }

                string userName = GetJsonValue(request, ServiceCall, "username").Trim();
                ctx.UserName = userName;
                ctx.AxBulkStatusText = GetJsonValue(request, ServiceCall, "statustext").Trim();
                ctx.AxBulkStatusReason = GetJsonValue(request, ServiceCall, "statusreason").Trim();

                List<DataRow>? rows = await GetBulkTaskDatasetAsync(taskIds, userName);
                if (rows == null)
                {
                    return;
                }

                foreach (DataRow row in rows)
                {
                    string taskId = Str(row, "TaskId");
                    string processName = Str(row, "ProcessName");
                    ctx.IsAmendment = await IsAmendProcessAsync(processName);
                    ctx.IsPEGAttached = !ctx.IsAmendment;
                    ctx.GlobTaskId = taskId;
                    ctx.Form = null; // load this task's record, not the previous task's
                    JsonObject approveRequest = await PreparePEGAxPEGActionsRequestPayloadAsync(ctx, "axapprove", "approved", Str(row, "Transid"),
                        taskId, processName, Str(row, "TaskName"), Str(row, "KeyField"), Str(row, "Keyvalue"));
                    string result = await AxApproveAsync(ctx, approveRequest);
                    Log.Debug("DoBulkAxApprove/PEGActionResult : {Result}", result);
                }
            }
            finally
            {
                ctx.IsAmendment = false;
                ctx.IsPEGAttached = false;
            }
        }

        /// <summary>
        /// GetBulkTaskDataset: the tasks of the comma list assigned to the user; null on error.
        /// Each id is now quoted on its own (the Pascal spliced the raw list into the IN clause).
        /// Oracle limits an IN list to 1000 values, as the Pascal noted.
        /// </summary>
        public async Task<List<DataRow>?> GetBulkTaskDatasetAsync(string taskIds, string userName)
        {
            try
            {
                string inList = string.Join(",", taskIds.Split(',').Select(Q));
                return await QueryAsync($"Select * from AxActiveTasks where  TaskId in ({inList}) and (ToUser = {Q(userName)}) ");
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "Error in GetBulkTaskDataset");
                return null;
            }
        }

        /// <summary>IsAmendProcess: the process master marks the process as an amendment process; false on error.</summary>
        public async Task<bool> IsAmendProcessAsync(string processName)
        {
            try
            {
                List<DataRow> rows = await QueryAsync(
                    "select amendment from axpdef_peg_processmaster app " +
                    $" where lower(caption) = {QL(processName)} and lower(amendment) = 't' ");
                return rows.Count > 0;
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "Error in IsAmendProcess");
                return false;
            }
        }

        // ---- Task lookups ----------------------------------------------------------------

        /// <summary>GetPEGTaskID: the latest task id of the task for the record; '0' when none.</summary>
        public async Task<string> GetPEGTaskIDAsync(string processName, string taskName, string transId, string keyValue)
        {
            List<DataRow> rows = await QueryAsync(
                $"select TaskId from AxActiveTasks a where lower(ProcessName)={QL(processName)} and lower(TaskName)={QL(taskName)} " +
                $"and lower(Transid)={QL(transId)} and lower(KeyValue)={QL(keyValue)} order by eventdatetime desc ");
            return rows.Count > 0 ? Str(rows[0], "TaskId") : "0";
        }

        /// <summary>GetUserNameFromAxActiveTasks: the first assigned user of the task; '' on error.</summary>
        public async Task<string> GetUserNameFromAxActiveTasksAsync(string taskId)
        {
            try
            {
                List<DataRow> rows = await QueryAsync(
                    $"Select ToUser from AxActiveTasks where  TaskId = {QL(taskId)} and ((ToUser is Not Null) or (ToUser <> '')) order by eventdatetime asc");
                return rows.Count > 0 ? Str(rows[0], "ToUser") : string.Empty;
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "Error in GetUserNameFromAxActiveTasks");
                return string.Empty;
            }
        }
    }
}
