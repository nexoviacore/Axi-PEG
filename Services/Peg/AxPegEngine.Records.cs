using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Threading.Tasks;
using Serilog;
using static AxPeg.Services.Peg.PegLegacy;

namespace AxPeg.Services.Peg
{
    // Routines of TAxPEG that write workflow records.
    public sealed partial class AxPegEngine
    {
        /// <summary>
        /// AddRecToAxActiveTasks: creates the active task for a definition row (or a parent
        /// task row when ctx.IsParentTask). Returns the new task id, or '' when the task
        /// already exists or the insert failed.
        /// </summary>
        public async Task<string> AddRecToAxActiveTasksAsync(PegContext ctx, DataRow? row, string priorIdx, string priorTask)
        {
            if (row == null)
            {
                Log.Debug("AddRecToAxActiveTasks/No tasks found to add in AxActiveTasks.");
                return string.Empty;
            }

            string processName = Str(row, "ProcessName");
            string taskName = Str(row, "TaskName");
            string taskType = Str(row, "TaskType");
            string indexNo = Str(row, "IndexNo");
            string keyValue = ctx.PEGGlobalKeyValue;

            // Is the task already open for this record?
            string checkSql = await IsOracleAsync(ctx)
                ? " WITH FilteredTasks AS ( SELECT a.TaskId,a.eventdatetime, a.IndexNo, a.SubIndexNo FROM AxActiveTasks a " +
                  $" WHERE lower(ProcessName) = {QL(processName)} AND lower(Taskname) = {QL(taskName)}" +
                  $" AND lower(TaskType) = {QL(taskType)} AND lower(KeyValue) = {QL(keyValue)} AND IndexNo = {Num(indexNo)}" +
                  " AND NOT EXISTS ( SELECT 1 FROM AxActiveTaskStatus b WHERE a.taskid = b.taskid ) ) " +
                  " SELECT TaskId FROM FilteredTasks ORDER BY eventdatetime, IndexNo, SubIndexNo DESC"
                : "Select TaskId from AxActiveTasks a where " +
                  $"lower(ProcessName)={QL(processName)} and lower(Taskname)={QL(taskName)} and " +
                  $"lower(TaskType)={QL(taskType)} and lower(KeyValue)={QL(keyValue)} and IndexNo={Num(indexNo)}" +
                  " and not exists(select taskid from AxActiveTaskStatus b where a.taskid=b.taskid " +
                  " order by eventdatetime,IndexNo,SubIndexNo desc)";
            List<DataRow> openTasks = await QueryAsync(checkSql);
            if (openTasks.Count > 0)
            {
                if (ctx.IsCurrentPEGTask)
                {
                    try
                    {
                        string updateSql = $"Update AxActiveTasks set recordid = {FloatToStr(ctx.LastSavedRecordId)} where " +
                                           $"lower(ProcessName)={QL(processName)} and lower(Taskname)={QL(taskName)} and " +
                                           $"lower(TaskType)={QL(taskType)} and lower(KeyValue)={QL(keyValue)} and IndexNo={Num(indexNo)}";
                        await ExecAsync(updateSql);
                    }
                    catch (Exception ex)
                    {
                        Log.Debug(ex, "AddRecToAxActiveTasks/ Error in Updating recordid");
                    }
                }

                return string.Empty;
            }

            string taskId = string.Empty;
            try
            {
                string transId;
                string keyField;
                string toUser = string.Empty;
                string initiator;
                string initOnBehalf;
                string displayContents = string.Empty;
                string mDisplayContents = string.Empty;
                var record = new XdsRecord();

                record.Submit("EventDateTime", GetPEGTaskEventDateTime(ctx), 'c');
                taskId = await _runtime.GenerateIdAsync();
                record.Submit("TaskId", taskId, 'c');
                record.Submit("ProcessName", processName, 'c');
                record.Submit("TaskName", taskName, 'c');
                record.Submit("TaskType", taskType, 'c');
                record.Submit("TaskDescription", Str(row, "TaskDescription"), 'c');
                record.Submit("IndexNo", indexNo, 'n');
                string subIndexNo = Str(row, "subIndexNo");
                if (subIndexNo == string.Empty)
                {
                    subIndexNo = "1";
                }

                record.Submit("SubIndexNo", subIndexNo, 'n');
                string processOwner = Str(row, "ProcessOwner");

                transId = Str(row, "Transid");
                keyField = Str(row, "KeyField");
                if (!ctx.IsParentTask)
                {
                    keyValue = ctx.PEGGlobalKeyValue != string.Empty ? ctx.PEGGlobalKeyValue : FieldValue(ctx, keyField);
                    record.Submit("KeyValue", keyValue, 'c');
                }
                else
                {
                    record.Submit("KeyValue", Str(row, "KeyValue"), 'c');
                }

                initOnBehalf = FieldValue(ctx, "AxInitOnBehalf");
                initiator = indexNo == "1"
                    ? ctx.UserName
                    : await GetInitiatorAsync(ctx, processName, taskName, transId, keyValue);

                string processOwnerFlg = Str(row, "processownerflg");
                if (processOwnerFlg == "1")
                {
                    if (processOwner.ToLowerInvariant() == "none")
                    {
                        processOwner = processName + taskName;
                    }

                    record.Submit("POwnerFilter", await GetActorFilterAsync(ctx, processOwner), 'c');
                }

                record.Submit("ProcessOwner", processOwner, 'c');
                record.Submit("processownerflg", processOwnerFlg, 'n');

                // assigntoflg: 1 reporting manager, 2 actor, 3 role, 4 form field, 5 NA (V2), 6 skip level, 7 prior user
                string assignToFlg = Str(row, "assigntoflg");
                record.Submit("assigntoflg", assignToFlg, 'c');
                if (ctx.IsParentTask)
                {
                    string parentTaskId = Str(row, "taskid");
                    toUser = await GetParentTaskUserAsync(ctx, parentTaskId);
                    record.Submit("ToUser", Str(row, "ToUser"), 'c');
                    if (toUser != string.Empty)
                    {
                        record.Submit("Grouped", "T", 'c');
                    }

                    if (taskType.ToLowerInvariant() == "make")
                    {
                        record.Submit("RecordId", Str(row, "RecordId"), 'n');
                    }

                    record.Submit("approvalcomments", Str(row, "approvalcomments"), 'c');
                    record.Submit("rejectcomments", Str(row, "rejectcomments"), 'c');
                    record.Submit("returncomments", Str(row, "returncomments"), 'c');
                    if (ctx.IsPEGV2)
                    {
                        record.Submit("groupwithpriorindex", Str(row, "groupwithpriorindex"), 'c');
                    }
                }
                else
                {
                    if (assignToFlg == "1")
                    {
                        toUser = await GetReportingManagerAsync(ctx, initOnBehalf != string.Empty ? initOnBehalf : ctx.UserName);
                        if (toUser != string.Empty)
                        {
                            record.Submit("Grouped", "T", 'c');
                        }

                        record.Submit("ToUser", toUser, 'c');
                    }
                    else if (assignToFlg == "2")
                    {
                        string toActor = Str(row, "AssignToActor");
                        if (toActor.ToLowerInvariant() == "none")
                        {
                            toActor = processName + taskName;
                        }

                        record.Submit("AssignToActor", toActor, 'c');
                        record.Submit("ActorFilter", await GetActorFilterAsync(ctx, toActor), 'c');
                    }
                    else if (assignToFlg == "3")
                    {
                        record.Submit("AssignToRole", Str(row, "AssignToRole"), 'c');
                        string mapField = Str(row, "MapField");
                        var mapValues = new List<string>();
                        if (mapField != string.Empty)
                        {
                            int idx = 1;
                            string tmpMapField = GetNthString(mapField, idx).Trim();
                            while (tmpMapField != string.Empty)
                            {
                                mapValues.Add(FieldValue(ctx, tmpMapField));
                                idx++;
                                tmpMapField = GetNthString(mapField, idx).Trim();
                            }
                        }

                        record.Submit("MapFieldValue", string.Join(",", mapValues), 'c');
                    }
                    else if (assignToFlg == "4")
                    {
                        string formFieldName = Str(row, "formfieldname");
                        string actualFormFieldName = formFieldName;
                        int dotPos = formFieldName.IndexOf('.') + 1;
                        if (dotPos > 0)
                        {
                            formFieldName = Copy(formFieldName, dotPos + 1, formFieldName.Length);
                        }

                        toUser = FieldValue(ctx, formFieldName);
                        if (toUser == string.Empty)
                        {
                            toUser = EvalExpr(ctx, formFieldName);
                            if (toUser == string.Empty || toUser == formFieldName)
                            {
                                toUser = EvalExpr(ctx, actualFormFieldName);
                                if (toUser == actualFormFieldName)
                                {
                                    toUser = string.Empty;
                                }
                            }
                        }

                        if (toUser != string.Empty)
                        {
                            record.Submit("Grouped", "T", 'c');
                        }

                        record.Submit("ToUser", toUser, 'c');
                    }
                    else if (assignToFlg == "5" && ctx.IsPEGV2)
                    {
                        toUser = Str(row, "assignto");
                        if (toUser != string.Empty)
                        {
                            record.Submit("Grouped", "T", 'c');
                        }

                        record.Submit("ToUser", toUser, 'c');
                    }
                    else if (assignToFlg == "6")
                    {
                        // skiplevelcnd: 1 initiator skip level, 2 user skip level
                        string skipLevelCnd = Str(row, "skiplevelcnd");
                        if (skipLevelCnd == "1")
                        {
                            toUser = await GetSkipLevelRMAsync(ctx, initOnBehalf != string.Empty ? initOnBehalf : initiator);
                        }
                        else if (skipLevelCnd == "2")
                        {
                            toUser = await GetSkipLevelRMAsync(ctx, ctx.UserName);
                        }

                        if (toUser != string.Empty)
                        {
                            record.Submit("Grouped", "T", 'c');
                        }

                        record.Submit("ToUser", toUser, 'c');
                    }
                    else if (assignToFlg == "7")
                    {
                        toUser = ctx.UserName;
                        if (toUser != string.Empty)
                        {
                            record.Submit("Grouped", "T", 'c');
                        }

                        record.Submit("ToUser", toUser, 'c');
                    }

                    record.Submit("approvalcomments", Str(row, "approvecmt"), 'c');
                    record.Submit("rejectcomments", Str(row, "rejectcmt"), 'c');
                    record.Submit("returncomments", Str(row, "returncmt"), 'c');

                    if (ctx.IsPEGV2)
                    {
                        if (ctx.AxGroupWithPriorIndex == string.Empty)
                        {
                            ctx.AxGroupWithPriorIndex = indexNo;
                        }

                        record.Submit("groupwithpriorindex", ctx.AxGroupWithPriorIndex, 'c');
                    }
                }

                record.Submit("escalation", Str(row, "escalation"), 'c');
                record.Submit("reminder", Str(row, "reminder"), 'c');
                record.Submit("usebusinessdatelogic", Str(row, "usebusinessdatelogic"), 'c');
                record.Submit("useridentificationfilter", Str(row, "useridentificationfilter"), 'c');
                record.Submit("useridentificationfilter_of", Str(row, "useridentificationfilter_of"), 'c');
                record.Submit("mapfield_group", Str(row, "mapfield_group"), 'c');
                record.Submit("Transid", transId, 'c');
                record.Submit("KeyField", keyField, 'c');
                record.Submit("ExecOnApprove", Str(row, "ExecOnApprove"), 'c');

                if (taskType.ToLowerInvariant() == "make")
                {
                    record.Submit("RecordId", ctx.IsCurrentPEGTask
                        ? FloatToStr(ctx.LastSavedRecordId)
                        : await GetRecIDAsync(ctx, processName, transId, keyValue), 'n');
                }

                record.Submit("DisplayIcon", Str(row, "DisplayIcon"), 'c');
                record.Submit("DisplayTitle", FillDynamicParams(ctx, Str(row, "DisplayTitle")), 'c');
                record.Submit("DIsplaySubTitle", FillDynamicParams(ctx, Str(row, "DIsplaySubTitle")), 'c');
                record.Submit("DisplayButtons", Str(row, "DisplayButtons"), 'c');

                string displayData = Str(row, "DIsplayContent").Trim();
                if (displayData != string.Empty)
                {
                    displayContents = JoinLines(SplitLines(displayData));
                }

                if (ctx.IsPEGV2)
                {
                    record.Submit("returnable", Str(row, "returnable"), 'c');
                    record.Submit("allowsend", Str(row, "allowsend"), 'c');
                    record.Submit("allowsendflg", Str(row, "allowsendflg"), 'c');
                    record.Submit("sendtoactor", Str(row, "sendtoactor"), 'c');
                    record.Submit("initiator_approval", Str(row, "initiator_approval"), 'c');

                    string mDisplayData = Str(row, "displaymcontent").Trim();
                    if (mDisplayData != string.Empty)
                    {
                        mDisplayContents = JoinLines(SplitLines(mDisplayData));
                    }
                }

                record.Submit("isoptional", Str(row, "isoptional"), 'c');
                record.Submit("autoapprove", Str(row, "autoapprove"), 'c');
                record.Submit("approvereasons", Str(row, "approvereasons"), 'c');
                record.Submit("defapptext", FillDynamicParams(ctx, Str(row, "defapptext")), 'c');
                record.Submit("returnreasons", Str(row, "returnreasons"), 'c');
                record.Submit("defrettext", FillDynamicParams(ctx, Str(row, "defrettext")), 'c');
                record.Submit("rejectreasons", Str(row, "rejectreasons"), 'c');
                record.Submit("defregtext", FillDynamicParams(ctx, Str(row, "defregtext")), 'c');
                record.Submit("FromUser", ctx.UserName, 'c');
                record.Submit("PriorIndex", priorIdx, 'n');
                record.Submit("PriorTaskName", priorTask, 'c');
                record.Submit("PriorUserName", ctx.UserName, 'c');
                record.Submit("Initiator", initiator, 'c');
                record.Submit("initonbehalf", initOnBehalf, 'c');
                await PostAsync("AxActiveTasks", record);

                string displayText = FillDynamicParams(ctx, displayContents);
                if (displayText.Trim() == string.Empty)
                {
                    displayText = GetDisplayData(ctx);
                }

                if (displayText.Length > 0)
                {
                    await WriteStreamAsync("DIsplayContent", "AxActiveTasks", "(TaskId)=" + Q(taskId), displayText);
                }

                if (ctx.IsPEGV2)
                {
                    string mDisplayText = FillDynamicParams(ctx, mDisplayContents);
                    if (mDisplayText.Length > 0)
                    {
                        await WriteStreamAsync("displaymcontent", "AxActiveTasks", "(TaskId)=" + Q(taskId), mDisplayText);
                    }
                }

                // Reminders and escalations are processed by the database job; only task
                // notifications are published from here, and never for index 1.
                bool notify = false;
                ctx.IsTaskNotification = false;
                if (indexNo != "1")
                {
                    notify = ctx.IsParentTask || Str(row, "tasknotification") != string.Empty;
                    if (notify)
                    {
                        ctx.IsTaskNotification = true;
                    }
                }

                if (notify)
                {
                    await PublishMessageToRMQAsync(ctx, taskId, transId, processName, taskName, keyField, keyValue, false, false, notify, false);
                }

                if (ctx.IsPEGV2 && !ctx.IsParentTask)
                {
                    ctx.AutoApproval = false;
                    if (taskType.ToLowerInvariant() == "approve")
                    {
                        ctx.AutoApproval = Str(row, "autoapprove").ToLowerInvariant() == "t";
                    }

                    if (ctx.AutoApproval)
                    {
                        await CallPEGApproveUsingTaskIdAsync(ctx, taskId);
                    }
                    else if (Str(row, "orphan_autoapproval").ToLowerInvariant() == "t")
                    {
                        await DoAutoApprovalForOrphanTasksAsync(ctx, transId, taskId, processName, taskName, keyField, keyValue);
                    }
                }

                return taskId;
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "AddRecToAxActiveTasks/Error");
                ctx.NoteStartError(ex);
                return string.Empty;
            }
            finally
            {
                ctx.AutoApproval = false;
                ctx.IsTaskNotification = false;
            }
        }

