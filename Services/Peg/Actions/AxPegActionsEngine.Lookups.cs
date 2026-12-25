using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Threading.Tasks;
using Serilog;
using static AxPeg.Services.Peg.PegLegacy;

namespace AxPeg.Services.Peg.Actions
{
    /// <summary>
    /// A TXDS handed between routines with its cursor (a filtered ClientDataSet). As in a
    /// TDataSet, Next on the last row sets Eof and leaves the cursor on that row.
    /// </summary>
    public sealed class PegRowCursor
    {
        public PegRowCursor(List<DataRow> rows, int position = 0)
        {
            Rows = rows;
            Position = rows.Count == 0 ? 0 : Math.Clamp(position, 0, rows.Count - 1);
            Eof = rows.Count == 0;
        }

        public List<DataRow> Rows { get; }

        public int Position { get; private set; }

        public bool Eof { get; private set; }

        /// <summary>The current record; null only for an empty dataset.</summary>
        public DataRow? Current => Rows.Count == 0 ? null : Rows[Position];

        public void Next()
        {
            if (Position < Rows.Count - 1)
            {
                Position++;
            }
            else
            {
                Eof = true;
            }
        }
    }

    // Read-only lookups of TAxPEGActions.
    public sealed partial class AxPegActionsEngine
    {
        // ---- Generic lookups (where / order fragments are built by the callers with Q / QL) ----

        /// <summary>
        /// GetFieldDataFromDB: the first value of a column, or with <paramref name="fetchAllData"/>
        /// every non-empty value joined with ','. '' on error.
        /// </summary>
        private async Task<string> GetFieldDataFromDBAsync(string tableName, string fieldName, string whereCond, string orderBy, bool fetchAllData = false)
        {
            try
            {
                List<DataRow> rows = await QueryAsync(BuildSelect(fieldName, tableName, whereCond, orderBy));
                if (rows.Count == 0)
                {
                    return string.Empty;
                }

                if (!fetchAllData)
                {
                    return Str(rows[0], fieldName);
                }

                return string.Join(",", rows.Select(row => Str(row, fieldName)).Where(value => value != string.Empty));
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "Error in GetFieldDataFromDB");
                return string.Empty;
            }
        }

