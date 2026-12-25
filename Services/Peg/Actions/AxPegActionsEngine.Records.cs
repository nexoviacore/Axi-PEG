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
    // Routines of TAxPEGActions that write workflow records.
    public sealed partial class AxPegActionsEngine
    {
        /// <summary>
        /// UpdateIntermediateMakeTasksPEGTables: on a final action, copies the status to the
        /// axpeg_&lt;transid&gt; table of every other active make task of the process.
        /// </summary>
        public async Task UpdateIntermediateMakeTasksPEGTablesAsync(PegActionsContext ctx, string transId, string processName,
            string keyValue, string withdrawn, string status, string statusText)
        {
            try
            {
                List<DataRow> rows = await QueryAsync(
                    $"Select transid from axprocessdefv2 where lower(processname) = {QL(processName)}" +
                    " and lower(tasktype) = 'make' " +
                    $" and lower(transid) <> {QL(transId)}" +
                    " and lower(active) = 't' ");
                foreach (DataRow row in rows)
                {
                    string makeTransId = Str(row, "Transid");
                    await ExecAsync($"Update axpeg_{Ident(makeTransId)} set Status ={Num(status)},StatusText={Q(statusText)}" +
                                    $",Withdrawn={Q(withdrawn)} Where lower(Processname) ={QL(processName)} and keyvalue ={Q(keyValue)}");
                }
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "Error in UpdateIntermediateMakeTasksPEGTables");
            }
        }

        /// <summary>
        /// UpdatePEGStatusInAxPegTransTable: status of the process for the record in
        /// axpeg_&lt;transid&gt; (1 final approval, 2 rejected, 3 withdrawn, 0 in progress).
        /// </summary>
        public async Task UpdatePEGStatusInAxPegTransTableAsync(PegActionsContext ctx, string processName, string taskName,
            string transId, string keyValue, string status)
        {
            if (ctx.AsbRestCopy)
            {
                await UpdatePEGStatusInAxPegTransTableRestAsync(ctx, processName, taskName, transId, keyValue, status);
                return;
            }

            string dbType = await DbTypeAsync();
            string tableName = "axpeg_" + Ident(transId);
            if (!await TableFoundAsync(tableName))
            {
                string createSql = dbType is "ms sql" or "mysql" or "postgre"
                    ? $"Create table {tableName}(EventDateTime varchar(30),Transid varchar(5),ProcessName varchar(200),KeyValue varchar(500), Recordid Numeric(16),Status Numeric(1),StatusText Varchar(4000),WithDrawn Varchar(1))"
                    : dbType == "oracle"
                        ? $"Create table {tableName}(EventDateTime varchar2(30),Transid varchar(5),ProcessName varchar2(200),KeyValue varchar2(500),Recordid Number(16),Status Number(1),StatusText Varchar2(4000),WithDrawn Varchar2(1))"
                        : string.Empty;
                try
                {
                    await ExecAsync(createSql);
                }
                catch (Exception ex)
                {
                    Log.Debug(ex, "Firing SQL {Sql} <error>", createSql);
                    return;
                }
            }

            string withdrawn = "F";
            var record = new XdsRecord();
            record.Submit("EventDateTime", GetPEGTaskEventDateTime(ctx), 'c');
            record.Submit("Transid", transId, 'c');
            record.Submit("ProcessName", processName, 'c');
            record.Submit("KeyValue", keyValue, 'c');
            record.Submit("Recordid", RecordIdText(ctx), 'n');

            bool updateOnFinalAction = true;
            string statusCode;
            string statusText;
            string lowerStatus = status.ToLowerInvariant();
            if (ctx.IsFinalApproval && lowerStatus == "approved")
            {
                statusCode = "1";
                statusText = "Task " + taskName + " is approved by " + ctx.UserName + ".";
            }
            else if (lowerStatus == "rejected")
            {
                statusCode = "2";
                statusText = "Task " + taskName + " is rejected by " + ctx.UserName + ".";
            }
            else if (lowerStatus == "withdrawn")
            {
                statusCode = "3";
                withdrawn = "T";
                statusText = ctx.GlobStatusText != string.Empty
                    ? ctx.GlobStatusText
                    : "Task " + taskName + " is withdrawn by " + ctx.UserName + ".";
            }
            else
            {
                statusCode = "0";
                statusText = processName + " process is in progress.";
                updateOnFinalAction = false;
            }

            record.Submit("Status", statusCode, 'n');
            record.Submit("StatusText", statusText, 'c');
            record.Submit("withdrawn", withdrawn, 'c');
            await AddOrEditAsync(tableName, $" ProcessName = {Q(processName)} and KeyValue = {Q(keyValue)}", record);

            if (updateOnFinalAction)
            {
                await UpdateIntermediateMakeTasksPEGTablesAsync(ctx, transId, processName, keyValue, withdrawn, statusCode, statusText);
            }
        }

        /// <summary>
        /// TASBPegObj.UpdatePEGStatusInAxPegTransTable: the table has no WithDrawn column, the
        /// record id is the form's last saved record, a withdrawal is status 6 with the fixed text,
        /// and the intermediate make-task tables always get withdrawn 'F'. Errors after the table
        /// check are logged and raised.
        /// </summary>
        private async Task UpdatePEGStatusInAxPegTransTableRestAsync(PegActionsContext ctx, string processName, string taskName,
            string transId, string keyValue, string status)
        {
            string dbType = await DbTypeAsync();
            string tableName = "axpeg_" + Ident(transId);
            if (!await TableFoundAsync(tableName))
            {
                string createSql = dbType is "ms sql" or "mysql" or "postgre"
                    ? $"Create table {tableName}(EventDateTime varchar(30),Transid varchar(5),ProcessName varchar(200),KeyValue varchar(500), Recordid Numeric(16),Status Numeric(1),StatusText Varchar(4000))"
                    : dbType == "oracle"
                        ? $"Create table {tableName}(EventDateTime varchar2(30),Transid varchar(5),ProcessName varchar2(200),KeyValue varchar2(500),Recordid Number(16),Status Number(1),StatusText Varchar2(4000))"
                        : string.Empty;
                try
                {
                    await ExecAsync(createSql);
                }
                catch (Exception ex)
                {
                    Log.Debug(ex, "Firing SQL {Sql} <error>", createSql);
                    return;
                }
            }

            try
            {
                var record = new XdsRecord();
                record.Submit("EventDateTime", GetPEGTaskEventDateTime(ctx), 'c');
                record.Submit("Transid", transId, 'c');
                record.Submit("ProcessName", processName, 'c');
                record.Submit("KeyValue", keyValue, 'c');
                record.Submit("Recordid", FloatToStr(RequireForm(ctx, "UpdatePEGStatusInAxPegTransTable").LastSavedRecordId), 'n');

                bool updateOnFinalAction = true;
                string statusCode;
                string statusText;
                string lowerStatus = status.ToLowerInvariant();
                if (ctx.IsFinalApproval && lowerStatus == "approved")
                {
                    statusCode = "1";
                    statusText = "Task " + taskName + " is approved by " + ctx.SessionUserName + ".";
                }
                else if (lowerStatus == "rejected")
                {
                    statusCode = "2";
                    statusText = "Task " + taskName + " is rejected by " + ctx.SessionUserName + ".";
                }
                else if (lowerStatus == "withdrawn")
                {
                    statusCode = "6";
                    statusText = "Task " + taskName + " is withdrawn by " + ctx.SessionUserName + ".";
                }
                else
                {
                    statusCode = "0";
                    statusText = processName + " process is in progress.";
                    updateOnFinalAction = false;
                }

                record.Submit("Status", statusCode, 'n');
                record.Submit("StatusText", statusText, 'c');
                await AddOrEditAsync(tableName, $" ProcessName = {Q(processName)} and KeyValue = {Q(keyValue)}", record);
                if (updateOnFinalAction)
                {
                    await UpdateIntermediateMakeTasksPEGTablesAsync(ctx, transId, processName, keyValue, "F", statusCode, statusText);
                }
            }
            catch (Exception ex)
            {
                Log.Debug("Error in UpdatePEGStatusInAxPegTransTable {Message}", ex.Message);
                throw;
            }
        }

        /// <summary>
        /// AddRecToAxProcess: appends the action to the process table named in the process
        /// master, then updates the axpeg_ status table and the primary table workflow status.
        /// Skipped tasks are not recorded.
        /// </summary>
        public async Task AddRecToAxProcessAsync(PegActionsContext ctx, string processName, string taskName, string taskType,
            string taskId, string transId, string keyValue, string status)
        {
            if (status.ToLowerInvariant() == "skipped")
            {
                return;
            }

            string processTable = await GetProcessTableAsync(processName);
            if (processTable == string.Empty)
            {
                Log.Debug("Process Table name not defined in the process master.");
                return;
            }

            var record = new XdsRecord();
            record.Submit("EventDateTime", GetPEGTaskEventDateTime(ctx), 'c');
            string recordTaskId = taskId == string.Empty ? await GenIdAsync() : taskId;
            record.Submit("TaskId", recordTaskId, 'c');
            record.Submit("Transid", transId, 'c');
            record.Submit("ProcessName", processName, 'c');
            record.Submit("TaskName", taskName, 'c');
            record.Submit("KeyValue", keyValue, 'c');
            record.Submit("TaskStatus", status, 'c');
            record.Submit("TaskType", taskType, 'c');
            record.Submit("UserName", ctx.SessionUserName, 'c');
            record.Submit("NextTask", string.Empty, 'c');

            string indexNo = string.Empty;
            string priorIndexNo = string.Empty;
            List<DataRow> details = await GetTaskDetailsAsync(recordTaskId);
            if (details.Count > 0)
            {
                record.Submit("KeyField", Str(details[0], "KeyField"), 'c');
                indexNo = Str(details[0], "IndexNo");
                priorIndexNo = Str(details[0], "PriorIndex");
                record.Submit("IndexNo", indexNo, 'n');
            }

            string displayTextDetails = string.Empty;
            if (ctx.IsPEGV2)
            {
                // The Pascal reads the timeline title here but never writes it to the process table.
                await GetTimeLineTitleAsync(processName, taskName, transId, indexNo);
                displayTextDetails = await GetDisplayTextDetailsAsync(recordTaskId);
            }

            record.Submit("displayicon", GetNthString(displayTextDetails, 1, "$#$"), 'c');
            record.Submit("displaytitle", GetNthString(displayTextDetails, 2, "$#$"), 'c');
            await AddOrEditAsync(Ident(processTable), "1=2", record);

            await UpdatePEGStatusInAxPegTransTableAsync(ctx, processName, taskName, transId, keyValue, status);
            await UpdateWFstatusInPrimaryTableAsync(ctx, indexNo, priorIndexNo, status);
        }

        /// <summary>
        /// UpdateWFstatusInPrimaryTable: app_level / app_desc / app_slevel on the form's primary
        /// table. 1 final approval, 2 checked, 3 returned, 4 approved (not final), 5 rejected,
        /// 6 withdrawn, 9 orphan, 0 created. Errors are re-raised.
        /// </summary>
        public async Task UpdateWFstatusInPrimaryTableAsync(PegActionsContext ctx, string pegIdxNo, string pegPriorIdxNo, string pegStatus)
        {
            string wfStatus = pegStatus.ToLowerInvariant();
            string appDesc;
            if (ctx.IsFinalApproval && wfStatus == "approved")
            {
                appDesc = "1";
            }
            else
            {
                appDesc = wfStatus switch
                {
                    "checked" => "2",
                    "returned" => "3",
                    "approved" => "4",
                    "rejected" => "5",
                    "withdrawn" => "6",
                    "orphan" => "9",
                    _ => "0",
                };
            }

            try
            {
                string primaryTable = Ident(RequireStruct(ctx, "UpdateWFstatusInPrimaryTable").PrimaryTable);
                await ExecAsync($"update {primaryTable} set app_level={Num(pegIdxNo)},app_desc={appDesc}," +
                                $"app_slevel={Num(pegPriorIdxNo)} where {primaryTable}id={Num(RecordIdText(ctx))}");
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "Error in UpdateWFstatusInPrimaryTable");
                throw;
            }
        }

        /// <summary>
        /// AddRecToAxActiveTaskStatus: records the action on a task from the request JSON
        /// (section <paramref name="serviceCall"/>). A new task id is generated when the
        /// request has none. Non-skipped V2 actions also snapshot the task params.
        /// </summary>
        public async Task AddRecToAxActiveTaskStatusAsync(PegActionsContext ctx, JsonObject? json, string serviceCall)
        {
            if (json == null)
            {
                return;
            }

            Log.Debug("Input : {Json}", json.ToJsonString());
            string Value(string key) => GetJsonValue(json, serviceCall, key);

            var record = new XdsRecord();
            record.Submit("EventDateTime", GetPEGTaskEventDateTime(ctx), 'c');
            string taskId = Value("taskid");
            if (taskId == string.Empty || taskId == "0")
            {
                taskId = await GenIdAsync();
            }

            record.Submit("TaskId", taskId, 'c');
            record.Submit("Transid", Value("transid"), 'c');
            string keyField = Value("keyfield");
            record.Submit("KeyField", keyField, 'c');
            record.Submit("KeyValue", Value("keyvalue"), 'c');
            string status = Value("status");
            record.Submit("TaskStatus", status, 'c');
            record.Submit("Username", ctx.UserName, 'c');
            string processName = Value("processname");
            record.Submit("ProcessName", processName, 'c');
            string taskName = Value("taskname");
            record.Submit("TaskName", taskName, 'c');
            record.Submit("statusreason", Value("statusreason"), 'c');
            record.Submit("statustext", Value("statustext"), 'c');

            string taskType = string.Empty;
            string indexNo = string.Empty;
            string subIndexNo = string.Empty;
            List<DataRow> details = await GetTaskDetailsAsync(taskId);
            if (details.Count > 0)
            {
                taskType = Str(details[0], "TaskType");
                record.Submit("TaskType", taskType, 'c');
                indexNo = Str(details[0], "IndexNo");
                record.Submit("IndexNo", indexNo, 'n');
                subIndexNo = Str(details[0], "SubIndexNo");
                if (subIndexNo == string.Empty)
                {
                    subIndexNo = "1";
                }

                record.Submit("SubIndexNo", subIndexNo, 'n');
                record.Submit("PriorIndex", Str(details[0], "PriorIndex"), 'n');
            }

            await PostAsync("AxActiveTaskStatus", record);

            if (status.ToLowerInvariant() != "skipped" && ctx.IsPEGV2)
            {
                await AddRecToAxActiveTaskParamsAsync(ctx, processName, taskName, taskType, keyField, indexNo, subIndexNo, taskId, status);
            }
        }

        /// <summary>
        /// UpdateSkippedTask: records a 'skipped' status for another task, using a copy of the
        /// request with its task fields replaced. As in the Pascal, the first section of the
        /// request is changed and the section named after the service is read.
        /// </summary>
        public async Task UpdateSkippedTaskAsync(PegActionsContext ctx, string taskId, string taskName, string keyField)
        {
            JsonObject root = CloneRequest(ctx);
            if (root.Count == 0 || root.First().Value is not JsonObject first)
            {
                return;
            }

            first["taskid"] = taskId;
            first["taskname"] = taskName;
            first["keyfield"] = keyField;
            first["status"] = "skipped";
            await AddRecToAxActiveTaskStatusAsync(ctx, root, ServiceSection(ctx));
        }

        /// <summary>AddRecToAxTaskData: stores the user data sent with an action.</summary>
        public async Task AddRecToAxTaskDataAsync(PegActionsContext ctx, string serviceCall, string taskId, string dataJsonString, JsonObject? json)
        {
            Log.Debug("TaskId : {TaskId} Input : {Data}", taskId, dataJsonString);
            var record = new XdsRecord();
            record.Submit("EventDateTime", GetPEGTaskEventDateTime(ctx), 'c');
            record.Submit("TaskId", taskId, 'c');
            record.Submit("Transid", GetJsonValue(json, serviceCall, "transid"), 'c');
            record.Submit("KeyField", GetJsonValue(json, serviceCall, "keyfield"), 'c');
            record.Submit("KeyValue", GetJsonValue(json, serviceCall, "keyvalue"), 'c');
            record.Submit("DataValues", dataJsonString, 'c');
            await PostAsync("AxActiveTaskData", record);
        }

        /// <summary>
        /// AddRecToAxActiveTaskStatusFromXDS: records an action for an AxActiveTasks row
        /// (system actions such as auto-forward); non-skipped actions are added to the process table.
        /// </summary>
        public async Task AddRecToAxActiveTaskStatusFromXDSAsync(PegActionsContext ctx, DataRow? row, string status)
        {
            if (row == null)
            {
                return;
            }

            string processName = Str(row, "ProcessName");
            string taskName = Str(row, "TaskName");
            string taskType = Str(row, "TaskType");
            string keyField = Str(row, "KeyField");
            string keyValue = Str(row, "KeyValue");
            string indexNo = Str(row, "IndexNo");
            string taskId = Str(row, "TaskId");
            string subIndexNo = Str(row, "SubIndexNo");
            if (subIndexNo == string.Empty)
            {
                subIndexNo = "1";
            }

            string priorIndex = Str(row, "PriorIndex");
            _ = Str(row, "ToUser"); // read but unused in the Pascal; FieldByName still raises when it is missing

            var record = new XdsRecord();
            record.Submit("EventDateTime", GetPEGTaskEventDateTime(ctx), 'c');
            record.Submit("TaskId", taskId, 'c');
            record.Submit("Transid", ctx.TransType, 'c');
            record.Submit("KeyField", keyField, 'c');
            record.Submit("KeyValue", keyValue, 'c');
            record.Submit("TaskStatus", status, 'c');
            record.Submit("Username", ctx.UserName, 'c');
            record.Submit("ProcessName", processName, 'c');
            record.Submit("TaskName", taskName, 'c');
            record.Submit("TaskType", taskType, 'c');
            record.Submit("IndexNo", indexNo, 'n');
            record.Submit("SubIndexNo", subIndexNo, 'n');
            record.Submit("PriorIndex", priorIndex, 'n');
            record.Submit("StatusText", ctx.GlobStatusText, 'c');
            record.Submit("StatusReason", ctx.GlobStatusReason, 'c');
            if (ctx.AxSend)
            {
                record.Submit("SendToComments", ctx.AxSendToComments, 'c');
            }

            await PostAsync("AxActiveTaskStatus", record);

            if (status.ToLowerInvariant() != "skipped")
            {
                await AddRecToAxProcessAsync(ctx, processName, taskName, taskType, taskId, ctx.TransType, keyValue, status);
            }
        }

        // ---- Task params ----------------------------------------------------------

        /// <summary>RegisterAxActiveParams: registers the latest task params (with and without the datatype character).</summary>
        public async Task RegisterAxActiveParamsAsync(PegActionsContext ctx, string processName, string taskName, string keyValue, string transId)
        {
            try
            {
                string taskParams = await GetTaskParamsAsync(processName, taskName, keyValue, transId, 0);
                foreach (string taskParam in SplitStrict(taskParams))
                {
                    string paramName = GetNthString(taskParam, 1, "=");
                    string paramValue = GetNthString(taskParam, 2, "=");
                    IPegFormSession form = RequireForm(ctx, "RegisterAxActiveParams");
                    if (form.HasParser && paramName != string.Empty)
                    {
                        form.RegisterVar(paramName, 'c', paramValue);
                        form.RegisterVar(DeleteCharAtIndex(paramName, paramName.IndexOf('.') + 2), 'c', paramValue);
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "Error in GetTaskParams");
            }
        }

        /// <summary>GetTaskParams: 0 = latest AxActiveTaskParams of the record, 1 = the definition in axprocessdefv2.</summary>
        public async Task<string> GetTaskParamsAsync(string processName, string taskName, string keyValue, string transId, int paramsFrom)
        {
            try
            {
                string sql = paramsFrom == 0
                    ? $"select TaskParams from AxActiveTaskParams where lower(ProcessName)={QL(processName)} and lower(KeyValue)={QL(keyValue)} order by eventdatetime desc"
                    : $"select TaskParams from axprocessdefv2 where lower(ProcessName)={QL(processName)} and lower(TaskName)={QL(taskName)} and lower(Transid)={QL(transId)}";
                List<DataRow> rows = await QueryAsync(sql);
                return rows.Count > 0 ? Str(rows[0], "TaskParams") : string.Empty;
            }
            catch (Exception ex)
            {
                Log.Error(ex, "\\uAxPEG\\GetTaskParams");
                return string.Empty;
            }
        }

        /// <summary>
        /// GetTaskParamsValues: resolves 'transid.&lt;type&gt;field' params of the loaded form to
        /// 'name=value'; params of other transids are kept; params without '.' are dropped.
        /// </summary>
        public string GetTaskParamsValues(PegActionsContext ctx, string taskParams)
        {
            IPegFormSession form = RequireForm(ctx, "GetTaskParamsValues");
            var values = new List<string>();
            foreach (string taskParam in SplitStrict(taskParams))
            {
                string paramName = GetNthString(taskParam, 1, "=");
                int dotIdx = paramName.IndexOf('.') + 1;
                if (dotIdx > 0)
                {
                    string transId = paramName.Substring(0, dotIdx - 1);
                    string fieldName = Copy(Copy(paramName, dotIdx + 1, paramName.Length), 2, paramName.Length);
                    string fieldValue = string.Empty;
                    if (form.StoreTransType.ToLowerInvariant() == transId.ToLowerInvariant())
                    {
                        fieldValue = GetValue(ctx, fieldName, 1);
                        values.Add(paramName + "=" + fieldValue);
                    }
                    else
                    {
                        values.Add(taskParam);
                    }

                    if (form.HasParser)
                    {
                        form.RegisterVar(paramName, 'c', fieldValue);
                    }
                }
            }

            return string.Join(",", values);
        }

        /// <summary>GetTransInitDateTime: eventdatetime of the first make task; '' when absent.</summary>
        public async Task<string> GetTransInitDateTimeAsync(string processName, string keyValue)
        {
            try
            {
                List<DataRow> rows = await QueryAsync(
                    $"Select eventdatetime from AxActiveTasks a where lower(ProcessName)={QL(processName)} and " +
                    $"lower(TaskType)='make' and lower(KeyValue)={QL(keyValue)} and  IndexNo = 1  order by eventdatetime,IndexNo asc");
                return rows.Count > 0 ? Str(rows[0], "eventdatetime") : string.Empty;
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "Error in GetTransInitDateTime");
                return string.Empty;
            }
        }

        /// <summary>
        /// ProcessTaskParams: refreshes the values of the earlier task params that belong to
        /// <paramref name="transId"/> from the loaded form (approval on save).
        /// </summary>
        public string ProcessTaskParams(PegActionsContext ctx, string prevTaskParams, string transId)
        {
            List<string> items = ParseDelimitedText(prevTaskParams, ',', '"');
            try
            {
                for (int i = 0; i < items.Count; i++)
                {
                    int eq = items[i].IndexOf('=');
                    string key = eq >= 0 ? items[i].Substring(0, eq) : string.Empty;
                    int dot = key.IndexOf('.');
                    string taskTransId = dot >= 0 ? key.Substring(0, dot) : string.Empty;
                    if (taskTransId == transId)
                    {
                        string paramName = key.Substring(dot + 1);
                        if (paramName.Length > 0)
                        {
                            paramName = paramName.Substring(1);
                        }

                        items[i] = key + "=" + GetValue(ctx, paramName);
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "ProcessTaskParams/ Error");
            }

            return CommaText(items);
        }

        /// <summary>
        /// AddRecToAxActiveTaskParams: snapshots the task params of the loaded form (with the
        /// static ax__doi / ax__don dates) for the task acted on.
        /// </summary>
        public async Task AddRecToAxActiveTaskParamsAsync(PegActionsContext ctx, string processName, string taskName, string taskType,
            string keyField, string indexNo, string subIndexNo, string taskId, string status)
        {
            IPegFormSession form = RequireForm(ctx, "AddRecToAxActiveTaskParams");
            string storeTransType = form.StoreTransType;
            string keyValue = GetValue(ctx, keyField, 1);

            string taskParamsValue = string.Empty;
            string taskParams = await GetTaskParamsAsync(processName, taskName, keyValue, storeTransType, 1);
            if (taskParams != string.Empty)
            {
                taskParamsValue = GetTaskParamsValues(ctx, taskParams);
            }

            string prevTaskParamsValue = await GetTaskParamsAsync(processName, taskName, keyValue, storeTransType, 0);
            if (prevTaskParamsValue != string.Empty)
            {
                if (ctx.IsPEGApprovalOnSave)
                {
                    prevTaskParamsValue = ProcessTaskParams(ctx, prevTaskParamsValue, storeTransType);
                }

                taskParamsValue = taskParamsValue != string.Empty ? prevTaskParamsValue + "," + taskParamsValue : prevTaskParamsValue;
            }

            if (!taskParamsValue.ToLowerInvariant().Contains("static.ax__doi"))
            {
                string dateOfInitiation = ConvertTimestampToDateTime(await GetTransInitDateTimeAsync(processName, keyValue), ctx.ShortDateFormat, ctx.LongTimeFormat);
                taskParamsValue = taskParamsValue != string.Empty
                    ? "static.ax__doi=" + dateOfInitiation + "," + taskParamsValue
                    : "static.ax__doi=" + dateOfInitiation;
            }

            string dateOfNotification = ConvertTimestampToDateTime(GetPEGTaskEventDateTime(ctx), ctx.ShortDateFormat, ctx.LongTimeFormat);
            taskParamsValue = ReplaceValueInString(taskParamsValue, "static.ax__don", dateOfNotification);

            if (taskId == string.Empty)
            {
                taskId = await GenIdAsync();
            }

            var record = new XdsRecord();
            record.Submit("EventDateTime", GetPEGTaskEventDateTime(ctx), 'c');
            record.Submit("TaskId", taskId, 'c');
            record.Submit("Transid", storeTransType, 'c');
            record.Submit("KeyField", keyField, 'c');
            record.Submit("KeyValue", keyValue, 'c');
            record.Submit("RecordId", FloatToStr(form.LastSavedRecordId), 'n');
            record.Submit("TaskStatus", status, 'c');
            record.Submit("Username", ctx.SessionUserName, 'c');
            record.Submit("ProcessName", processName, 'c');
            record.Submit("TaskName", taskName, 'c');
            record.Submit("TaskType", taskType, 'c');
            record.Submit("IndexNo", indexNo, 'n');
            record.Submit("SubIndexNo", subIndexNo == string.Empty ? "1" : subIndexNo, 'n');
            record.Submit("PriorIndex", "0", 'n');
            record.Submit("TaskParams", taskParamsValue, 'c');
            await PostAsync("AxActiveTaskParams", record);
        }

        /// <summary>TStringList with StrictDelimiter := True and Delimiter := ','.</summary>
        private static IEnumerable<string> SplitStrict(string text) =>
            string.IsNullOrEmpty(text) ? Enumerable.Empty<string>() : text.Split(',');
    }
}
