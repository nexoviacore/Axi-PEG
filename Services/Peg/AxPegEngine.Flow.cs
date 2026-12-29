using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Serilog;
using static AxPeg.Services.Peg.PegLegacy;

namespace AxPeg.Services.Peg
{
    // TAxPEG process flow: PEG start on save, command evaluation and next-task selection.
    // TXDS cursors are modelled as a row list plus a position; ClientDataSet filters as
    // LINQ predicates over the same rows.
    public sealed partial class AxPegEngine
    {
        /// <summary>
        /// TAxProvider.CheckAxProcessDef(transid, version): the active make-type definition
        /// rows of the transaction. The provider source is not part of PegModulesPascal, so
        /// this SQL is reconstructed and needs parity verification against the legacy service.
        /// </summary>
        public Task<List<DataRow>> AxProviderCheckAxProcessDefAsync(PegContext ctx, string version = "v2")
        {
            string table = version.ToLowerInvariant() == "v1" ? "axprocessdef" : "axprocessdefv2";
            return QueryAsync($"select * from {table} where lower(transid)={QL(ctx.TransType)} and " +
                              "lower(active)='t' and lower(tasktype)='make' order by IndexNo");
        }

        /// <summary>CheckAxProcessDef: starts or advances PEG for the saved transaction.</summary>
        public async Task CheckAxProcessDefAsync(PegContext ctx)
        {
            ctx.PEGGlobalKeyValue = string.Empty;
            ctx.PEGTaskEventDateTime = string.Empty;

            List<DataRow> v2Rows;
            try
            {
                v2Rows = await AxProviderCheckAxProcessDefAsync(ctx, "v2");
            }
            catch (Exception ex)
            {
                // The Pascal had no handler around this first call; the exception reached the caller.
                Log.Error(ex, "\\uAxPEG\\CheckAxProcessDef");
                throw;
            }

            if (v2Rows.Count > 0)
            {
                ctx.IsPEGV2 = true;
            }

            if (ctx.IsPEGV2)
            {
                await CheckAxProcessDef_PEGV2Async(ctx);
                return;
            }

            // PEG V1. Unreachable while IsPEGV2 starts as true (as in the Pascal constructor);
            // ported so the capability is not dropped without business approval (ADR 0012).
            try
            {
                List<DataRow> pegRows = await AxProviderCheckAxProcessDefAsync(ctx, "v1");
                foreach (DataRow row in pegRows)
                {
                    string keyField = Str(row, "KeyField");
                    ctx.PEGGlobalKeyValue = FieldValue(ctx, keyField);

                    string applicabilityExpr = Str(row, "Applicability");
                    bool applicability = applicabilityExpr == string.Empty || EvalExpr(ctx, applicabilityExpr).ToLowerInvariant() == "t";

                    string taskId = string.Empty;
                    string status;
                    if (!applicability)
                    {
                        Log.Debug("CheckAxProcessDef/Applicablity is false, so Skipping PEG init for this transaction.");
                        status = "skipped";
                    }
                    else
                    {
                        ctx.IsCurrentPEGTask = true;
                        taskId = await AddRecToAxActiveTasksAsync(ctx, row, "0", string.Empty);
                        ctx.IsCurrentPEGTask = false;
                        status = "made";
                    }

                    taskId = await AddRecToAxActiveTaskStatusAsync(ctx, row, taskId, status);
                    if (status == "made")
                    {
                        await PegInitAsync(ctx, row);
                    }

                    await AddRecToAxProcessAsync(ctx, row, taskId, status);
                }
            }
            catch (Exception ex)
            {
                Log.Error(ex, "\\uAxPEG\\CheckAxProcessDef");
                ctx.NoteStartError(ex);
            }
        }