        /// <summary>AddRecToAxActiveTaskStatus: records an action (made, skipped, cancelled ...) on a task.</summary>
        public async Task<string> AddRecToAxActiveTaskStatusAsync(PegContext ctx, DataRow? row, string taskId, string status)
        {
            if (row == null)
            {
                return string.Empty;
            }

            string processName = Str(row, "ProcessName");
            string taskName = Str(row, "TaskName");
            string taskType = Str(row, "TaskType");
            string keyField = Str(row, "KeyField");
            string keyValue = FieldValue(ctx, keyField);
            string indexNo = Str(row, "IndexNo");

            if (taskId == string.Empty)
            {
                taskId = await GetTaskIdAsync(ctx, ctx.TransType, processName, taskName, taskType, keyValue, indexNo);
            }

            if (taskId == string.Empty)
            {
                taskId = await _runtime.GenerateIdAsync();
            }

            var record = new XdsRecord();
            record.Submit("EventDateTime", GetPEGTaskEventDateTime(ctx), 'c');
            record.Submit("TaskId", taskId, 'c');
            record.Submit("Transid", ctx.TransType, 'c');
            record.Submit("KeyField", keyField, 'c');
            record.Submit("KeyValue", keyValue, 'c');
            record.Submit("RecordId", FloatToStr(ctx.LastSavedRecordId), 'n');
            record.Submit("TaskStatus", status, 'c');
            record.Submit("Username", ctx.UserName, 'c');
            record.Submit("ProcessName", processName, 'c');
            record.Submit("TaskName", taskName, 'c');
            record.Submit("TaskType", taskType, 'c');
            record.Submit("IndexNo", indexNo, 'n');
            string subIndexNo = Str(row, "SubIndexNo");
            record.Submit("SubIndexNo", subIndexNo == string.Empty ? "1" : subIndexNo, 'n');
            record.Submit("PriorIndex", "0", 'n');
            if (status.ToLowerInvariant() == "cancelled")
            {
                record.Submit("cancel", "T", 'c');
                record.Submit("cancelremarks", ctx.CancelRemarks, 'c');
                record.Submit("cancelledby", ctx.CancelledBy, 'c');
                record.Submit("cancelledon", ctx.CancelledOn, 'd');
            }

            await PostAsync("AxActiveTaskStatus", record);

            string lowerStatus = status.ToLowerInvariant();
            if (lowerStatus != "skipped" && lowerStatus != "cancelled")
            {
                await UpdatePEGStatusInAxPegTransTableAsync(ctx, row, status);
                await UpdateWFstatusInPrimaryTableAsync(ctx, indexNo, "0", status);
                if (ctx.IsPEGV2)
                {
                    await AddRecToAxActiveTaskParamsAsync(ctx, row, taskId, status);
                }
            }

            return taskId;
        }