        /// <summary>
        /// GetUserFromProcess: like GetFieldDataFromDB; with <paramref name="fetchAllData"/> the
        /// first row's initiator comes first, followed by every non-empty value.
        /// </summary>
        private async Task<string> GetUserFromProcessAsync(string tableName, string fieldName, string whereCond, string orderBy, bool fetchAllData = false)
        {
            try
            {
                string columns = fetchAllData ? fieldName + ",initiator" : fieldName;
                List<DataRow> rows = await QueryAsync(BuildSelect(columns, tableName, whereCond, orderBy));
                if (rows.Count == 0)
                {
                    return string.Empty;
                }

                if (!fetchAllData)
                {
                    return Str(rows[0], fieldName);
                }

                var values = new List<string> { Str(rows[0], "initiator") };
                values.AddRange(rows.Select(row => Str(row, fieldName)).Where(value => value != string.Empty));
                return string.Join(",", values);
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "Error in GetUserFromProcess");
                return string.Empty;
            }
        }

        /// <summary>GetDataRowCount: number of matching rows; 0 on error.</summary>
        private async Task<int> GetDataRowCountAsync(string tableName, string fieldName, string whereCond, string orderBy)
        {
            try
            {
                return (await QueryAsync(BuildSelect(fieldName, tableName, whereCond, orderBy))).Count;
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "Error in GetDataRowCount");
                return 0;
            }
        }

        private static string BuildSelect(string columns, string tableName, string whereCond, string orderBy)
        {
            string sql = "select " + columns + " from " + tableName;
            if (whereCond != string.Empty)
            {
                sql += " where " + whereCond;
            }

            if (orderBy != string.Empty)
            {
                sql += " Order by " + orderBy;
            }

            return sql;
        }

        // ---- Process / task definition lookups -------------------------------------

        /// <summary>GetProcessTable: the process table of a process master caption; '' when absent.</summary>
        public async Task<string> GetProcessTableAsync(string processName)
        {
            try
            {
                List<DataRow> rows = await QueryAsync($"Select ProcessTable from axpdef_peg_processmaster where lower(caption) = {QL(processName)}");
                return Str(rows, "ProcessTable");
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "Error in GetProcessTable");
                return string.Empty;
            }
        }

        /// <summary>GetTaskType: the task type of an active task; '' when absent.</summary>
        public async Task<string> GetTaskTypeAsync(string taskId)
        {
            try
            {
                List<DataRow> rows = await QueryAsync($"Select TaskType from AxActiveTasks where  TaskId = {QL(taskId)}");
                return Str(rows, "TaskType");
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "Error in GetTaskType");
                return string.Empty;
            }
        }

        /// <summary>GetDisplayTextDetails: 'displayicon$#$displaytitle' of an active task.</summary>
        public async Task<string> GetDisplayTextDetailsAsync(string taskId)
        {
            try
            {
                List<DataRow> rows = await QueryAsync($"Select displayicon,displaytitle from axactivetasks where lower(taskid) = {QL(taskId)}");
                return rows.Count > 0 ? Str(rows[0], "displayicon") + "$#$" + Str(rows[0], "displaytitle") : string.Empty;
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "Error in GetDisplayTextDetails");
                return string.Empty;
            }
        }

        /// <summary>GetTimeLineTitle: TimelineTitle of the V2 task definition.</summary>
        public async Task<string> GetTimeLineTitleAsync(string processName, string taskName, string transId, string indexNo)
        {
            try
            {
                List<DataRow> rows = await QueryAsync(
                    $"select * from axprocessdefv2 where lower(ProcessName)={QL(processName)} and lower(TaskName)={QL(taskName)} and " +
                    $"lower(Transid)={QL(transId)} and Indexno ={Num(indexNo)}");
                return Str(rows, "TimelineTitle");
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "Error in GetTimeLineTitle");
                return string.Empty;
            }
        }

        /// <summary>GetTaskName: the V1 task at an index.</summary>
        public async Task<string> GetTaskNameAsync(string indexNo, string processName, string transId)
        {
            List<DataRow> rows = await QueryAsync(
                $"select TaskName from AxProcessDef where lower(ProcessName)={QL(processName)} and  IndexNo = {Num(indexNo)} and lower(Transid)={QL(transId)}");
            return Str(rows, "TaskName");
        }

        /// <summary>GetCurrentIndex: the V1 index of a task.</summary>
        public async Task<string> GetCurrentIndexAsync(string taskName, string processName, string transId)
        {
            List<DataRow> rows = await QueryAsync(
                $"select IndexNo from AxProcessDef where lower(ProcessName)={QL(processName)} and lower(TaskName) = {QL(taskName)} and lower(Transid)={QL(transId)}");
            return Str(rows, "IndexNo");
        }

        /// <summary>IsPEGV2Process: always true (the Pascal exits before its lookup).</summary>
        public static bool IsPEGV2Process(string processName, string transId) => true;

        // ---- Same-index / grouped task handling (V1) -------------------------------

        /// <summary>GetSameIndexTaskNames: other active V1 tasks at the same index.</summary>
        public async Task<List<string>> GetSameIndexTaskNamesAsync(string curProcessName, string curTaskName, string transId, string curIndex)
        {
            try
            {
                List<DataRow> rows = await QueryAsync(
                    $"select * from AxProcessDef where lower(transid)={QL(transId)} and lower(ProcessName)={QL(curProcessName)} and " +
                    $"lower(Taskname)<>{QL(curTaskName)} and lower(active)='t' and IndexNo = {Num(curIndex)}");
                return rows.Select(row => Str(row, "TaskName")).ToList();
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "Error in GetSameIndexTaskNames");
                return new List<string>();
            }
        }

        private static string LowerInList(IEnumerable<string> names) => string.Join(",", names.Select(QL));

        /// <summary>
        /// SkipAndUpdateAllOtherTasksWithSameGroup: marks the open tasks of the same group as
        /// skipped when more than one task shares it.
        /// </summary>
        public async Task SkipAndUpdateAllOtherTasksWithSameGroupAsync(PegActionsContext ctx, string curProcessName, string taskName, string transId)
        {
            try
            {
                string group = await GetFieldDataFromDBAsync("AxActiveTasks", "IsGrouped",
                    $"lower(processname) = {QL(curProcessName)} and lower(transid)={QL(transId)} and lower(taskname)={QL(taskName)}",
                    " eventdatetime desc");

                // The Pascal compared IsGrouped with the unquoted group value, so an empty or
                // non-numeric value made the SQL fail and nothing was skipped. An empty group
                // still skips nothing; other values are compared as quoted text (ADR 0007).
                if (group == string.Empty)
                {
                    return;
                }

                string groupWhere = $"lower(ProcessName) = {QL(curProcessName)} and lower(transid)={QL(transId)} and lower(IsGrouped) = {QL(group)}";
                int rowCount = await GetDataRowCountAsync("AxActiveTasks", "IsGrouped", groupWhere, string.Empty);
                if (rowCount > 1)
                {
                    List<DataRow> tasks = await QueryAsync(
                        "select TaskId,TaskName,KeyField from AxActiveTasks a where " + groupWhere +
                        " and  not exists(select taskid from AxActiveTaskStatus b where a.taskid=b.taskid )");
                    foreach (DataRow task in tasks)
                    {
                        await UpdateSkippedTaskAsync(ctx, Str(task, "TaskId"), Str(task, "TaskName"), Str(task, "KeyField"));
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "Error in SkipAndUpdateAllOtherTasksWithSameGroup");
            }
        }

        /// <summary>SkipAndUpdateAllOtherTasksWithSameIndex: marks the other open tasks at the index as skipped.</summary>
        public async Task SkipAndUpdateAllOtherTasksWithSameIndexAsync(PegActionsContext ctx, string curProcessName, string taskName, string transId, string curIndex)
        {
            try
            {
                List<string> names = await GetSameIndexTaskNamesAsync(curProcessName, taskName, transId, curIndex);
                if (names.Count == 0)
                {
                    return;
                }

                List<DataRow> tasks = await QueryAsync(
                    $"select TaskId,TaskName,KeyField from AxActiveTasks a where lower(ProcessName) = {QL(curProcessName)} and " +
                    $"lower(transid)={QL(transId)} and lower(TaskName) in ({LowerInList(names)}) and " +
                    " not exists(select taskid from AxActiveTaskStatus b where a.taskid=b.taskid )");
                foreach (DataRow task in tasks)
                {
                    await UpdateSkippedTaskAsync(ctx, Str(task, "TaskId"), Str(task, "TaskName"), Str(task, "KeyField"));
                }
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "Error in SkipAndUpdateAllOtherTasksWithSameIndex");
            }
        }

        /// <summary>IsSameIndexTaskExistsAndActive: another task at the index is still open for the record.</summary>
        public async Task<bool> IsSameIndexTaskExistsAndActiveAsync(PegActionsContext ctx, string curProcessName, string taskName, string transId, string curIndex)
        {
            try
            {
                List<string> names = await GetSameIndexTaskNamesAsync(curProcessName, taskName, transId, curIndex);
                if (names.Count == 0)
                {
                    return false;
                }

                List<DataRow> rows = await QueryAsync(
                    $"select TaskId from AxActiveTasks a where lower(ProcessName) = {QL(curProcessName)} and " +
                    $"lower(transid)={QL(transId)} and lower(TaskName) in ({LowerInList(names)}) and " +
                    $"lower(Keyvalue) = {QL(ctx.GlobKeyValue)} and " +
                    " not exists(select taskid from AxActiveTaskStatus b where a.taskid=b.taskid )");
                return rows.Count > 0;
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "Error in IsSameIndexTaskExistsAndActive");
                return false;
            }
        }

        /// <summary>GetMaxSubIndexNo: sub index of the latest task at the index (1 when none).</summary>
        public async Task<int> GetMaxSubIndexNoAsync(PegActionsContext ctx, string processName, string curIndexNo)
        {
            try
            {
                List<DataRow> rows = await QueryAsync(
                    "select processname ,taskname ,keyvalue ,subindexno,eventdatetime from axactivetasks a where " +
                    $"lower(ProcessName) = {QL(processName)} and lower(Keyvalue) = {QL(ctx.GlobKeyValue)} and " +
                    $" IndexNo={Num(curIndexNo)}  order by eventdatetime desc,subindexno desc");
                return rows.Count > 0 ? Int(rows, "subindexno") : 1;
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "Error in IsSameIndexTaskExistsAndActive");
                return 1;
            }
        }

        // ---- Next / prior task lookups ---------------------------------------------

        /// <summary>The AxForward failure when the task has no other task at its index to forward to.</summary>
        public static string NoForwardTaskMessage(string taskName, string processName) =>
            $"AxForward: no task to forward to after '{taskName}' at its level in process '{processName}'.";

        /// <summary>
        /// GetNextTaskForAxForward: the V1 tasks at the current task's index, positioned on the
        /// task that follows the current one (end of data when it is the last).
        /// </summary>
        public async Task<PegRowCursor> GetNextTaskForAxForwardAsync(string curTaskName, string curProcessName, string transId)
        {
            List<DataRow> all = await QueryAsync(
                $"select * from AxProcessDef where lower(ProcessName)={QL(curProcessName)} and lower(Transid)={QL(transId)} order by IndexNo asc");
            var cursor = new PegRowCursor(all);
            bool taskFound = false;
            if (all.Count > 0)
            {
                // Filter on the task name, then on its index (the cursor stays filtered).
                string current = curTaskName.ToLowerInvariant();
                DataRow? currentRow = all.FirstOrDefault(row => Str(row, "TaskName").ToLowerInvariant() == current);
                cursor = new PegRowCursor(currentRow == null
                    ? new List<DataRow>()
                    : all.Where(row => Str(row, "IndexNo") == Str(currentRow, "IndexNo")).ToList());
                string previous = string.Empty;
                while (!cursor.Eof)
                {
                    if (previous == current)
                    {
                        taskFound = true;
                        break;
                    }

                    previous = Str(cursor.Current!, "TaskName").ToLowerInvariant();
                    cursor.Next();
                }
            }

            if (!taskFound)
            {
                Log.Debug("GetNextTaskForAxForward/ Only one index found in this task.");
            }

            return cursor;
        }

        /// <summary>
        /// GetPriorTask: prior index, task, user and initiator of an active task, and the user a
        /// return goes to (0 initiator, 1 prior level user, otherwise the process owner).
        /// Falls back to the index 1 V1 task when the task has no prior.
        /// </summary>
        public async Task GetPriorTaskAsync(PegActionsContext ctx, string taskId, string taskName, string processName, string transId, string returnToIndex)
        {
            List<DataRow> rows = await QueryAsync(
                "select PriorIndex,PriorTaskName,PriorUserName,Initiator,processowner from AxActiveTasks where " +
                $"lower(ProcessName)={QL(processName)} and lower(TaskName) = {QL(taskName)} and TaskId = {Q(taskId)}");
            if (rows.Count > 0)
            {
                ctx.AxTaskPriorIndex = Str(rows[0], "PriorIndex");
                ctx.AxTaskPriorTask = Str(rows[0], "PriorTaskName");
                ctx.AxTaskPriorUserName = Str(rows[0], "PriorUserName");
                ctx.AxTaskInitiator = Str(rows[0], "Initiator");
                ctx.AxReturnToUserName = returnToIndex switch
                {
                    "0" => ctx.AxTaskInitiator,
                    "1" => ctx.AxTaskPriorUserName,
                    _ => Str(rows[0], "processowner"),
                };
            }

            if (ctx.AxTaskPriorIndex == string.Empty || ctx.AxTaskPriorTask == string.Empty)
            {
                rows = await QueryAsync(
                    $"select IndexNo,TaskName from AxProcessDef where lower(ProcessName)={QL(processName)} and lower(Transid)={QL(transId)} and IndexNo = 1");
                if (rows.Count > 0)
                {
                    ctx.AxTaskPriorIndex = Str(rows[0], "IndexNo");
                    ctx.AxTaskPriorTask = Str(rows[0], "TaskName");
                }
                else
                {
                    Log.Debug("GetPriorTask/ Prior Task not found for the task {TaskName}", taskName);
                }
            }
        }

        /// <summary>GetNextTaskForAxReturn: the active task of an id assigned to a user.</summary>
        public async Task<List<DataRow>> GetNextTaskForAxReturnAsync(string taskId, string toUser)
        {
            List<DataRow> rows = await QueryAsync($"select * from AxActiveTasks where lower(TaskId)={QL(taskId)} and lower(ToUser)={QL(toUser)}");
            if (rows.Count == 0)
            {
                Log.Debug("GetNextTaskForAxReturn/ Task not found for the TaskID {TaskId}", taskId);
            }

            return rows;
        }

        /// <summary>
        /// GetNextTaskForAxReturn_New (return to initiator): the make tasks of the initiator's
        /// index; sets the prior task fields from the first of them.
        /// </summary>
        public async Task<List<DataRow>> GetNextTaskForAxReturn_NewAsync(PegActionsContext ctx, string processName, string taskName,
            string indexNo, string transId, string keyValue)
        {
            string sql = await IsOracleAsync()
                ? "WITH FilteredTasks AS (  SELECT a.*  FROM AxActiveTasks a " +
                  $" WHERE lower(ProcessName) = {QL(processName)} AND lower(tasktype) = 'make' " +
                  $" AND lower(Transid) = {QL(transId)} AND lower(KeyValue) = {QL(keyValue)}" +
                  $" AND lower(initiator) = {QL(ctx.AxTaskInitiator)}" +
                  " AND EXISTS (  SELECT 1  FROM AxActiveTaskStatus b  WHERE a.taskid = b.taskid  AND lower(taskstatus) <> 'skipped'  )  ) " +
                  " SELECT *  FROM FilteredTasks  ORDER BY eventdatetime, IndexNo, SubIndexNo DESC "
                : $"select * from AxActiveTasks a where lower(ProcessName)={QL(processName)} and lower(tasktype) = 'make' and " +
                  $"lower(Transid)={QL(transId)} and lower(KeyValue)={QL(keyValue)} and lower(initiator)={QL(ctx.AxTaskInitiator)}" +
                  " and exists(select taskid from AxActiveTaskStatus b where a.taskid=b.taskid and lower(taskstatus) <> 'skipped' " +
                  " order by eventdatetime,IndexNo,SubIndexNo desc) ";
            List<DataRow> rows = await QueryAsync(sql);
            if (rows.Count == 0 && ctx.AsbRestCopy)
            {
                // TASBPegObj: no make task of this transid, so the initiator's make task of any transid.
                sql = await IsOracleAsync()
                    ? "WITH FilteredTasks AS ( SELECT a.*  FROM AxActiveTasks a " +
                      $" WHERE lower(ProcessName) = {QL(processName)} AND lower(tasktype) = 'make' " +
                      $" AND lower(KeyValue) = {QL(keyValue)} AND lower(initiator) = {QL(ctx.AxTaskInitiator)}" +
                      " AND EXISTS (  SELECT 1  FROM AxActiveTaskStatus b  WHERE a.taskid = b.taskid  AND lower(taskstatus) <> 'skipped'  )  ) " +
                      " SELECT *  FROM FilteredTasks  ORDER BY eventdatetime, IndexNo, SubIndexNo DESC "
                    : $"select * from AxActiveTasks a where lower(ProcessName)={QL(processName)} and lower(tasktype) = 'make' and " +
                      $"lower(KeyValue)={QL(keyValue)} and lower(initiator)={QL(ctx.AxTaskInitiator)}" +
                      " and exists(select taskid from AxActiveTaskStatus b where a.taskid=b.taskid and lower(taskstatus) <> 'skipped'  order by eventdatetime,IndexNo,SubIndexNo desc) ";
                rows = await QueryAsync(sql);
            }

            if (rows.Count == 0)
            {
                Log.Debug("GetNextTaskForAxReturn_New/ Task not found.");
                return rows;
            }

            string initIndexNo = Str(rows[0], "IndexNo");
            rows = await QueryAsync(
                $"select * from AxActiveTasks a where lower(ProcessName)={QL(processName)} and lower(tasktype) = 'make' and " +
                $"lower(KeyValue)={QL(keyValue)} and  IndexNo = {Num(initIndexNo)}" +
                " and exists(select taskid from AxActiveTaskStatus b where a.taskid=b.taskid and lower(taskstatus) <> 'skipped')  order by IndexNo,SubIndexNo asc ");
            if (rows.Count > 0)
            {
                ctx.AxTaskPriorIndex = Str(rows[0], "PriorIndex");
                ctx.AxTaskPriorTask = Str(rows[0], "PriorTaskName");
                ctx.AxTaskPriorUserName = Str(rows[0], "PriorUserName");
            }

            return rows;
        }

        /// <summary>
        /// GetAnyLevelTaskForAxReturn: the latest assigned task of a named level; sets the prior
        /// task fields and the user who acted on it as the return-to user.
        /// </summary>
        public async Task<List<DataRow>> GetAnyLevelTaskForAxReturnAsync(PegActionsContext ctx, string processName, string returnLevelTaskName, string keyValue)
        {
            string toUserCondition = await IsOracleAsync()
                ? " AND ((a.ToUser is not Null) or ((a.IndexNo = 1) and (a.ToUser is null))) "
                : " AND (((a.ToUser <> '') and (a.ToUser is not Null)) or ((a.IndexNo = 1) and ((a.ToUser = '') or (a.ToUser is null)))) ";
            List<DataRow> rows = await QueryAsync(
                " select a.*,e.username as taskacteduser from axactivetasks a " +
                " left join axactivetaskstatus e on e.taskid = a.taskid " +
                $" WHERE lower(a.ProcessName) = {QL(processName)} AND lower(a.TaskName) = {QL(returnLevelTaskName)}" +
                $" AND lower(a.KeyValue) = {QL(keyValue)}" + toUserCondition +
                " order by e.eventdatetime desc ");
            if (rows.Count > 0)
            {
                ctx.AxTaskPriorIndex = Str(rows[0], "priorindex");
                ctx.AxTaskPriorTask = Str(rows[0], "priortaskname");
                ctx.AxTaskPriorUserName = Str(rows[0], "priorusername");
                ctx.AxReturnToUserName = Str(rows[0], "taskacteduser");
            }
            else
            {
                Log.Debug("GetAnyLevelTaskForAxReturn/Return to user not found.");
            }

            return rows;
        }

        /// <summary>
        /// GetNextTaskForAxReturnToPriorIndex: the prior index task assigned to the return-to
        /// user, else the unassigned one; sets the prior task fields from it.
        /// </summary>
        public async Task<List<DataRow>> GetNextTaskForAxReturnToPriorIndexAsync(PegActionsContext ctx, string processName, string taskName,
            string indexNo, string transId, string keyValue)
        {
            bool oracle = await IsOracleAsync();
            string baseWhere = $"lower(ProcessName) = {QL(processName)} AND IndexNo = {Num(indexNo)} AND lower(TaskName) = {QL(taskName)}" +
                               $" AND lower(KeyValue) = {QL(keyValue)}";

            string Build(string userCondition) => oracle
                ? $" WITH FilteredTasks AS (  SELECT a.*  FROM AxActiveTasks a  WHERE {baseWhere} AND {userCondition}" +
                  " AND EXISTS (  SELECT 1   FROM AxActiveTaskStatus b   WHERE a.taskid = b.taskid   AND lower(taskstatus) <> 'skipped'  )  ) " +
                  " SELECT *  FROM FilteredTasks  ORDER BY eventdatetime, IndexNo, SubIndexNo DESC "
                : $"select * from AxActiveTasks a where {baseWhere} and {userCondition}" +
                  " and exists(select taskid from AxActiveTaskStatus b where a.taskid=b.taskid and lower(taskstatus) <> 'skipped' " +
                  " order by eventdatetime,IndexNo,SubIndexNo desc) ";

            List<DataRow> rows = await QueryAsync(Build($"lower(ToUser) = {QL(ctx.AxReturnToUserName)}"));
            if (rows.Count == 0)
            {
                // The Pascal Oracle text read "ToUser = ') OR (...", an unterminated literal that
                // made the return fail on Oracle. Oracle stores '' as NULL, so IS NULL is the
                // intended test there (ADR 0007).
                rows = await QueryAsync(Build(oracle ? "(ToUser IS NULL)" : "((ToUser='') or (ToUser is Null))"));
            }

            if (rows.Count > 0)
            {
                ctx.AxTaskPriorIndex = Str(rows[0], "PriorIndex");
                ctx.AxTaskPriorTask = Str(rows[0], "PriorTaskName");
                ctx.AxTaskPriorUserName = Str(rows[0], "PriorUserName");
            }

            return rows;
        }

        /// <summary>
        /// GetAxPriorTaskData: the acting user becomes the prior user; the initiator is the
        /// FromUser of the record's first task.
        /// </summary>
        public async Task GetAxPriorTaskDataAsync(PegActionsContext ctx, string taskId, string processName, string transId)
        {
            try
            {
                ctx.AxTaskPriorUserName = ctx.UserName;
                ctx.AxTaskInitiator = await GetFieldDataFromDBAsync("AxActiveTasks", "FromUser",
                    $" lower(processname) = {QL(processName)} and lower(keyvalue)={QL(ctx.GlobKeyValue)} and lower(transid)={QL(transId)}",
                    " priorindex,eventdatetime asc");
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "Error in GetAxPriorTaskData");
            }
        }

        // ---- Users -------------------------------------------------------------------

        /// <summary>GetReportingManager: axusers.reportingto of a user.</summary>
        public async Task<string> GetReportingManagerAsync(string userName)
        {
            List<DataRow> rows = await QueryAsync($"select reportingto from axusers where lower(username)={QL(userName)}");
            if (rows.Count == 0)
            {
                Log.Debug("GetReportingManager/ reportingto not found for the user {UserName}", userName);
            }

            return Str(rows, "reportingto");
        }

        /// <summary>GetSkipLevelRM: the reporting manager of the user's reporting manager.</summary>
        public async Task<string> GetSkipLevelRMAsync(string userName)
        {
            List<DataRow> rows = await QueryAsync(
                $"select reportingto from axusers where username = (select reportingto from axusers where  lower(username) = {QL(userName)})");
            if (rows.Count == 0)
            {
                Log.Debug("GetSkipLevelRM/ reportingto not found for the user {UserName}", userName);
            }

            return Str(rows, "reportingto");
        }

        // ---- Form lookups --------------------------------------------------------------

        /// <summary>getDisplayData: values of the visible first-frame fields of the loaded form.</summary>
        public string GetDisplayData(PegActionsContext ctx)
        {
            if (ctx.Form == null || ctx.Struct == null)
            {
                Log.Debug("getDisplayData/dbcall or storedata or sdef object is not assigned.");
                return string.Empty;
            }

            var values = new List<string>();
            foreach (PegFormField field in ctx.Struct.Fields)
            {
                if (field.FrameNo > 1)
                {
                    break;
                }

                if (field.Hidden)
                {
                    continue;
                }

                values.Add(ctx.Form.GetFieldValue(field.FieldName, 1));
            }

            return string.Join(",", values);
        }

        /// <summary>GetKeyField: the key field of the latest active task of a transid.</summary>
        public async Task<string> GetKeyFieldAsync(string transId)
        {
            List<DataRow> rows = await QueryAsync($"Select * from AxActiveTasks where lower(transid)={QL(transId)} order by EventDateTime desc");
            return Str(rows, "KeyField");
        }

        /// <summary>
        /// GetActorFilter: data-group filter pairs of an actor, with values of the loaded form
        /// (parser variable, then store data) and task params from the parser.
        /// </summary>
        public Task<string> GetActorFilterAsync(PegActionsContext ctx, string assignToActor)
        {
            IPegFormSession form = RequireForm(ctx, "GetActorFilter");
            return GetActorFilterCoreAsync(assignToActor, form.StoreTransType,
                fieldName =>
                {
                    string value = form.HasParser ? form.GetVarValue(fieldName) : string.Empty;
                    return value != string.Empty ? value : form.GetFieldValue(fieldName, 1);
                },
                name => form.HasParser ? form.GetVarValue(name) : string.Empty);
        }

        // ---- Record and task ids -------------------------------------------------------

        /// <summary>GetRecID(table, where): RecordId of the first matching row; '0' when none.</summary>
        private async Task<string> GetRecIDAsync(string tableName, string whereStr)
        {
            List<DataRow> rows = await QueryAsync("select RecordId from " + tableName + " where " + whereStr);
            return rows.Count > 0 ? Str(rows[0], "RecordId") : "0";
        }

        /// <summary>GetRecID(process, transid, keyvalue): RecordId of the make task status; '0' when none.</summary>
        public async Task<string> GetRecIDAsync(string processName, string transId, string keyValue)
        {
            string where = $" KeyValue = {Q(keyValue)} and lower(TaskType) = 'make' and lower(ProcessName) = {QL(processName)} and lower(Transid) = {QL(transId)}";
            string result = await GetRecIDAsync("AxActiveTaskStatus", where);
            return result == string.Empty ? "0" : result;
        }

        /// <summary>GetRecIDUsingTaskId: RecordId of the make task status of a task's record.</summary>
        public async Task<string> GetRecIDUsingTaskIdAsync(string taskId)
        {
            List<DataRow> rows = await QueryAsync(
                "select a.recordid  from axactivetaskstatus a ,axactivetasks a2 where a2.taskid = " + Q(taskId) +
                " and lower(a.tasktype) = 'make' and a.keyvalue = a2.keyvalue  and a.processname = a2.processname and a.transid = a2.transid");
            return rows.Count > 0 ? Str(rows[0], "recordid") : "0";
        }

        private async Task<string> ActedTaskIdSqlAsync(string processName, string taskName, string indexNo, string transId, string keyValue, string? toUser)
        {
            string userWhere = toUser == null ? string.Empty : $" AND lower(ToUser) = {QL(toUser)}";
            return await IsOracleAsync()
                ? " WITH FilteredTasks AS (  SELECT a.TaskId,a.eventdatetime, a.IndexNo, a.SubIndexNo  FROM AxActiveTasks a " +
                  $" WHERE lower(ProcessName) = {QL(processName)} AND IndexNo = {Num(indexNo)} AND lower(TaskName) = {QL(taskName)}" +
                  $" AND lower(Transid) = {QL(transId)} AND lower(KeyValue) = {QL(keyValue)}{userWhere}" +
                  " AND EXISTS (  SELECT 1  FROM AxActiveTaskStatus b  WHERE a.taskid = b.taskid  AND lower(taskstatus) <> 'skipped' )  ) " +
                  " SELECT TaskId  FROM FilteredTasks  ORDER BY eventdatetime, IndexNo, SubIndexNo DESC"
                : $"select TaskId from AxActiveTasks a where lower(ProcessName)={QL(processName)} and  IndexNo = {Num(indexNo)} and " +
                  $"lower(TaskName)={QL(taskName)} and lower(Transid)={QL(transId)} and lower(KeyValue)={QL(keyValue)}" +
                  userWhere.Replace(" AND ", " and ") +
                  " and exists(select taskid from AxActiveTaskStatus b where a.taskid=b.taskid and lower(taskstatus) <> 'skipped' " +
                  " order by eventdatetime,IndexNo,SubIndexNo desc) ";
        }

        /// <summary>GetCurrentTaskID: the acted (non-skipped) task at an index; '0' when none or on error.</summary>
        public async Task<string> GetCurrentTaskIDAsync(string processName, string taskName, string indexNo, string transId, string keyValue)
        {
            try
            {
                List<DataRow> rows = await QueryAsync(await ActedTaskIdSqlAsync(processName, taskName, indexNo, transId, keyValue, null));
                return rows.Count > 0 ? Str(rows[0], "TaskId") : "0";
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "GetCurrentTaskID");
                return "0";
            }
        }

        /// <summary>GetTaskID: like GetCurrentTaskID, restricted to the prior user's task.</summary>
        public async Task<string> GetTaskIDAsync(PegActionsContext ctx, string processName, string taskName, string indexNo, string transId, string keyValue)
        {
            List<DataRow> rows = await QueryAsync(await ActedTaskIdSqlAsync(processName, taskName, indexNo, transId, keyValue, ctx.AxTaskPriorUserName));
            return rows.Count > 0 ? Str(rows[0], "TaskId") : "0";
        }

        // ---- Task rows -------------------------------------------------------------------

        /// <summary>GetTaskDataset: the active task row (by default only when assigned to a user).</summary>
        public async Task<List<DataRow>?> GetTaskDatasetAsync(string taskId, bool addToUserCond = true)
        {
            try
            {
                string sql = $"Select * from AxActiveTasks where  TaskId = {QL(taskId)} ";
                if (addToUserCond)
                {
                    sql += "and ((ToUser is Not Null) or (ToUser <> '')) ";
                }

                return await QueryAsync(sql);
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "Error in GetTaskDataset");
                return null;
            }
        }

        /// <summary>GetTaskDetails: type, index, sub index, prior index and key field of a task (empty on error).</summary>
        public async Task<List<DataRow>> GetTaskDetailsAsync(string taskId)
        {
            try
            {
                return await QueryAsync($"select TaskType,IndexNo,SubIndexNo,PriorIndex,KeyField from AxActiveTasks where Taskid = {Q(taskId)}");
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "Error in GetTaskDetails");
                return new List<DataRow>();
            }
        }

        /// <summary>GetParentTaskXDSOfSubTask: the parent task rows of a sub task; null on error.</summary>
        public async Task<List<DataRow>?> GetParentTaskXDSOfSubTaskAsync(string processName, string taskName, string keyValue)
        {
            try
            {
                return await QueryAsync(
                    $"select * from AxActiveTasks where lower(ProcessName)={QL(processName)} and lower(Taskname)={QL(taskName)} and " +
                    $"lower(Keyvalue)={QL(keyValue)} order by IndexNo,SubIndexNo asc");
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "Error in GetParentTaskXDSOfSubTask");
                return null;
            }
        }
    }
}