        /// <summary>CheckAxProcessDef_PEGV2: evaluates the command set of each process of the transaction.</summary>
        public async Task CheckAxProcessDef_PEGV2Async(PegContext ctx)
        {
            try
            {
                List<DataRow> makeRows = await AxProviderCheckAxProcessDefAsync(ctx, "v2");
                if (makeRows.Count == 0)
                {
                    Log.Debug("CheckAxProcessDef_PEGV2/Process not found for this transaction.");
                    return;
                }

                foreach (DataRow makeRow in makeRows)
                {
                    string processName = Str(makeRow, "ProcessName");
                    List<DataRow>? processRows = await GetAxProcessDefAsync(ctx, ctx.TransType, processName);
                    if (processRows == null)
                    {
                        // The Pascal dereferenced the nil dataset here and left the loop through its handler.
                        throw new InvalidOperationException("GetAxProcessDef returned no dataset.");
                    }

                    ctx.IsFirstMake = true;
                    await EVALProcessSetAsync(ctx, processRows, 0);
                }
            }
            catch (Exception ex)
            {
                Log.Error(ex, "\\uAxPEG\\CheckAxProcessDef_PEGV2");
                ctx.NoteStartError(ex);
            }
        }

        /// <summary>GetAxProcessDef: the V2 definition rows with the process master owner columns; null on error.</summary>
        public async Task<List<DataRow>?> GetAxProcessDefAsync(PegContext ctx, string transType, string processName = "")
        {
            try
            {
                string sql = "SELECT ppm.powner as processowner , ppm.pownerflg as processownerflg, ppm.amendment, pdv.* " +
                             " FROM AxprocessDefV2 pdv " +
                             " JOIN axpdef_peg_processmaster ppm ON pdv.processname = ppm.caption ";
                string where = $" WHERE lower(transid)={QL(transType)} and lower(active)='t' ";
                if (processName != string.Empty)
                {
                    where += $" and lower(processname)={QL(processName)}";
                }

                if (ctx.IsAmendmentEnabled && processName == string.Empty)
                {
                    where += " and lower(ppm.amendment)='t' ";
                }
                else
                {
                    where += " and (ppm.amendment is null or ppm.amendment = '' or lower(ppm.amendment)<> 't')";
                }

                return await QueryAsync(sql + where + " order by IndexNo ");
            }
            catch (Exception ex)
            {
                Log.Error(ex, "\\uAxPEG\\GetAxProcessDef");
                ctx.NoteStartError(ex);
                return null;
            }
        }

