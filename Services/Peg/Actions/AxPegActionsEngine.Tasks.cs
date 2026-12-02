using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Serilog;
using static AxPeg.Services.Peg.PegLegacy;

namespace AxPeg.Services.Peg.Actions
{
    // Next-task selection and task creation of TAxPEGActions.
    public sealed partial class AxPegActionsEngine
    {
        private static bool IsReturnOrRecall(PegActionsContext ctx) =>
            ctx.AsbRestCopy ? ServiceSection(ctx) == "axreturn" : ServiceSection(ctx) is "axreturn" or "axrecall";

        private static int? RowIndexNo(DataRow row) =>
            int.TryParse(Str(row, "IndexNo").Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int value) ? value : null;

        /// <summary>TStringList.Text of a display content column (lines with CRLF endings).</summary>
        private static string DisplayLines(DataRow row, string column)
        {
            string data = Str(row, column).Trim();
            return data == string.Empty ? string.Empty : JoinLines(SplitLines(data));
        }

        /// <summary>WriteStream: memo write; errors are logged, as in the Pascal.</summary>
        private async Task WriteStreamLoggedAsync(string fieldName, string table, string where, string data)
        {
            try
            {
                await WriteStreamAsync(fieldName, table, where, data);
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "Error in WriteStream");
            }
        }

        // ---- Next task -------------------------------------------------------------

        /// <summary>
        /// GetNextTask (V1): the definition rows of the next applicable task after the current
        /// one; tasks whose applicability is false are recorded as skipped. With V2 the work is
        /// done by GetNextTask_PEGV2 and null is returned, as it is when another task at the
        /// same index is still open.
        /// </summary>
        public async Task<List<DataRow>?> GetNextTaskAsync(PegActionsContext ctx, string curTaskName, string curProcessName, string transId)
        {
            if (ctx.IsPEGV2)
            {
                await GetNextTask_PEGV2Async(ctx, curTaskName, curProcessName, transId);
                return null;
            }

            ctx.AxTaskPriorTask = string.Empty;
            ctx.AxTaskPriorIndex = "0";
            bool nextTaskFound = false;
            bool isFirstTime = true;
            List<DataRow> all = await QueryAsync(
                $"select * from AxProcessDef where lower(ProcessName)={QL(curProcessName)} and lower(active)='t' order by IndexNo,SubIndexNo asc");
            List<DataRow> Where(Func<DataRow, bool> filter) => all.Where(filter).ToList();
            string Lower(DataRow row, string column) => Str(row, column).ToLowerInvariant();
            int AsInt(IReadOnlyList<DataRow> rows, string column) => Int(rows, column);

            List<DataRow> filtered = all;
            bool eof = all.Count == 0;
            while (!eof)
            {
                filtered = Where(row => Lower(row, "TaskName") == curTaskName.ToLowerInvariant());
                if (ctx.AxTaskPriorTask == string.Empty && ctx.AxTaskPriorIndex == "0")
                {
                    ctx.AxTaskPriorTask = Str(filtered, "TaskName");
                    ctx.AxTaskPriorIndex = Str(filtered, "IndexNo");
                }

                string nextTaskExpr = Str(filtered, "NextTask");
                int curIndexNo = AsInt(filtered, "IndexNo");
                if (nextTaskExpr != string.Empty)
                {
                    if (ctx.Form == null || !ctx.Form.HasParser)
                    {
                        throw new InvalidOperationException("Dbcall Parser is not assigned.");
                    }

                    string nextTask = ctx.Form.Evaluate(nextTaskExpr);
                    if (nextTask != string.Empty)
                    {
                        filtered = Where(row => Lower(row, "TaskName") == nextTask.ToLowerInvariant());
                        if (filtered.Count == 0)
                        {
                            throw new InvalidOperationException("Task " + nextTask + " not found.");
                        }

                        nextTaskFound = true;
                        await SkipAndUpdateAllOtherTasksWithSameIndexAsync(ctx, curProcessName, curTaskName, transId, curIndexNo.ToString(CultureInfo.InvariantCulture));
                    }
                }

                if (!nextTaskFound)
                {
                    if (await IsSameIndexTaskExistsAndActiveAsync(ctx, curProcessName, curTaskName, transId, curIndexNo.ToString(CultureInfo.InvariantCulture)))
                    {
                        Log.Debug("GetNextTask/ Same IndexNo({IndexNo}) found and the task is active. So skipping the GetNextTask process now.", curIndexNo);
                        return null;
                    }

                    // On the first pass control comes from the previous task, so the sub index is
                    // taken from the active tasks (returned records make the definition unreliable).
                    int curSubIndexNo = isFirstTime
                        ? await GetMaxSubIndexNoAsync(ctx, curProcessName, curIndexNo.ToString(CultureInfo.InvariantCulture))
                        : AsInt(filtered, "SubIndexNo");
                    filtered = Where(row => RowIndexNo(row) == curIndexNo && RowInt(row, "SubIndexNo") == curSubIndexNo + 1);
                    if (filtered.Count == 0)
                    {
                        filtered = Where(row => RowIndexNo(row) == curIndexNo + 1);
                    }

                    nextTaskFound = filtered.Count > 0;
                }

                if (!nextTaskFound)
                {
                    Log.Debug("GetNextTask : Next task not found.");
                    return filtered;
                }

                string applicabilityExpr = Str(filtered, "Applicability");
                bool applicability = true;
                if (applicabilityExpr != string.Empty)
                {
                    if (ctx.Form == null || !ctx.Form.HasParser)
                    {
                        throw new InvalidOperationException("Dbcall Parser is not assigned.");
                    }

                    applicability = ctx.Form.Evaluate(applicabilityExpr).ToLowerInvariant() == "t";
                }

                if (applicability)
                {
                    break;
                }

                try
                {
                    try
                    {
                        curTaskName = Str(filtered, "TaskName");
                        string taskId = await GetCurrentTaskIDAsync(curProcessName, curTaskName, curIndexNo.ToString(CultureInfo.InvariantCulture),
                            Str(filtered, "transid"), GetValue(ctx, Str(filtered, "KeyField")));
                        Log.Debug("GetNextTask : Initiating task UpdateSkippedTask - Taskid {TaskId}", taskId);
                        await UpdateSkippedTaskAsync(ctx, taskId, curTaskName, Str(filtered, "KeyField"));
                    }
                    finally
                    {
                        isFirstTime = false;
                        filtered = all;
                        nextTaskFound = false;
                    }
                }
                catch (Exception ex)
                {
                    Log.Debug(ex, "GetNextTask : Error in task UpdateSkippedTask");
                }

                eof = all.Count == 0;
            }

            if (!nextTaskFound)
            {
                Log.Debug("GetNextTask : Next task not found.");
            }

            return filtered;
        }