        /// <summary>UpdatePEGStatusInAxPegTransTable: keeps axpeg_&lt;transid&gt; in step with the record's PEG status.</summary>
        public async Task UpdatePEGStatusInAxPegTransTableAsync(PegContext ctx, DataRow? row, string status)
        {
            if (row == null)
            {
                return;
            }

            string dbType = await DbTypeAsync(ctx);
            string tableName = "axpeg_" + Ident(ctx.TransType);
            if (!await TableFoundAsync(ctx, tableName))
            {
                string createSql = dbType == "oracle"
                    ? $"Create table {tableName}(EventDateTime varchar2(30),Transid varchar(5),ProcessName varchar2(200),KeyValue varchar2(500),Recordid Number(16),Status Number(1),StatusText Varchar2(4000),WithDrawn Varchar2(1))"
                    : dbType is "ms sql" or "mysql" or "postgre"
                        ? $"Create table {tableName}(EventDateTime varchar(30),Transid varchar(5),ProcessName varchar(200),KeyValue varchar(500), Recordid Numeric(16),Status Numeric(1),StatusText Varchar(4000),WithDrawn Varchar(1))"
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

            string processName = Str(row, "ProcessName");
            string taskName = Str(row, "TaskName");
            string keyValue = FieldValue(ctx, Str(row, "KeyField"));
            string statusCode;
            string statusText;
            switch (status.ToLowerInvariant())
            {
                case "approved":
                    statusCode = "1";
                    statusText = "Task " + taskName + " is approved by " + ctx.UserName + ".";
                    break;
                case "rejected":
                    statusCode = "2";
                    statusText = "Task " + taskName + " is rejected by " + ctx.UserName + ".";
                    break;
                default:
                    statusCode = "0";
                    statusText = processName + " process is in progress.";
                    break;
            }

            var record = new XdsRecord();
            record.Submit("EventDateTime", GetPEGTaskEventDateTime(ctx), 'c');
            record.Submit("Transid", ctx.TransType, 'c');
            record.Submit("ProcessName", processName, 'c');
            record.Submit("KeyValue", keyValue, 'c');
            record.Submit("Recordid", FloatToStr(ctx.LastSavedRecordId), 'n');
            record.Submit("Status", statusCode, 'n');
            record.Submit("StatusText", statusText, 'c');
            await AddOrEditAsync(tableName, $" ProcessName = {Q(processName)} and KeyValue = {Q(keyValue)}", record);
        }

        /// <summary>UpdateWFstatusInPrimaryTable: app_level / app_desc / app_slevel on the form's primary table.</summary>
        public async Task UpdateWFstatusInPrimaryTableAsync(PegContext ctx, string pegIdxNo, string pegPriorIdxNo, string pegStatus)
        {
            // 0 created, 1 approved, 2 checked, 3 returned, 4 approve (not final), 5 rejected, 6 withdrawn, 9 orphan.
            // The Pascal tests 'approved' twice, so code 4 is never produced.
            string appDesc = pegStatus.ToLowerInvariant() switch
            {
                "approved" => "1",
                "checked" => "2",
                "returned" => "3",
                "rejected" => "5",
                "withdrawn" => "6",
                "orphan" => "9",
                _ => "0",
            };

            string primaryTable = Ident(ctx.PrimaryTable);
            await ExecAsync($"update {primaryTable} set app_level={Num(pegIdxNo)},app_desc={appDesc},app_slevel={Num(pegPriorIdxNo)} " +
                            $"where {primaryTable}id={FloatToStr(ctx.LastSavedRecordId)}");
        }

        /// <summary>AddRecToAxProcess: appends the action to the process table named in the process master.</summary>
        public async Task AddRecToAxProcessAsync(PegContext ctx, DataRow? row, string taskId, string status)
        {
            if (row == null)
            {
                return;
            }

            try
            {
                string processName = Str(row, "ProcessName");
                string taskName = Str(row, "TaskName");
                string taskType = Str(row, "TaskType");
                string keyField = Str(row, "KeyField");
                string keyValue = FieldValue(ctx, keyField);
                string indexNo = Str(row, "IndexNo");

                string processTable = await GetProcessTableAsync(ctx, processName);
                if (processTable == string.Empty)
                {
                    Log.Debug("Process Table name not defined in the process master.");
                    return;
                }

                if (taskId == string.Empty)
                {
                    taskId = await GetTaskIdAsync(ctx, ctx.TransType, processName, taskName, taskType, keyValue, indexNo);
                }

                var record = new XdsRecord();
                record.Submit("EventDateTime", GetPEGTaskEventDateTime(ctx), 'c');
                string recordTaskId = taskId == string.Empty ? await _runtime.GenerateIdAsync() : taskId;
                record.Submit("TaskId", recordTaskId, 'c');
                record.Submit("Transid", ctx.TransType, 'c');
                record.Submit("ProcessName", processName, 'c');
                record.Submit("TaskName", taskName, 'c');
                record.Submit("KeyValue", keyValue, 'c');
                record.Submit("TaskStatus", status, 'c');
                record.Submit("TaskType", taskType, 'c');
                record.Submit("UserName", ctx.UserName, 'c');
                record.Submit("NextTask", string.Empty, 'c');

                string timeLineTitle = string.Empty;
                string displayTextDetails = string.Empty;
                if (ctx.IsPEGV2)
                {
                    timeLineTitle = Str(row, "TimelineTitle");
                    displayTextDetails = await GetDisplayTextDetailsAsync(ctx, recordTaskId);
                }

                record.Submit("displayicon", GetNthString(displayTextDetails, 1, "$#$"), 'c');
                record.Submit("displaytitle", GetNthString(displayTextDetails, 2, "$#$"), 'c');
                record.Submit("RecordId", FloatToStr(ctx.LastSavedRecordId), 'n');
                record.Submit("KeyField", keyField, 'c');
                record.Submit("IndexNo", indexNo, 'n');
                record.Submit("TimelineTitle", timeLineTitle, 'c');
                await AddOrEditAsync(Ident(processTable), "1=2", record);
            }
            catch (Exception ex)
            {
                Log.Error(ex, "\\uAxPEG\\AddRecToAxProcess");
                ctx.NoteStartError(ex);
            }
        }

        /// <summary>AddRecToAxActiveTaskParams: snapshots the task params (with ax__doi / ax__don) for the task.</summary>
        public async Task AddRecToAxActiveTaskParamsAsync(PegContext ctx, DataRow? row, string taskId, string status)
        {
            if (row == null)
            {
                return;
            }

            string processName = Str(row, "ProcessName");
            string taskName = Str(row, "TaskName");
            string taskType = Str(row, "TaskType");
            string keyField = Str(row, "KeyField");
            string keyValue = FieldValue(ctx, keyField);
            string indexNo = Str(row, "IndexNo");
            string subIndexNo = Str(row, "SubIndexNo");

            string taskParamsValue = string.Empty;
            string taskParams = await GetTaskParamsAsync(ctx, processName, taskName, keyValue, ctx.TransType, 1);
            if (taskParams != string.Empty)
            {
                taskParamsValue = GetTaskParamsValues(ctx, taskParams);
            }

            string prevTaskParamsValue = await GetTaskParamsAsync(ctx, processName, taskName, keyValue, ctx.TransType, 0);
            if (prevTaskParamsValue != string.Empty)
            {
                taskParamsValue = taskParamsValue != string.Empty ? prevTaskParamsValue + "," + taskParamsValue : prevTaskParamsValue;
            }

            if (!taskParamsValue.ToLowerInvariant().Contains("static.ax__doi"))
            {
                string dateOfInitiation = ConvertTimestampToDateTime(await GetTransInitDateTimeAsync(ctx, processName, keyValue), ctx.ShortDateFormat, ctx.LongTimeFormat);
                taskParamsValue = taskParamsValue != string.Empty
                    ? "static.ax__doi=" + dateOfInitiation + "," + taskParamsValue
                    : "static.ax__doi=" + dateOfInitiation;
            }

            string dateOfNotification = ConvertTimestampToDateTime(GetPEGTaskEventDateTime(ctx), ctx.ShortDateFormat, ctx.LongTimeFormat);
            taskParamsValue = ReplaceValueInString(taskParamsValue, "static.ax__don", dateOfNotification);

            if (taskId == string.Empty)
            {
                taskId = await _runtime.GenerateIdAsync();
            }

            var record = new XdsRecord();
            record.Submit("EventDateTime", GetPEGTaskEventDateTime(ctx), 'c');
            record.Submit("TaskId", taskId, 'c');
            record.Submit("Transid", ctx.TransType, 'c');
            record.Submit("KeyField", keyField, 'c');
            record.Submit("KeyValue", keyValue, 'c');
            record.Submit("RecordId", FloatToStr(ctx.LastSavedRecordId), 'n');
            record.Submit("TaskStatus", status, 'c');
            record.Submit("Username", ctx.UserName, 'c');
            record.Submit("ProcessName", processName, 'c');
            record.Submit("TaskName", taskName, 'c');
            record.Submit("TaskType", taskType, 'c');
            record.Submit("IndexNo", indexNo, 'n');
            record.Submit("SubIndexNo", subIndexNo == string.Empty ? "1" : subIndexNo, 'n');
            record.Submit("PriorIndex", "0", 'n');
            record.Submit("TaskParams", taskParamsValue, 'c');
            await PostAsync("AxActiveTaskParams", record);
        }

        // ---- RabbitMQ (TPublishToRMQ) ---------------------------------------------

        /// <summary>PublishMessageToRMQ: queues the notification, or publishes it at once when queueing is off.</summary>
        public async Task PublishMessageToRMQAsync(PegContext ctx, string taskId, string transId, string processName, string taskName,
            string keyField, string keyValue, bool remind, bool escalate, bool notification, bool useBusinessDateLogic)
        {
            try
            {
                var message = new PegNotification(taskId, transId, processName, taskName, keyField, keyValue,
                    remind, escalate, notification, useBusinessDateLogic, ctx.IsTaskNotification, ctx.IsPEGV2);
                if (ctx.AddPublishRMQObjToList)
                {
                    ctx.PendingNotifications.Add(message);
                }
                else
                {
                    await _publisher.PublishMessageAsync(ctx, message);
                }
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "Error in PublishMessageToRMQ");
            }
        }