        /// <summary>
        /// EVALProcessSet: walks the command rows (if / else if / else / end / break and tasks)
        /// from position <paramref name="start"/>, creating the tasks that apply.
        /// </summary>
        public async Task EVALProcessSetAsync(PegContext ctx, IReadOnlyList<DataRow> rows, int start, string priorIndex = "0", string priorTask = "")
        {
            try
            {
                ctx.IsCurrentPEGTask = false;
                bool isBreak = false;
                bool result = true;
                bool skip = false;
                bool isTaskAdded = false;
                bool skipSubTasks = false;
                bool isFirstTime = true;
                if (rows.Count == 0)
                {
                    return;
                }

                for (int i = start; i < rows.Count; i++)
                {
                    if (isBreak)
                    {
                        break;
                    }

                    DataRow row = rows[i];
                    string parentTask;
                    bool isSubTask;

                    string command = Str(row, "TaskType").ToLowerInvariant();
                    if (isFirstTime)
                    {
                        // A save that resumes inside an if-chain must not evaluate its else branches.
                        if (command == "else" || command == "else if")
                        {
                            skip = true;
                        }

                        isFirstTime = false;
                    }

                    string condition = Str(row, "Applicability");
                    string grouping = Str(row, "groupwithprior").ToLowerInvariant();
                    string indexNo = Str(row, "IndexNo");

                    if (!isTaskAdded && command.Trim() == string.Empty && grouping == "f")
                    {
                        result = true;
                    }

                    Log.Debug("Command : {Command}.  Condition : {Condition}.  Grouping : {Grouping}", command, condition, grouping);

                    // A condition on the first make decides whether PEG starts at all.
                    if (indexNo == "1" && command == "make" && condition.Trim() != string.Empty)
                    {
                        result = EvalExpr(ctx, condition).ToLowerInvariant() == "t";
                        if (!result)
                        {
                            break;
                        }
                    }

                    if (command == "if")
                    {
                        result = EvalExpr(ctx, condition).ToLowerInvariant() == "t";
                        skip = result;
                    }
                    else if (command == "else if")
                    {
                        result = !skip && !result;
                        if (result)
                        {
                            result = EvalExpr(ctx, condition).ToLowerInvariant() == "t";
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
                    else
                    {
                        if (!isTaskAdded || grouping == string.Empty || grouping == "t")
                        {
                            if (grouping == "f")
                            {
                                ctx.AxGroupWithPriorIndex = indexNo;
                            }

                            string processName = Str(row, "ProcessName");
                            string taskName = Str(row, "TaskName");
                            if (taskName.Trim() != string.Empty)
                            {
                                string taskType = Str(row, "TaskType");
                                parentTask = Str(row, "parenttaskname");
                                isSubTask = parentTask.Trim() != string.Empty;

                                string keyField = Str(row, "KeyField");
                                if (ctx.IsFirstMake)
                                {
                                    ctx.PEGGlobalKeyValue = FieldValue(ctx, keyField);
                                }

                                Log.Debug("EVALProcessSet/ProcessName : {ProcessName}. TaskName : {TaskName}", processName, taskName);

                                string taskId = string.Empty;
                                string status = string.Empty;
                                if (isSubTask && skipSubTasks)
                                {
                                    status = "skipped";
                                    taskId = string.Empty;
                                }
                                else if (result)
                                {
                                    if (taskType.ToLowerInvariant() == "make" && ctx.IsFirstMake)
                                    {
                                        ctx.IsCurrentPEGTask = true;
                                        ctx.CurMakeIsSubTask = isSubTask;
                                        ctx.CurMakeTasksParent = parentTask;
                                        taskId = await AddRecToAxActiveTasksAsync(ctx, row, priorIndex, priorTask);
                                        ctx.IsCurrentPEGTask = false;
                                        status = "made";
                                    }
                                    else if (ctx.CurMakeIsSubTask && !isSubTask)
                                    {
                                        // The last sub task is done: reopen the parent task.
                                        ctx.IsParentTask = true;
                                        List<DataRow>? parentRows = await GetParentTaskXDSOfSubTaskAsync(ctx, processName, ctx.CurMakeTasksParent, ctx.PEGGlobalKeyValue);
                                        taskId = await AddRecToAxActiveTasksAsync(ctx, parentRows?.FirstOrDefault(), priorIndex, priorTask);
                                        ctx.IsParentTask = false;
                                        isBreak = true;
                                    }
                                    else
                                    {
                                        (bool hasSubTasks, string subTaskNames) = await HasSubTasksAsync(ctx, processName, parentTask, ctx.PEGGlobalKeyValue);
                                        if (hasSubTasks)
                                        {
                                            if (await HasActiveSubTasksAsync(ctx, processName, parentTask, ctx.PEGGlobalKeyValue, subTaskNames))
                                            {
                                                isBreak = true;
                                            }
                                            else if (await HaveSubTasksCompletedAsync(ctx, processName, taskName, ctx.PEGGlobalKeyValue))
                                            {
                                                skipSubTasks = true;
                                            }
                                            else
                                            {
                                                taskId = await AddRecToAxActiveTasksAsync(ctx, row, priorIndex, priorTask);
                                            }
                                        }
                                        else
                                        {
                                            taskId = await AddRecToAxActiveTasksAsync(ctx, row, priorIndex, priorTask);
                                        }
                                    }

                                    if (taskId != string.Empty)
                                    {
                                        isTaskAdded = true;
                                    }
                                }
                                else
                                {
                                    Log.Debug("EVALProcessSet/ Skipping PEG init for this transaction.");
                                    status = "skipped";
                                    taskId = string.Empty;
                                }

                                if (taskType.ToLowerInvariant() == "make" && ctx.IsFirstMake)
                                {
                                    taskId = await AddRecToAxActiveTaskStatusAsync(ctx, row, taskId, status);
                                    await RegisterAxActiveParamsAsync(ctx, processName, taskName, ctx.PEGGlobalKeyValue, ctx.TransType);
                                    if (status == "made")
                                    {
                                        ctx.IsFirstMake = false;
                                        await PegInit_PEGV2Async(ctx, row);
                                        await AddRecToAxProcessAsync(ctx, row, taskId, status);
                                        await DoAutoForwardForSameUserAsync(ctx, taskId);
                                        return;
                                    }

                                    if (status == "skipped")
                                    {
                                        isBreak = true;
                                    }
                                }
                            }
                        }
                        else
                        {
                            // grouping 'f' (after prior) once a task was added
                            isBreak = true;
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "Error in EVALProcessSet");
                ctx.NoteStartError(ex);
            }
        }

        /// <summary>PegInit_PEGV2: moves the process on from the task just made.</summary>
        public async Task PegInit_PEGV2Async(PegContext ctx, DataRow? row)
        {
            if (row == null)
            {
                return;
            }

            string curProcIndexNo = Str(row, "IndexNo");
            string curProcTaskName = Str(row, "Taskname");
            string curProcessName = Str(row, "ProcessName");
            string keyValue = FieldValue(ctx, Str(row, "KeyField"));
            _ = int.Parse(curProcIndexNo, CultureInfo.InvariantCulture) + 1; // StrToInt raised on a bad index

            if (await CanInitiatePEGAsync(ctx, curProcessName, curProcTaskName, curProcIndexNo, keyValue))
            {
                await GetNextTask_PEGV2Async(ctx, curProcTaskName, curProcessName, keyValue, ctx.TransType);
            }
        }

        /// <summary>CanInitiatePEG: opens the other make tasks of the same index and reports whether all of them are done.</summary>
        public async Task<bool> CanInitiatePEGAsync(PegContext ctx, string processName, string taskName, string indexNo, string keyValue)
        {
            try
            {
                List<DataRow> sameIndexRows = await QueryAsync(
                    "SELECT ppm.powner as processowner , ppm.pownerflg as processownerflg,pdv.* " +
                    " FROM AxprocessDefV2 pdv " +
                    " JOIN axpdef_peg_processmaster ppm ON pdv.processname = ppm.caption " +
                    " WHERE " +
                    $"lower(ProcessName)={QL(processName)} and lower(Taskname) <>{QL(taskName)} and lower(active)='t' and " +
                    $" indexno = {Num(indexNo)} and " +
                    " not exists (select taskname from AxActiveTasks b where pdv.taskname=b.taskname  and " +
                    $"lower(b.keyvalue) = {QL(keyValue)} and  indexno = {Num(indexNo)}) " +
                    " order by IndexNo asc");
                foreach (DataRow row in sameIndexRows)
                {
                    await AddRecToAxActiveTasksAsync(ctx, row, "0", string.Empty);
                }

                List<DataRow> pending = await QueryAsync(
                    "Select * from AxActiveTasks a where " +
                    $"lower(ProcessName)={QL(processName)} and lower(Keyvalue) = {QL(keyValue)} and " +
                    $" indexno={Num(indexNo)} and " +
                    " not exists(select taskid from AxActiveTaskStatus b where a.taskid=b.taskid)");
                return pending.Count == 0;
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "CanInitiatePEG/ Error");
                ctx.NoteStartError(ex);
                return true;
            }
        }

        /// <summary>GetNextTask_PEGV2: finds where the command set continues after the current task and evaluates from there.</summary>
        public async Task GetNextTask_PEGV2Async(PegContext ctx, string curTaskName, string curProcessName, string keyValue, string transId)
        {
            List<DataRow> rows = await QueryAsync(
                "SELECT ppm.powner as processowner , ppm.pownerflg as processownerflg,pdv.*  " +
                " FROM AxprocessDefV2 pdv " +
                " JOIN axpdef_peg_processmaster ppm ON pdv.processname = ppm.caption " +
                $" WHERE lower(ProcessName)={QL(curProcessName)} and lower(active)='t' ORDER BY IndexNo asc");
            if (rows.Count == 0)
            {
                Log.Debug("GetNextTask_PEGV2/Process not found for this transaction.");
                return;
            }

            // AxPeg_NextLevel: an optional form field that jumps straight to a later level,
            // marking the levels in between as skipped.
            string axPegNextLevel = "0";
            int nextLevel = 0;
            if (ctx.HasField("AxPeg_NextLevel"))
            {
                axPegNextLevel = FieldValue(ctx, "AxPeg_NextLevel");
                if (axPegNextLevel.Trim() != string.Empty && int.TryParse(axPegNextLevel.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed))
                {
                    nextLevel = parsed;
                }
                else
                {
                    axPegNextLevel = "0";
                }
            }

            Log.Debug("GetNextTask_PEGV2/Value of AxPeg_NextLevel {NextLevel}", axPegNextLevel);

            int current = rows.FindIndex(r => string.Equals(Str(r, "TaskName"), curTaskName, StringComparison.OrdinalIgnoreCase));
            if (current < 0)
            {
                Log.Debug("GetNextTask_PEGV2/Task not found for this transaction.");
                return;
            }

            if (nextLevel > 1)
            {
                string priorTaskName = Str(rows[current], "TaskName");
                string priorIndexNo = Str(rows[current], "IndexNo");
                int priorIndex = int.Parse(priorIndexNo, CultureInfo.InvariantCulture);
                if (nextLevel <= priorIndex)
                {
                    Log.Debug("GetNextTask_PEGV2/Next level index ({NextLevel}) cannot be less than than current task level index ({PriorIndex}).", axPegNextLevel, priorIndexNo);
                    return;
                }

                List<DataRow> between = rows.Where(r =>
                        Str(r, "tasktype").ToLowerInvariant() is "make" or "approve" or "check" &&
                        Str(r, "taskname").ToLowerInvariant() != curTaskName.ToLowerInvariant() &&
                        RowIndexNo(r) > priorIndex)
                    .ToList();
                if (between.Count == 0)
                {
                    Log.Debug("GetNextTask_PEGV2/Task not found for this transaction.");
                    return;
                }

                // Mirrors the cursor loop: stop at the target level or at the last row.
                for (int i = 0; i < between.Count; i++)
                {
                    if (RowIndexNo(between[i]) >= nextLevel)
                    {
                        break;
                    }

                    await AddRecToAxActiveTaskStatusAsync(ctx, between[i], string.Empty, "skipped");
                }

                int target = rows.FindIndex(r => RowIndexNo(r) == nextLevel);
                if (target >= 0)
                {
                    await RegisterAxActiveParamsAsync(ctx, curProcessName, curTaskName, keyValue, transId);
                    await EVALProcessSetAsync(ctx, rows, target, priorIndexNo, priorTaskName);
                }
                else
                {
                    Log.Debug("GetNextTask_PEGV2/Task not found for this transaction with index {NextLevel}", axPegNextLevel);
                }

                return;
            }

            (bool active, string groupWithPriorIndex) = await IsSameGroupedIndexTaskExistsAndActiveAsync(ctx, curProcessName, curTaskName, transId);
            if (active)
            {
                Log.Debug("GetNextTask_PEGV2/ Parallel taks found and the task is active. So skipping the GetNextTask process now.");
                return;
            }

            string maxIndexNo = await GetMaxIndexNoAsync(ctx, curProcessName, groupWithPriorIndex);
            if (!int.TryParse(maxIndexNo.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out int maxIndex))
            {
                return;
            }

            int located = rows.FindIndex(r => RowIndexNo(r) == maxIndex);
            if (located >= 0 && located + 1 < rows.Count)
            {
                string priorTaskName = Str(rows[located], "TaskName");
                string priorIndexNo = Str(rows[located], "IndexNo");
                await RegisterAxActiveParamsAsync(ctx, curProcessName, curTaskName, keyValue, transId);
                await EVALProcessSetAsync(ctx, rows, located + 1, priorIndexNo, priorTaskName);
            }
        }

        // ---- PEG V1 ---------------------------------------------------------------

        /// <summary>PegInit (V1): opens the next task(s) after the one just made.</summary>
        public async Task PegInitAsync(PegContext ctx, DataRow? row)
        {
            if (row == null)
            {
                return;
            }

            string curProcIndexNo = Str(row, "IndexNo");
            string curProcTaskName = Str(row, "Taskname");
            string curProcessName = Str(row, "ProcessName");
            string keyValue = FieldValue(ctx, Str(row, "KeyField"));
            _ = int.Parse(curProcIndexNo, CultureInfo.InvariantCulture) + 1;

            if (!await CanInitiatePEGAsync(ctx, curProcessName, curProcTaskName, curProcIndexNo, keyValue))
            {
                return;
            }

            List<DataRow> nextRows = await GetNextTaskAsync(ctx, curProcTaskName, curProcessName, ctx.TransType);
            bool isFirstTime = true;
            foreach (DataRow next in nextRows)
            {
                bool applicability = true;
                if (!isFirstTime)
                {
                    // GetNextTask evaluated only the first row; the other sub indexes are checked here.
                    string applicabilityExpr = Str(next, "Applicability");
                    applicability = applicabilityExpr == string.Empty || EvalExpr(ctx, applicabilityExpr).ToLowerInvariant() == "t";
                }

                if (applicability)
                {
                    await AddRecToAxActiveTasksAsync(ctx, next, curProcIndexNo, curProcTaskName);
                }

                isFirstTime = false;
            }
        }

        /// <summary>
        /// GetNextTask (V1): the rows of the next applicable task. Returns the filtered view the
        /// Pascal left on its dataset. Raises "Task X not found." when the NextTask expression
        /// names a task that does not exist.
        /// </summary>
        public async Task<List<DataRow>> GetNextTaskAsync(PegContext ctx, string curTaskName, string curProcessName, string transId)
        {
            List<DataRow> all = await QueryAsync(
                $"select * from AxProcessDef where lower(ProcessName)={QL(curProcessName)} and lower(active)='t' order by IndexNo,SubIndexNo asc");
            List<DataRow> view = all;
            bool nextTaskFound = false;
            bool isFirstTime = true;

            // The Pascal loop could spin forever on a cyclic NextTask chain; bounded here
            // (intentional parity deviation, reliability).
            int guard = all.Count * 2 + 10;
            while (view.Count > 0)
            {
                if (--guard < 0)
                {
                    throw new InvalidOperationException("GetNextTask: the task chain of process " + curProcessName + " does not terminate.");
                }

                string current = curTaskName;
                view = all.Where(r => string.Equals(Str(r, "TaskName"), current, StringComparison.OrdinalIgnoreCase)).ToList();
                string nextTaskExpr = Str(view, "NextTask");
                int curIndexNo = Int(view, "IndexNo");
                if (nextTaskExpr != string.Empty)
                {
                    string nextTask = EvalExpr(ctx, nextTaskExpr);
                    if (nextTask != string.Empty)
                    {
                        view = all.Where(r => string.Equals(Str(r, "TaskName"), nextTask, StringComparison.OrdinalIgnoreCase)).ToList();
                        if (view.Count == 0)
                        {
                            throw new InvalidOperationException("Task " + nextTask + " not found.");
                        }

                        nextTaskFound = true;
                    }
                }

                if (!nextTaskFound)
                {
                    if (!isFirstTime)
                    {
                        int curSubIndexNo = Int(view, "SubIndexNo");
                        view = all.Where(r => RowIndexNo(r) == curIndexNo && RowInt(r, "SubIndexNo") == curSubIndexNo + 1).ToList();
                        nextTaskFound = view.Count > 0;
                    }

                    if (!nextTaskFound)
                    {
                        view = all.Where(r => RowIndexNo(r) == curIndexNo + 1).ToList();
                        nextTaskFound = view.Count > 0;
                    }
                }

                if (!nextTaskFound)
                {
                    Log.Debug("GetNextTask : Next task not found.");
                    return view;
                }

                string applicabilityExpr = Str(view, "Applicability");
                bool applicability = applicabilityExpr == string.Empty || EvalExpr(ctx, applicabilityExpr).ToLowerInvariant() == "t";
                if (applicability)
                {
                    return view;
                }

                curTaskName = Str(view, "TaskName");
                view = all;
                nextTaskFound = false;
                isFirstTime = false;
            }

            return view;
        }

        // ---- Cancel ---------------------------------------------------------------

        /// <summary>CancelPEGActiveTasks: marks the open tasks of the record as cancelled.</summary>
        public async Task CancelPEGActiveTasksAsync(PegContext ctx)
        {
            try
            {
                List<DataRow> pegRows = await AxProviderCheckAxProcessDefAsync(ctx, "v2");
                if (pegRows.Count == 0)
                {
                    return;
                }

                string keyField = await GetKeyFieldAsync(ctx);
                if (keyField == string.Empty)
                {
                    Log.Debug("Invalid KeyField.");
                    return;
                }

                string keyValue = FieldValue(ctx, keyField);
                string sql = await IsOracleAsync(ctx)
                    ? "SELECT TaskId, a.* " +
                      " FROM ( " +
                      " SELECT a.TaskId AS taskid1, a.*, ROW_NUMBER() OVER (PARTITION BY a.TaskId ORDER BY NULL) AS rn " +
                      " FROM AxActiveTasks a " +
                      $" WHERE lower(transid) = {QL(ctx.TransType)}" +
                      $" AND lower(KeyField) = {QL(keyField)}" +
                      $" AND lower(KeyValue) = {QL(keyValue)}" +
                      " AND a.TaskId NOT IN ( " +
                      "   SELECT taskid FROM axactivetaskstatus " +
                      " ) " +
                      " ) a " +
                      " WHERE rn = 1 "
                    : "Select DISTINCT ON (a.TaskId) TaskId,a.* from AxActiveTasks a where " +
                      $"(transid)={QL(ctx.TransType)} and lower(KeyField)={QL(keyField)} and " +
                      $"lower(KeyValue)={QL(keyValue)} and taskid not in " +
                      " (select taskid from axactivetaskstatus) ";

                foreach (DataRow row in await QueryAsync(sql))
                {
                    await AddRecToAxActiveTaskStatusAsync(ctx, row, Str(row, "TaskId"), "cancelled");
                }
            }
            catch (Exception ex)
            {
                Log.Error(ex, "\\uAxPEG\\CancelPEGActiveTasks");
            }
        }

        // ---- ClientDataSet filter helpers -----------------------------------------

        private static int? RowInt(DataRow row, string column)
        {
            string text = Str(row, column).Trim();
            return decimal.TryParse(text, NumberStyles.Number, CultureInfo.InvariantCulture, out decimal value) ? (int)value : null;
        }

        private static int? RowIndexNo(DataRow row) => RowInt(row, "IndexNo");
    }
}