        private static int? RowInt(DataRow row, string column) =>
            int.TryParse(Str(row, column).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int value) ? value : null;

        /// <summary>
        /// GetNextTask_PEGV2: continues the V2 command set after the current task. A named
        /// next task (approve and forward) jumps to its level, marking the levels in between
        /// as skipped; otherwise evaluation resumes after the latest index of the task's group.
        /// </summary>
        public async Task GetNextTask_PEGV2Async(PegActionsContext ctx, string curTaskName, string curProcessName, string transId)
        {
            List<DataRow> rows = await QueryAsync(
                "SELECT ppm.powner as processowner , ppm.pownerflg as processownerflg,pdv.*  FROM AxprocessDefV2 pdv " +
                " JOIN axpdef_peg_processmaster ppm ON pdv.processname = ppm.caption " +
                $" WHERE lower(ProcessName)={QL(curProcessName)} and lower(active)='t' order by IndexNo asc");
            if (rows.Count == 0)
            {
                Log.Debug("GetNextTask_PEGV2/Process not found for this transaction.");
                return;
            }

            string axPegNextLevel = "0";
            int nextLevel = 0;
            if (ctx.PEGAprvNfwdNextTaskName.Trim() != string.Empty)
            {
                DataRow? named = rows.FirstOrDefault(r => string.Equals(Str(r, "TaskName"), ctx.PEGAprvNfwdNextTaskName, StringComparison.OrdinalIgnoreCase));
                if (named != null)
                {
                    axPegNextLevel = Str(named, "IndexNo");
                    nextLevel = int.Parse(axPegNextLevel, CultureInfo.InvariantCulture);
                    Log.Debug("GetNextTask_PEGV2/Value of AxPeg_NextLevel {NextLevel}", axPegNextLevel);
                }
            }

            int current = rows.FindIndex(r => string.Equals(Str(r, "TaskName"), curTaskName, StringComparison.OrdinalIgnoreCase));
            if (current < 0)
            {
                Log.Debug("GetNextTask_PEGV2/Task not found for this transaction.");
                return;
            }

            if (nextLevel > 1)
            {
                // The next level comes from the client (approve and forward); it only has to be
                // beyond the current level.
                string priorTaskName = Str(rows[current], "TaskName");
                string priorIndexNo = Str(rows[current], "IndexNo");
                int priorIndex = int.Parse(priorIndexNo, CultureInfo.InvariantCulture);
                if (nextLevel <= priorIndex)
                {
                    Log.Debug("GetNextTask_PEGV2/Next level index ({NextLevel}) cannot be less than than current task level index ({PriorIndex}).", axPegNextLevel, priorIndexNo);
                    return;
                }

                var between = new PegRowCursor(rows.Where(r =>
                        Str(r, "tasktype").ToLowerInvariant() is "make" or "approve" or "check" &&
                        Str(r, "taskname").ToLowerInvariant() != curTaskName.ToLowerInvariant() &&
                        RowIndexNo(r) > priorIndex)
                    .ToList());
                if (between.Eof)
                {
                    Log.Debug("GetNextTask_PEGV2/Task not found for this transaction.");
                    return;
                }

                int currentIndex = RowIndexNo(between.Current!) ?? 0;
                while (currentIndex < nextLevel)
                {
                    await UpdateSkippedTaskAsync(ctx, string.Empty, Str(between.Current!, "TaskName"), Str(between.Current!, "KeyField"));
                    between.Next();
                    currentIndex = RowIndexNo(between.Current!) ?? 0;
                    if (between.Eof)
                    {
                        break;
                    }
                }

                int target = rows.FindIndex(r => RowIndexNo(r) == nextLevel);
                if (target >= 0)
                {
                    await RegisterAxActiveParamsAsync(ctx, curProcessName, curTaskName, ctx.GlobKeyValue, transId);
                    await EVALProcessSetAsync(ctx, rows, target, priorIndexNo, priorTaskName);
                }
                else
                {
                    Log.Debug("GetNextTask_PEGV2/Task not found for this transaction with index {NextLevel}", axPegNextLevel);
                }

                return;
            }

            (bool active, string groupWithPriorIndex) =
                await IsSameGroupedIndexTaskExistsAndActiveCoreAsync(ctx.GlobKeyValue, curProcessName, curTaskName, transId, ctx.AsbRestCopy);
            if (active)
            {
                Log.Debug("GetNextTask_PEGV2/ Parallel taks found and the task is active. So skipping the GetNextTask process now.");
                return;
            }

            string maxIndexNo = await GetMaxIndexNoCoreAsync(ctx.GlobKeyValue, curProcessName, groupWithPriorIndex, ctx.AsbRestCopy);
            if (!int.TryParse(maxIndexNo.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int maxIndex))
            {
                return;
            }

            int located = rows.FindIndex(r => RowIndexNo(r) == maxIndex);
            if (located < 0)
            {
                return;
            }

            string locatedTaskName = Str(rows[located], "TaskName");
            string locatedIndexNo = Str(rows[located], "IndexNo");
            ctx.AxSubTasksParentTask = Str(rows[located], "parenttaskname");
            ctx.CurTaskIsSubTask = ctx.AxSubTasksParentTask.Trim() != string.Empty;
            if (located + 1 < rows.Count)
            {
                await RegisterAxActiveParamsAsync(ctx, curProcessName, curTaskName, ctx.GlobKeyValue, transId);
                await EVALProcessSetAsync(ctx, rows, located + 1, locatedIndexNo, locatedTaskName);
            }
            else if (ServiceSection(ctx) == "axapprove")
            {
                // No task after this one: the approval is the final approval.
                ctx.IsFinalApproval = true;
            }
        }