        /// <summary>PushMessagesToRMQ: publishes every queued notification.</summary>
        public async Task PushMessagesToRMQAsync(PegContext ctx)
        {
            try
            {
                if (!ctx.AddPublishRMQObjToList)
                {
                    Log.Debug("PushMessagesToRMQ/Messages processed already while adding tasks.");
                    return;
                }

                foreach (PegNotification message in ctx.PendingNotifications)
                {
                    await _publisher.PublishMessageAsync(ctx, message);
                }
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "Error in PushMessagesToRMQ");
            }
        }

        /// <summary>PushSaveDataToQueue.</summary>
        public async Task PushSaveDataToQueueAsync(PegContext ctx, string queueName, string apiPayload)
        {
            try
            {
                string rmqApiUrl = string.Empty;
                string scriptsApiUrl = string.Empty;
                if (ctx.EvaluateExpression != null)
                {
                    rmqApiUrl = ctx.EvaluateExpression("AxRMQAPIURL") ?? string.Empty;
                    scriptsApiUrl = ctx.EvaluateExpression("AxRapidSaveURL") ?? string.Empty;
                }

                await _publisher.PushSaveDataAsync(ctx, queueName, apiPayload, rmqApiUrl, scriptsApiUrl);
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "Error in PushSaveDataToQueue");
            }
        }

        // ---- Calls into TAxPEGActions ------------------------------------------------

        /// <summary>DoAutoForwardForSameUser.</summary>
        public async Task DoAutoForwardForSameUserAsync(PegContext ctx, string taskId)
        {
            try
            {
                ctx.PEGAttachedForActions = ctx.IsPegAttached;
                await _actions.DoAutoForwardForSameUserAsync(ctx, taskId);
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "Error in DoAutoForwardForSameUser");
            }
        }

        /// <summary>CallPEGApproveUsingTaskId.</summary>
        public async Task CallPEGApproveUsingTaskIdAsync(PegContext ctx, string taskId)
        {
            try
            {
                ctx.PEGAttachedForActions = ctx.IsPegAttached;
                await _actions.CallPEGApproveUsingTaskIdAsync(ctx, taskId);
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "Error in CallPEGApproveUsingTaskId");
            }
        }

        /// <summary>DoAutoApprovalForOrphanTasks.</summary>
        public async Task DoAutoApprovalForOrphanTasksAsync(PegContext ctx, string transId, string taskId, string processName, string taskName, string keyField, string keyValue)
        {
            try
            {
                await _actions.DoAutoApprovalForOrphanTasksAsync(ctx, transId, taskId, processName, taskName, keyField, keyValue);
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "Error in DoAutoApprovalForOrphanTasks");
            }
        }
    }
}