        /// <summary>
        /// EVALProcessSet: walks the V2 command rows (if / else if / else / end / break and
        /// tasks) from <paramref name="start"/>, creating the tasks that apply and recording the
        /// others as skipped. An approval that adds no task, without error, is the final approval.
        /// </summary>
        public async Task EVALProcessSetAsync(PegActionsContext ctx, IReadOnlyList<DataRow> rows, int start, string priorIndex = "0", string priorTask = "")
        {
            string errorMessage = string.Empty;
            bool isTaskAdded = false;
            try
            {
                try
                {
                    if (ctx.Form == null || !ctx.Form.HasParser)
                    {
                        Log.Debug("EVALProcessSet/dbcall / parser is not assigned.");
                        return;
                    }

                    IPegFormSession form = ctx.Form;
                    bool isBreak = false;
                    bool result = true;
                    bool skip = false;
                    bool isFirstTime = true;
                    for (int i = start; i < rows.Count; i++)
                    {
                        if (isBreak)
                        {
                            break;
                        }

                        DataRow row = rows[i];
                        string command = Str(row, "TaskType").ToLowerInvariant();

                        // A save that resumes inside an if-chain must not evaluate its else branches.
                        if (isFirstTime)
                        {
                            if (command == "else" || command == "else if")
                            {
                                skip = true;
                            }

                            isFirstTime = false;
                        }

                        string condition = Str(row, "Applicability");
                        string grouping = Str(row, "groupwithprior").ToLowerInvariant();
                        if (!isTaskAdded && command.Trim() == string.Empty && grouping == "f")
                        {
                            result = true;
                        }

                        Log.Debug("Command : {Command}.  Condition : {Condition}.  Grouping : {Grouping}", command, condition, grouping);

                        if (command == "if")
                        {
                            result = form.Evaluate(condition).ToLowerInvariant() == "t";
                            skip = result;
                        }
                        else if (command == "else if")
                        {
                            result = !skip && !result;
                            if (result)
                            {
                                result = form.Evaluate(condition).ToLowerInvariant() == "t";
                                skip = result;
                            }
                        }
                        else if (command == "else")
                        {
                            if (skip)
                            {
                                result = false;
                            }
                            else
                            {
                                result = !result;
                                skip = result;
                            }
                        }
                        else if (command == "end")
                        {
                            result = true;
                            skip = false;
                        }
                        else if (command == "break")
                        {
                            isBreak = true;
                            result = true;
                            skip = false;
                        }
                        else if (!isTaskAdded || grouping == string.Empty || grouping == "t")
                        {
                            if (grouping == "f")
                            {
                                ctx.AxGroupWithPriorIndex = Str(row, "IndexNo");
                            }

                            string processName = Str(row, "ProcessName");
                            string taskName = Str(row, "TaskName");
                            if (taskName.Trim() != string.Empty)
                            {
                                string keyField = Str(row, "KeyField");
                                ctx.GlobKeyValue = GetValue(ctx, keyField, 1);
                                if (result)
                                {
                                    bool isSubTask = Str(row, "ParentTaskName").Trim() != string.Empty;
                                    ctx.AxTaskPriorIndex = priorIndex;
                                    ctx.AxTaskPriorTask = priorTask;

                                    // Leaving a run of sub tasks re-opens the parent task.
                                    if (ctx.CurTaskIsSubTask && !isSubTask)
                                    {
                                        ctx.IsParentTask = true;
                                        List<DataRow>? parentRows = await GetParentTaskXDSOfSubTaskAsync(processName, ctx.AxSubTasksParentTask, ctx.GlobKeyValue);
                                        await AddRecToAxActiveTasksAsync(ctx, parentRows == null ? null : new PegRowCursor(parentRows));
                                        ctx.IsParentTask = false;
                                        isBreak = true;
                                    }
                                    else
                                    {
                                        await AddRecToAxActiveTasksAsync(ctx, new PegRowCursor(rows.ToList(), i));
                                    }

                                    isTaskAdded = true;
                                }
                                else
                                {
                                    Log.Debug("EVALProcessSet/ Skipping PEG init for this transaction.");
                                    await UpdateSkippedTaskAsync(ctx, string.Empty, taskName, keyField);
                                }
                            }
                        }
                        else
                        {
                            isBreak = true;
                        }
                    }
                }
                catch (Exception ex)
                {
                    errorMessage = ex.Message;
                    Log.Debug(ex, "Error in EVALProcessSet");
                }
            }
            finally
            {
                if (ServiceSection(ctx) == "axapprove" && !isTaskAdded && errorMessage.Trim() == string.Empty)
                {
                    ctx.IsFinalApproval = true;
                }
            }
        }

        /// <summary>GetParentTaskUser: the user who first acted on a task.</summary>
        public async Task<string> GetParentTaskUserAsync(string taskId)
        {
            try
            {
                List<DataRow> rows = await QueryAsync($"select username from axactivetaskstatus where taskid ={Q(taskId)} order by eventdatetime asc");
                return Str(rows, "username");
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "Error in GetParentTaskUser");
                return string.Empty;
            }
        }

        // ---- Task creation ---------------------------------------------------------

        /// <summary>
        /// AddRecToAxActiveTasks(xds): with V2 creates the task of the current row; with V1
        /// creates a task for every remaining row (once per process and task).
        /// </summary>
        public async Task AddRecToAxActiveTasksAsync(PegActionsContext ctx, PegRowCursor? cursor)
        {
            if (ctx.IsPEGV2)
            {
                await AddRecToAxActiveTasks_PEGV2Async(ctx, cursor?.Current);
                return;
            }

            if (cursor == null)
            {
                return;
            }

            var taskList = new HashSet<string>(StringComparer.Ordinal);
            while (!cursor.Eof)
            {
                DataRow row = cursor.Current!;
                string processName = Str(row, "ProcessName");
                string taskName = Str(row, "TaskName");
                if (!taskList.Add(processName + taskName))
                {
                    cursor.Next();
                    continue;
                }

                var record = new XdsRecord();
                record.Submit("EventDateTime", GetPEGTaskEventDateTime(ctx), 'c');
                string taskId = await GenIdAsync();
                record.Submit("TaskId", taskId, 'c');
                record.Submit("ProcessName", processName, 'c');
                record.Submit("TaskName", taskName, 'c');
                string taskType = Str(row, "TaskType");
                bool isMakeType = taskType.ToLowerInvariant() == "make";
                record.Submit("TaskType", taskType, 'c');
                record.Submit("TaskDescription", Str(row, "TaskDescription"), 'c');
                record.Submit("IndexNo", Str(row, "IndexNo"), 'n');
                string subIndexNo = Str(row, "subIndexNo");
                record.Submit("SubIndexNo", subIndexNo == string.Empty ? "1" : subIndexNo, 'n');

                string processOwner = Str(row, "ProcessOwner");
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

                if (IsReturnOrRecall(ctx))
                {
                    ctx.AxTaskInitiator = Str(row, "Initiator");
                    record.Submit("ToUser", ctx.AxReturnToUserName, 'c');
                    record.Submit("Grouped", "T", 'c');
                    if (isMakeType)
                    {
                        record.Submit("RecordId", Str(row, "RecordId"), 'n');
                    }

                    record.Submit("approvalcomments", Str(row, "approvalcomments"), 'c');
                    record.Submit("rejectcomments", Str(row, "rejectcomments"), 'c');
                    record.Submit("returncomments", Str(row, "returncomments"), 'c');
                }
                else
                {
                    // assigntoflg: 1 reporting manager, 2 actor, 3 role, 4 form field.
                    string assignToFlg = Str(row, "assigntoflg");
                    record.Submit("assigntoflg", assignToFlg, 'c');
                    switch (assignToFlg)
                    {
                        case "1":
                            record.Submit("ToUser", await GetReportingManagerAsync(ctx.UserName), 'c');
                            break;
                        case "2":
                            string toActor = Str(row, "AssignToActor");
                            if (toActor.ToLowerInvariant() == "none")
                            {
                                toActor = processName + taskName;
                            }

                            record.Submit("AssignToActor", toActor, 'c');
                            record.Submit("ActorFilter", await GetActorFilterAsync(ctx, toActor), 'c');
                            break;
                        case "3":
                            record.Submit("AssignToRole", Str(row, "AssignToRole"), 'c');
                            record.Submit("MapFieldValue", MapFieldValue(ctx, Str(row, "MapField")), 'c');
                            break;
                        case "4":
                            record.Submit("ToUser", GetValue(ctx, Str(row, "formfieldname")), 'c');
                            break;
                    }

                    record.Submit("approvalcomments", Str(row, "approvecmt"), 'c');
                    record.Submit("rejectcomments", Str(row, "rejectcmt"), 'c');
                    record.Submit("returncomments", Str(row, "returncmt"), 'c');
                }

                record.Submit("escalation", Str(row, "escalation"), 'c');
                record.Submit("reminder", Str(row, "reminder"), 'c');
                foreach (string column in new[] { "returnable", "allowsend", "allowsendflg", "sendtoactor", "initiator_approval",
                             "useridentificationfilter", "useridentificationfilter_of", "mapfield_group" })
                {
                    record.Submit(column, Str(row, column), 'c');
                }

                string transId = Str(row, "Transid");
                record.Submit("Transid", transId, 'c');
                string keyField = Str(row, "KeyField");
                record.Submit("KeyField", keyField, 'c');
                record.Submit("ExecOnApprove", Str(row, "ExecOnApprove"), 'c');
                record.Submit("KeyValue", IsReturnOrRecall(ctx)
                    ? Str(row, "KeyValue")
                    : isMakeType ? ctx.GlobKeyValue : GetValue(ctx, keyField), 'c');
                SubmitDisplayFields(ctx, record, row, fillDefaultTexts: true);
                string displayContent = DisplayLines(row, "DIsplayContent");
                record.Submit("FromUser", ctx.UserName, 'c');
                record.Submit("PriorIndex", ctx.AxTaskPriorIndex, 'n');
                record.Submit("PriorTaskName", ctx.AxTaskPriorTask, 'c');
                record.Submit("PriorUserName", ctx.AxTaskPriorUserName, 'c');
                record.Submit("Initiator", ctx.AxTaskInitiator, 'c');
                await PostAsync("AxActiveTasks", record);

                string displayText = FillDynamicParams(ctx, displayContent);
                if (displayText.Trim() == string.Empty)
                {
                    displayText = GetDisplayData(ctx);
                }

                if (displayText.Length > 0)
                {
                    await WriteStreamLoggedAsync("DIsplayContent", "AxActiveTasks", "(TaskId)=" + Q(taskId), displayText);
                }

                ctx.PEGNextTasks = ctx.PEGNextTasks == string.Empty ? taskId : ctx.PEGNextTasks + "," + taskId;
                cursor.Next();
            }
        }

        /// <summary>
        /// AddRecToAxActiveTasks(xds, assignToFlg, toActorOrUser): re-creates existing task rows
        /// for an escalation or a send. Flags: 1 reporting manager of the row's user, 2 actor,
        /// 3 process owner, 6 skip-level manager; otherwise a direct user (assigntoflg 9).
        /// Actor, process owner and direct user create one task only.
        /// </summary>
        public async Task AddRecToAxActiveTasksAsync(PegActionsContext ctx, List<DataRow>? rows, string assignToFlg, string toActorOrUser = "")
        {
            if (rows == null)
            {
                return;
            }

            try
            {
                var taskList = new HashSet<string>(StringComparer.Ordinal);
                bool executeOnlyOnce = false;

                // The Pascal kept these across rows; a row without display content reuses the previous one.
                string displayContent = string.Empty;
                string mDisplayContent = string.Empty;
                foreach (DataRow row in rows)
                {
                    string processName = Str(row, "ProcessName");
                    string taskName = Str(row, "TaskName");
                    if (!taskList.Add(processName + taskName))
                    {
                        continue;
                    }

                    var record = new XdsRecord();
                    record.Submit("EventDateTime", GetPEGTaskEventDateTime(ctx), 'c');
                    string taskId = await GenIdAsync();
                    record.Submit("TaskId", taskId, 'c');
                    record.Submit("ProcessName", processName, 'c');
                    record.Submit("TaskName", taskName, 'c');
                    string taskType = Str(row, "TaskType");
                    record.Submit("TaskType", taskType, 'c');
                    record.Submit("TaskDescription", Str(row, "TaskDescription"), 'c');
                    string indexNo = Str(row, "IndexNo");
                    record.Submit("IndexNo", indexNo, 'n');
                    record.Submit("SubIndexNo", Str(row, "subIndexNo"), 'n');
                    record.Submit("ProcessOwner", Str(row, "ProcessOwner"), 'c');
                    record.Submit("POwnerFilter", Str(row, "POwnerFilter"), 'c');
                    record.Submit("processownerflg", Str(row, "processownerflg"), 'n');

                    switch (assignToFlg)
                    {
                        case "1":
                        {
                            record.Submit("assigntoflg", assignToFlg, 'c');
                            string toUser = await GetReportingManagerAsync(Str(row, "ToUser"));
                            if (toUser != string.Empty)
                            {
                                record.Submit("Grouped", "T", 'c');
                            }

                            record.Submit("ToUser", toUser, 'c');
                            break;
                        }

                        case "2":
                        {
                            record.Submit("assigntoflg", assignToFlg, 'c');
                            string toActor = toActorOrUser.ToLowerInvariant() == "none" ? processName + taskName : toActorOrUser;
                            record.Submit("AssignToActor", toActor, 'c');
                            record.Submit("ActorFilter", await GetActorFilterAsync(ctx, toActor), 'c');
                            executeOnlyOnce = true;
                            break;
                        }

                        case "3":
                            // Process owner: flag 1 with no user, so the database trigger assigns the owner.
                            record.Submit("assigntoflg", "1", 'c');
                            record.Submit("ToUser", string.Empty, 'c');
                            executeOnlyOnce = true;
                            break;

                        case "6":
                        {
                            record.Submit("assigntoflg", assignToFlg, 'c');
                            string toUser = await GetSkipLevelRMAsync(Str(row, "ToUser"));
                            if (toUser != string.Empty)
                            {
                                record.Submit("Grouped", "T", 'c');
                            }

                            record.Submit("ToUser", toUser, 'c');
                            break;
                        }

                        default:
                            if (toActorOrUser != string.Empty)
                            {
                                record.Submit("assigntoflg", "9", 'c');
                                record.Submit("ToUser", toActorOrUser, 'c');
                                record.Submit("allowsend", Str(row, "allowsend"), 'c');
                                record.Submit("allowsendflg", Str(row, "allowsendflg"), 'c');
                                record.Submit("sendtoactor", Str(row, "sendtoactor"), 'c');
                                record.Submit("Grouped", "T", 'c');
                            }

                            executeOnlyOnce = true;
                            break;
                    }

                    record.Submit("MapFieldValue", Str(row, "MapFieldValue"), 'c');
                    record.Submit("approvalcomments", Str(row, "approvalcomments"), 'c');
                    record.Submit("rejectcomments", Str(row, "rejectcomments"), 'c');
                    record.Submit("returncomments", Str(row, "returncomments"), 'c');
                    record.Submit("escalation", Str(row, "escalation"), 'c');
                    record.Submit("reminder", Str(row, "reminder"), 'c');
                    if (!ctx.AsbRestCopy)
                    {
                        record.Submit("usebusinessdatelogic", Str(row, "usebusinessdatelogic"), 'c');
                    }

                    if (ctx.AxGroupWithPriorIndex == string.Empty)
                    {
                        ctx.AxGroupWithPriorIndex = indexNo;
                    }

                    record.Submit("groupwithpriorindex", ctx.AxGroupWithPriorIndex, 'c');
                    record.Submit("useridentificationfilter", Str(row, "useridentificationfilter"), 'c');
                    record.Submit("useridentificationfilter_of", Str(row, "useridentificationfilter_of"), 'c');
                    record.Submit("mapfield_group", Str(row, "mapfield_group"), 'c');
                    string transId = Str(row, "Transid");
                    record.Submit("Transid", transId, 'c');
                    string keyField = Str(row, "KeyField");
                    record.Submit("KeyField", keyField, 'c');
                    record.Submit("ExecOnApprove", Str(row, "ExecOnApprove"), 'c');
                    string keyValue = Str(row, "KeyValue");
                    record.Submit("KeyValue", keyValue, 'c');
                    if (taskType.ToLowerInvariant() == "make")
                    {
                        record.Submit("RecordId", Str(row, "RecordId"), 'n');
                    }

                    record.Submit("DisplayIcon", Str(row, "DisplayIcon"), 'c');
                    record.Submit("DisplayTitle", FillDynamicParams(ctx, Str(row, "DisplayTitle")), 'c');
                    record.Submit("DIsplaySubTitle", FillDynamicParams(ctx, Str(row, "DIsplaySubTitle")), 'c');
                    record.Submit("DisplayButtons", Str(row, "DisplayButtons"), 'c');
                    string rowDisplay = DisplayLines(row, "DIsplayContent");
                    if (rowDisplay != string.Empty)
                    {
                        displayContent = rowDisplay;
                    }

                    string rowMDisplay = DisplayLines(row, "displaymcontent");
                    if (rowMDisplay != string.Empty)
                    {
                        mDisplayContent = rowMDisplay;
                    }

                    foreach (string column in new[] { "returnable", "allowsend", "allowsendflg", "sendtoactor", "initiator_approval",
                                 "isoptional", "autoapprove", "approvereasons" })
                    {
                        record.Submit(column, Str(row, column), 'c');
                    }

                    // The default texts were already filled when the task was first created.
                    record.Submit("defapptext", Str(row, "defapptext"), 'c');
                    record.Submit("returnreasons", Str(row, "returnreasons"), 'c');
                    record.Submit("defrettext", Str(row, "defrettext"), 'c');
                    record.Submit("rejectreasons", Str(row, "rejectreasons"), 'c');
                    record.Submit("defregtext", Str(row, "defregtext"), 'c');
                    record.Submit("FromUser", Str(row, "fromuser"), 'c');
                    record.Submit("PriorIndex", Str(row, "priorindex"), 'n');
                    record.Submit("PriorTaskName", Str(row, "priortaskname"), 'c');
                    record.Submit("PriorUserName", Str(row, "priorusername"), 'c');
                    record.Submit("Initiator", Str(row, "initiator"), 'c');
                    record.Submit("initonbehalf", Str(row, "initonbehalf"), 'c');
                    await PostAsync("AxActiveTasks", record);

                    string displayText = displayContent.Trim() == string.Empty ? GetDisplayData(ctx) : displayContent;
                    if (displayText.Length > 0)
                    {
                        await WriteStreamLoggedAsync("DIsplayContent", "AxActiveTasks", "(TaskId)=" + Q(taskId), displayText);
                    }

                    string mDisplayText = FillDynamicParams(ctx, mDisplayContent);
                    if (mDisplayText.Length > 0)
                    {
                        await WriteStreamLoggedAsync("displaymcontent", "AxActiveTasks", "(TaskId)=" + Q(taskId), mDisplayText);
                    }

                    if (ctx.AxSend && toActorOrUser != string.Empty)
                    {
                        ctx.IsTaskNotification = true;
                        await PublishMessageToRMQAsync(ctx, taskId, transId, processName, taskName, keyField, keyValue, false, false, true, false);
                    }

                    if (executeOnlyOnce)
                    {
                        break;
                    }
                }
            }
            finally
            {
                ctx.IsTaskNotification = false;
            }
        }

        /// <summary>
        /// AddRecToAxActiveTasks_PEGV2: creates the active task for a V2 definition row (or,
        /// for a return / recall / parent task, re-creates an AxActiveTasks row), resolving the
        /// assignee, filling display texts, publishing the task notification and running
        /// automatic approvals.
        /// </summary>
        public async Task AddRecToAxActiveTasks_PEGV2Async(PegActionsContext ctx, DataRow? row)
        {
            // The Pascal checked only that the dataset existed; an empty one inserted a task with
            // no process or task name. The port creates nothing in that case (ADR 0007).
            if (row == null)
            {
                Log.Debug("AddRecToAxActiveTasks/ NextTask not found.");
                return;
            }

            try
            {
                bool returnRecallOrParent = IsReturnOrRecall(ctx) || ctx.IsParentTask;
                var record = new XdsRecord();
                record.Submit("EventDateTime", GetPEGTaskEventDateTime(ctx), 'c');
                string taskId = await GenIdAsync();
                record.Submit("TaskId", taskId, 'c');
                string processName = Str(row, "ProcessName");
                record.Submit("ProcessName", processName, 'c');
                string taskName = Str(row, "TaskName");
                record.Submit("TaskName", taskName, 'c');
                string taskType = Str(row, "TaskType");
                bool isMakeType = taskType.ToLowerInvariant() == "make";
                record.Submit("TaskType", taskType, 'c');
                record.Submit("TaskDescription", Str(row, "TaskDescription"), 'c');
                string indexNo = Str(row, "IndexNo");
                record.Submit("IndexNo", indexNo, 'n');
                string subIndexNo = Str(row, "subIndexNo");
                record.Submit("SubIndexNo", subIndexNo == string.Empty ? "1" : subIndexNo, 'n');

                string processOwner = Str(row, "ProcessOwner");
                string initOnBehalf = GetValue(ctx, "AxInitOnBehalf");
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

                if (returnRecallOrParent)
                {
                    ctx.AxTaskInitiator = Str(row, "Initiator");
                    if (ctx.IsParentTask)
                    {
                        record.Submit("ToUser", await GetParentTaskUserAsync(Str(row, "taskid")), 'c');
                    }
                    else
                    {
                        record.Submit("ToUser", ctx.AxReturnToUserName, 'c');
                    }

                    record.Submit("Grouped", "T", 'c');
                    if (isMakeType)
                    {
                        record.Submit("RecordId", Str(row, "RecordId"), 'n');
                    }

                    record.Submit("approvalcomments", Str(row, "approvalcomments"), 'c');
                    record.Submit("rejectcomments", Str(row, "rejectcomments"), 'c');
                    record.Submit("returncomments", Str(row, "returncomments"), 'c');
                    record.Submit("escalation", Str(row, "escalation"), 'c');
                    record.Submit("reminder", Str(row, "reminder"), 'c');
                    if (!ctx.AsbRestCopy)
                    {
                        record.Submit("usebusinessdatelogic", Str(row, "usebusinessdatelogic"), 'c');
                    }

                    record.Submit("groupwithpriorindex", Str(row, "groupwithpriorindex"), 'c');
                }
                else
                {
                    await SubmitAssigneeAsync(ctx, record, row, processName, taskName, initOnBehalf);
                    record.Submit("approvalcomments", Str(row, "approvecmt"), 'c');
                    record.Submit("rejectcomments", Str(row, "rejectcmt"), 'c');
                    record.Submit("returncomments", Str(row, "returncmt"), 'c');
                    record.Submit("escalation", Str(row, "escalation"), 'c');
                    record.Submit("reminder", Str(row, "reminder"), 'c');
                    if (!ctx.AsbRestCopy)
                    {
                        record.Submit("usebusinessdatelogic", Str(row, "usebusinessdatelogic"), 'c');
                    }

                    if (ctx.AxGroupWithPriorIndex == string.Empty)
                    {
                        ctx.AxGroupWithPriorIndex = indexNo;
                    }

                    record.Submit("groupwithpriorindex", ctx.AxGroupWithPriorIndex, 'c');
                }

                record.Submit("useridentificationfilter", Str(row, "useridentificationfilter"), 'c');
                record.Submit("useridentificationfilter_of", Str(row, "useridentificationfilter_of"), 'c');
                record.Submit("mapfield_group", Str(row, "mapfield_group"), 'c');
                string transId = Str(row, "Transid");
                record.Submit("Transid", transId, 'c');
                string keyField = Str(row, "KeyField");
                record.Submit("KeyField", keyField, 'c');
                record.Submit("ExecOnApprove", Str(row, "ExecOnApprove"), 'c');

                string keyValue = string.Empty;
                if (!returnRecallOrParent)
                {
                    keyValue = isMakeType ? ctx.GlobKeyValue : GetValue(ctx, keyField);
                    record.Submit("KeyValue", keyValue, 'c');
                    if (isMakeType)
                    {
                        record.Submit("RecordId", await GetRecIDAsync(processName, transId, keyValue), 'n');
                    }
                }
                else
                {
                    record.Submit("KeyValue", Str(row, "KeyValue"), 'c');
                }

                string displayContent = DisplayLines(row, "DIsplayContent");
                string mDisplayContent = DisplayLines(row, "displaymcontent");
                SubmitDisplayFields(ctx, record, row, fillDefaultTexts: true);
                foreach (string column in new[] { "isoptional", "autoapprove" })
                {
                    record.Submit(column, Str(row, column), 'c');
                }

                record.Submit("FromUser", ctx.SessionUserName, 'c');
                record.Submit("PriorIndex", ctx.AxTaskPriorIndex, 'n');
                record.Submit("PriorTaskName", ctx.AxTaskPriorTask, 'c');
                record.Submit("PriorUserName", ctx.AxTaskPriorUserName, 'c');
                record.Submit("Initiator", ctx.AxTaskInitiator, 'c');
                record.Submit("initonbehalf", initOnBehalf, 'c');
                await PostAsync("AxActiveTasks", record);

                string displayText = FillDynamicParams(ctx, displayContent);
                if (displayText.Trim() == string.Empty)
                {
                    displayText = GetDisplayData(ctx);
                }

                if (displayText.Length > 0)
                {
                    await WriteStreamLoggedAsync("DIsplayContent", "AxActiveTasks", "(TaskId)=" + Q(taskId), displayText);
                }

                string mDisplayText = FillDynamicParams(ctx, mDisplayContent);
                if (mDisplayText.Length > 0)
                {
                    await WriteStreamLoggedAsync("displaymcontent", "AxActiveTasks", "(TaskId)=" + Q(taskId), mDisplayText);
                }

                // Returns, recalls and parent tasks always notify; other tasks when the
                // definition names a task notification. Reminders and escalations are handled
                // by the database job.
                ctx.IsTaskNotification = false;
                bool notify = returnRecallOrParent || Str(row, "tasknotification") != string.Empty;
                if (notify)
                {
                    ctx.IsTaskNotification = true;
                    await PublishMessageToRMQAsync(ctx, taskId, transId, processName, taskName, keyField, keyValue, false, false, true, false);
                }

                if (!IsReturnOrRecall(ctx) && !ctx.IsParentTask)
                {
                    ctx.AutoApproval = taskType.ToLowerInvariant() == "approve" && Str(row, "autoapprove").ToLowerInvariant() == "t";
                    if (ctx.AutoApproval)
                    {
                        if (ctx.AsbRestCopy)
                        {
                            await CallPEGApproveUsingTaskIdOnChildAsync(ctx, taskId);
                        }
                        else
                        {
                            await CallPEGApproveUsingTaskIdAsync(ctx, taskId);
                        }
                    }
                    else if (Str(row, "orphan_autoapproval").ToLowerInvariant() == "t")
                    {
                        // TASBPegObj ran it on a new TAxPEGActions (TransType := pTransid, its ASBDataObj).
                        PegActionsContext orphanCtx = ctx.AsbRestCopy ? ChildContext(ctx, transId, ctx.HostFormSession) : ctx;
                        await DoAutoApprovalForOrphanTasksAsync(orphanCtx, transId, taskId, processName, taskName, keyField, keyValue);
                    }
                }
            }
            finally
            {
                ctx.AutoApproval = false;
                ctx.IsTaskNotification = false;
            }
        }

        /// <summary>
        /// The assignee of a new V2 task. assigntoflg: 1 reporting manager, 2 actor, 3 role,
        /// 4 form field, 5 named user, 6 skip-level manager, 7 the acting user.
        /// </summary>
        private async Task SubmitAssigneeAsync(PegActionsContext ctx, XdsRecord record, DataRow row, string processName, string taskName, string initOnBehalf)
        {
            string assignToFlg = Str(row, "assigntoflg");
            record.Submit("assigntoflg", assignToFlg, 'c');
            string? toUser = null;
            switch (assignToFlg)
            {
                case "1":
                    toUser = await GetReportingManagerAsync(initOnBehalf != string.Empty ? initOnBehalf : ctx.SessionUserName);
                    break;
                case "2":
                    string toActor = Str(row, "AssignToActor");
                    if (toActor.ToLowerInvariant() == "none")
                    {
                        toActor = processName + taskName;
                    }

                    record.Submit("AssignToActor", toActor, 'c');
                    record.Submit("ActorFilter", await GetActorFilterAsync(ctx, toActor), 'c');
                    break;
                case "3":
                    record.Submit("AssignToRole", Str(row, "AssignToRole"), 'c');
                    string mapValue = MapFieldValue(ctx, Str(row, "MapField"));
                    record.Submit("MapFieldValue", mapValue, 'c');
                    Log.Debug("AddRecToAxActiveTasks/MapFieldValue {MapValue}", mapValue);
                    break;
                case "4":
                    toUser = FormFieldUser(ctx, Str(row, "formfieldname"));
                    break;
                case "5":
                    toUser = Str(row, "assignto");
                    break;
                case "6":
                    // skiplevelcnd: 1 the initiator's skip level, 2 the acting user's.
                    toUser = Str(row, "skiplevelcnd") switch
                    {
                        "1" => await GetSkipLevelRMAsync(initOnBehalf != string.Empty ? initOnBehalf : ctx.AxTaskInitiator),
                        "2" => await GetSkipLevelRMAsync(ctx.SessionUserName),
                        _ => string.Empty,
                    };
                    break;
                case "7" when !ctx.AsbRestCopy:
                    toUser = ctx.SessionUserName;
                    break;
            }

            if (toUser != null)
            {
                if (toUser != string.Empty)
                {
                    record.Submit("Grouped", "T", 'c');
                }

                record.Submit("ToUser", toUser, 'c');
            }
        }

        /// <summary>
        /// The user named by a form field ('transid.field' or 'field'): the field value, then the
        /// parser variable of the bare and of the qualified name (ignoring echoes of the name).
        /// </summary>
        private string FormFieldUser(PegActionsContext ctx, string actualFieldName)
        {
            int dotPos = actualFieldName.IndexOf('.');
            string fieldName = dotPos >= 0 ? actualFieldName.Substring(dotPos + 1) : actualFieldName;
            string toUser = GetValue(ctx, fieldName);
            if (toUser == string.Empty && ctx.Form?.HasParser == true)
            {
                toUser = ctx.Form.GetVarValue(fieldName);
                if (toUser == string.Empty || toUser == fieldName)
                {
                    toUser = ctx.Form.GetVarValue(actualFieldName);
                    if (toUser == actualFieldName)
                    {
                        toUser = string.Empty;
                    }
                }
            }

            return toUser;
        }

        /// <summary>The values of the comma separated map fields, joined with ','.</summary>
        private string MapFieldValue(PegActionsContext ctx, string mapField)
        {
            if (mapField == string.Empty)
            {
                return string.Empty;
            }

            var values = new List<string>();
            int idx = 1;
            string field = GetNthString(mapField, idx).Trim();
            while (field != string.Empty)
            {
                values.Add(GetValue(ctx, field));
                idx++;
                field = GetNthString(mapField, idx).Trim();
            }

            return string.Join(",", values);
        }

        /// <summary>The display, send and reason columns shared by the task-creating overloads.</summary>
        private void SubmitDisplayFields(PegActionsContext ctx, XdsRecord record, DataRow row, bool fillDefaultTexts)
        {
            record.Submit("DisplayIcon", Str(row, "DisplayIcon"), 'c');
            record.Submit("DisplayTitle", FillDynamicParams(ctx, Str(row, "DisplayTitle")), 'c');
            record.Submit("DIsplaySubTitle", FillDynamicParams(ctx, Str(row, "DIsplaySubTitle")), 'c');
            record.Submit("DisplayButtons", Str(row, "DisplayButtons"), 'c');
            foreach (string column in new[] { "returnable", "allowsend", "allowsendflg", "sendtoactor", "initiator_approval" })
            {
                record.Submit(column, Str(row, column), 'c');
            }

            string Text(string column) => fillDefaultTexts ? FillDynamicParams(ctx, Str(row, column)) : Str(row, column);
            record.Submit("approvereasons", Str(row, "approvereasons"), 'c');
            record.Submit("defapptext", Text("defapptext"), 'c');
            record.Submit("returnreasons", Str(row, "returnreasons"), 'c');
            record.Submit("defrettext", Text("defrettext"), 'c');
            record.Submit("rejectreasons", Str(row, "rejectreasons"), 'c');
            record.Submit("defregtext", Text("defregtext"), 'c');
        }
    }
}
