using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Threading.Tasks;
using Serilog;
using static AxPeg.Services.Peg.PegLegacy;

namespace AxPeg.Services.Peg
{
    // Lookup routines of TAxPEG. Each method is named after its Pascal routine.
    public sealed partial class AxPegEngine
    {
        /// <summary>FillDynamicParams: replaces :name tokens with parser, field or expression values.</summary>
        public string FillDynamicParams(PegContext ctx, string inputStr) =>
            PegLegacy.FillDynamicParams(inputStr, name =>
            {
                string value = ctx.GetParserVarValue?.Invoke(name) ?? string.Empty;
                if (value == string.Empty)
                {
                    value = FieldValue(ctx, name);
                }

                if (value == string.Empty)
                {
                    value = EvalExpr(ctx, name);
                }

                return value;
            });

        /// <summary>GetReportingManager.</summary>
        public async Task<string> GetReportingManagerAsync(PegContext ctx, string userName)
        {
            List<DataRow> rows = await QueryAsync($"select reportingto from axusers where lower(username)={QL(userName)}");
            if (rows.Count > 0)
            {
                return Str(rows[0], "reportingto");
            }

            Log.Debug("GetReportingManager/ reportingto not found for the user {UserName}", userName);
            return string.Empty;
        }

        /// <summary>GetSkipLevelRM: the reporting manager of the reporting manager.</summary>
        public async Task<string> GetSkipLevelRMAsync(PegContext ctx, string userName)
        {
            List<DataRow> rows = await QueryAsync(
                "select reportingto from axusers where username = " +
                $"(select reportingto from axusers where  lower(username) = {QL(userName)})");
            if (rows.Count > 0)
            {
                return Str(rows[0], "reportingto");
            }

            Log.Debug("GetSkipLevelRM/ reportingto not found for the user {UserName}", userName);
            return string.Empty;
        }

        /// <summary>getDisplayData: visible first-frame field values, comma separated.</summary>
        public string GetDisplayData(PegContext ctx)
        {
            var values = new List<string>();
            foreach (PegFormField field in ctx.Fields)
            {
                if (field.FrameNo > 1)
                {
                    break;
                }

                if (field.Hidden)
                {
                    continue;
                }

                values.Add(FieldValue(ctx, field.FieldName));
            }

            return string.Join(",", values);
        }

        /// <summary>GetActorFilter: 'transid.field=value' pairs for an actor's data-group filter, '~' separated.</summary>
        public Task<string> GetActorFilterAsync(PegContext ctx, string assignToActor) =>
            GetActorFilterCoreAsync(assignToActor, ctx.TransType,
                fieldName => FieldValue(ctx, fieldName),
                name => EvalExpr(ctx, name));

        /// <summary>GetInitiator: initiator of the latest first make task, else the current user.</summary>
        public async Task<string> GetInitiatorAsync(PegContext ctx, string processName, string taskName, string transId, string keyValue)
        {
            try
            {
                List<DataRow> rows = await QueryAsync(
                    "select Initiator from AxActiveTasks where " +
                    $"lower(ProcessName)={QL(processName)} and " +
                    $"lower(Transid)={QL(transId)} and " +
                    $"lower(Keyvalue)={QL(keyValue)} and " +
                    "lower(Tasktype)='make'" +
                    " order by IndexNo asc,eventdatetime desc");
                return rows.Count > 0 ? Str(rows[0], "Initiator") : ctx.UserName;
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "Error in GetInitiator");
                return string.Empty;
            }
        }

        /// <summary>GetParentTaskUser: first user who acted on the task.</summary>
        public async Task<string> GetParentTaskUserAsync(PegContext ctx, string taskId)
        {
            try
            {
                List<DataRow> rows = await QueryAsync($"select username from axactivetaskstatus where taskid ={Q(taskId)} order by eventdatetime asc");
                return rows.Count > 0 ? Str(rows[0], "username") : string.Empty;
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "Error in GetParentTaskUser");
                return string.Empty;
            }
        }

        /// <summary>GetRecID: record id of the make task; '0' when not found.</summary>
        public async Task<string> GetRecIDAsync(PegContext ctx, string processName, string transId, string keyValue)
        {
            string where = $" KeyValue = {Q(keyValue)} and lower(TaskType) = 'make' and " +
                           $"lower(ProcessName) = {Q(processName).ToLowerInvariant()} and " +
                           $"lower(Transid) = {Q(transId).ToLowerInvariant()}";
            List<DataRow> rows = await QueryAsync("select RecordId from AxActiveTaskStatus where " + where);
            return rows.Count > 0 ? Str(rows[0], "RecordId") : "0";
        }

        /// <summary>GetSameIndexTaskNames (V1 definitions).</summary>
        public async Task<string> GetSameIndexTaskNamesAsync(PegContext ctx, string curProcessName, string curTaskName, string curIndex)
        {
            try
            {
                List<DataRow> rows = await QueryAsync(
                    "select * from AxProcessDef where " +
                    $"lower(ProcessName)={QL(curProcessName)} and lower(active)='t' and " +
                    $"lower(Taskname)<>{QL(curTaskName)} and IndexNo = {Num(curIndex)}");
                return string.Join(",", rows.Select(row => Q(Str(row, "TaskName"))));
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "Error in GetSameIndexTaskNames");
                return string.Empty;
            }
        }

        /// <summary>IsSameIndexTaskExistsAndActive.</summary>
        public async Task<bool> IsSameIndexTaskExistsAndActiveAsync(PegContext ctx, string curProcessName, string taskName, string curIndex)
        {
            try
            {
                string taskNames = await GetSameIndexTaskNamesAsync(ctx, curProcessName, taskName, curIndex);
                if (taskNames == string.Empty)
                {
                    return false;
                }

                List<DataRow> rows = await QueryAsync(
                    "select TaskId from AxActiveTasks a where " +
                    $"lower(ProcessName) = {QL(curProcessName)} and " +
                    $"lower(TaskName) in ({taskNames.ToLowerInvariant()}) and " +
                    $"lower(Keyvalue) = {QL(ctx.PEGGlobalKeyValue)} and " +
                    " not exists(select taskid from AxActiveTaskStatus b where a.taskid=b.taskid )");
                return rows.Count > 0;
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "Error in IsSameIndexTaskExistsAndActive");
                return false;
            }
        }

        /// <summary>MakeTypeRecordExistsInAxActiveTasks.</summary>
        public async Task<bool> MakeTypeRecordExistsInAxActiveTasksAsync(PegContext ctx, string processName, string taskName, string indexNo, string keyValue)
        {
            try
            {
                List<DataRow> rows = await QueryAsync(
                    "select * from AxActiveTasks where " +
                    $"lower(ProcessName)={QL(processName)} and " +
                    $"lower(Taskname)<>{QL(taskName)} and " +
                    $"lower(Keyvalue)<>{QL(keyValue)} and " +
                    $"indexno={Num(indexNo)}");
                return rows.Count > 0;
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "MakeTypeRecordExistsInAxActiveTasks/Error");
                return false;
            }
        }

        /// <summary>GetTaskId: the open (not yet acted) task matching the definition.</summary>
        public async Task<string> GetTaskIdAsync(PegContext ctx, string transId, string processName, string taskName, string taskType, string keyValue, string indexNo)
        {
            string sql = await IsOracleAsync(ctx)
                ? " WITH FilteredTasks AS ( " +
                  " SELECT a.TaskId, a.eventdatetime, a.IndexNo, a.SubIndexNo " +
                  " FROM AxActiveTasks a " +
                  $" WHERE lower(ProcessName) = {QL(processName)}" +
                  $" AND lower(Taskname) = {QL(taskName)}" +
                  $" AND lower(TaskType) = {QL(taskType)}" +
                  $" AND lower(KeyValue) = {QL(keyValue)}" +
                  $" AND lower(Transid) = {QL(transId)}" +
                  $" AND IndexNo = {Num(indexNo)}" +
                  " AND NOT EXISTS ( SELECT 1 FROM AxActiveTaskStatus b WHERE a.taskid = b.taskid ) ) " +
                  " SELECT TaskId FROM FilteredTasks ORDER BY eventdatetime, IndexNo, SubIndexNo DESC"
                : "Select TaskId from AxActiveTasks a where " +
                  $"lower(ProcessName)={QL(processName)} and " +
                  $"lower(Taskname)={QL(taskName)} and " +
                  $"lower(TaskType)={QL(taskType)} and " +
                  $"lower(KeyValue)={QL(keyValue)} and " +
                  $"lower(Transid)={QL(transId)} and " +
                  $"IndexNo={Num(indexNo)}" +
                  " and not exists(select taskid from AxActiveTaskStatus b where a.taskid=b.taskid " +
                  " order by eventdatetime,IndexNo,SubIndexNo desc)";
            List<DataRow> rows = await QueryAsync(sql);
            return rows.Count > 0 ? Str(rows[0], "TaskId") : string.Empty;
        }

        /// <summary>GetKeyField: the key field defined for the current transid.</summary>
        public async Task<string> GetKeyFieldAsync(PegContext ctx)
        {
            string tableName = ctx.IsPEGV2 ? "AxProcessDefv2" : "AxProcessDef";
            string sql = await IsOracleAsync(ctx)
                ? $"Select KeyField from {tableName} where lower(transid)={QL(ctx.TransType)} and keyfield is not null and lower(active) = 't'"
                : $"Select KeyField from {tableName} where lower(transid)={QL(ctx.TransType)} and keyfield is not null and keyfield <> '' and lower(active) = 't'";
            List<DataRow> rows = await QueryAsync(sql);
            return rows.Count > 0 ? Str(rows[0], "KeyField") : string.Empty;
        }

        /// <summary>GetProcessName: the non-amendment process the record belongs to.</summary>
        public async Task<string> GetProcessNameAsync(PegContext ctx, string transId, string keyField, string keyValue)
        {
            try
            {
                List<DataRow> rows = await QueryAsync(
                    " SELECT DISTINCT a.processname FROM axactivetasks a " +
                    " JOIN axpdef_peg_processmaster p ON a.processname = p.caption WHERE " +
                    $" lower(a.transid) = {QL(ctx.TransType)}" +
                    $" AND lower(a.keyfield) = {QL(keyField)}" +
                    $" AND a.keyvalue = {Q(keyValue)}" +
                    " AND lower(p.amendment) <> 't' ");
                return rows.Count > 0 ? Str(rows[0], "Processname") : string.Empty;
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "Error in GetProcessName");
                return string.Empty;
            }
        }

        /// <summary>IsPegRecalledByCurUser: latest action on the record is a recall by the current user.</summary>
        public async Task<bool> IsPegRecalledByCurUserAsync(PegContext ctx, string processName, string keyValue)
        {
            try
            {
                List<DataRow> rows = await QueryAsync(
                    "select taskstatus,username from axactivetaskstatus where " +
                    $" lower(processname) = {QL(processName)} and lower(keyvalue) = {QL(keyValue)}" +
                    " order by eventdatetime desc ");
                return rows.Count > 0
                       && Str(rows[0], "taskstatus").ToLowerInvariant() == "recalled"
                       && Str(rows[0], "username") == ctx.UserName;
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "Error in IsPegRecalledByCurUser");
                return false;
            }
        }

        /// <summary>IsRecentPEGTaskPendingWithCurUser: an open make task is assigned to the current user.</summary>
        public async Task<bool> IsRecentPEGTaskPendingWithCurUserAsync(PegContext ctx, string processName, string keyValue)
        {
            try
            {
                List<DataRow> rows = await QueryAsync(
                    " SELECT a.* FROM AxActiveTasks a INNER JOIN axpdef_peg_processmaster p " +
                    " ON LOWER(a.processname) = LOWER(p.caption) " +
                    $" WHERE LOWER(a.processname) = {QL(processName)}" +
                    $" AND LOWER(a.transid) = {QL(ctx.TransType)}" +
                    $" AND LOWER(a.KeyValue) = {QL(keyValue)}" +
                    $" AND LOWER(a.ToUser) = {QL(ctx.UserName)}" +
                    " AND LOWER(a.tasktype) = 'make' " +
                    " AND NOT EXISTS ( SELECT taskid FROM AxActiveTaskStatus b WHERE a.taskid = b.taskid ) " +
                    " AND (lower(p.amendment) <> 't' or p.amendment is null or p.amendment = '') " +
                    " ORDER BY a.eventdatetime DESC");
                return rows.Count > 0;
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "Error in IsRecentPEGTaskPendingWithCurUser");
                return false;
            }
        }

        /// <summary>GetInitTaskName: the index 1 task of the process for the current transid.</summary>
        public async Task<string> GetInitTaskNameAsync(PegContext ctx, string transId, string processName)
        {
            try
            {
                List<DataRow> rows = await QueryAsync(
                    $"Select Taskname from axprocessdefv2 where lower(transid)={QL(ctx.TransType)} and lower(processname) ={QL(processName)} and indexno = 1");
                return rows.Count > 0 ? Str(rows[0], "Taskname") : string.Empty;
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "Error in GetInitTaskName");
                return string.Empty;
            }
        }

        /// <summary>IsPriorTaskUser.</summary>
        public async Task<bool> IsPriorTaskUserAsync(PegContext ctx, string processName, string priorTaskName, string keyValue, string priorIndex, string userName)
        {
            try
            {
                List<DataRow> rows = await QueryAsync(
                    "select username from axactivetaskstatus where " +
                    $" lower(processname) = {QL(processName)}" +
                    $" and lower(taskname) = {QL(priorTaskName)}" +
                    $" and lower(keyvalue) = {QL(keyValue)}" +
                    $" and lower(username) = {QL(userName)}" +
                    $" and indexno = {Num(priorIndex)}" +
                    " and taskstatus not in ('recalled','withdrawn') " +
                    " and indexno <> 1 " +
                    $" and lower(transid) = {QL(ctx.TransType)}" +
                    " order by eventdatetime desc ");
                return rows.Count > 0;
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "Error in IsPriorTaskUser");
                return false;
            }
        }

        /// <summary>GetNickName: nicknames (or usernames) for a comma-separated user list.</summary>
        public async Task<string> GetNickNameAsync(PegContext ctx, string userName)
        {
            if (userName == string.Empty || userName.ToLowerInvariant() == "you")
            {
                return userName;
            }

            string inClause = ToInClause(userName);
            string dbType = await DbTypeAsync(ctx);
            string sql = dbType switch
            {
                "oracle" => "SELECT LISTAGG(COALESCE(NULLIF(nickname, ''), username), ',') WITHIN GROUP (ORDER BY username) AS nicknames " +
                            $"FROM axusers WHERE username IN ({inClause})",
                "postgre" => "SELECT string_agg(COALESCE(NULLIF(nickname, ''), username), ',') AS nicknames " +
                             $"FROM axusers WHERE username IN ({inClause})",
                _ => throw new NotSupportedException($"GetNickName has no SQL for database type '{dbType}'."),
            };

            List<DataRow> rows = await QueryAsync(sql);
            string result = rows.Count > 0 ? Str(rows[0], "nicknames") : userName;
            return result.Trim() == string.Empty ? userName : result;
        }

        /// <summary>GetProcessTable: the process status table named in the process master.</summary>
        public async Task<string> GetProcessTableAsync(PegContext ctx, string processName)
        {
            try
            {
                List<DataRow> rows = await QueryAsync($"Select ProcessTable from axpdef_peg_processmaster where lower(caption) = {QL(processName)}");
                return rows.Count > 0 ? Str(rows[0], "ProcessTable") : string.Empty;
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "Error in GetProcessTable");
                return string.Empty;
            }
        }

        /// <summary>GetDisplayTextDetails: "displayicon$#$displaytitle" of a task.</summary>
        public async Task<string> GetDisplayTextDetailsAsync(PegContext ctx, string taskId)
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

        /// <summary>IsPEGV2Process: the IsPEGV2 flag of the process master.</summary>
        public async Task<bool> IsPEGV2ProcessAsync(PegContext ctx, string processName)
        {
            try
            {
                List<DataRow> rows = await QueryAsync($"Select IsPEGV2 from axpdef_peg_processmaster where lower(caption) = {QL(processName)}");
                return rows.Count > 0 && Str(rows[0], "IsPEGV2").ToLowerInvariant() == "t";
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "Error in IsPEGV2Process");
                return false;
            }
        }

        /// <summary>GetParentTaskXDSOfSubTask: AxActiveTasks rows of the parent task; null on error.</summary>
        public async Task<List<DataRow>?> GetParentTaskXDSOfSubTaskAsync(PegContext ctx, string processName, string taskName, string keyValue)
        {
            try
            {
                return await QueryAsync(
                    "select * from AxActiveTasks where " +
                    $"lower(ProcessName)={QL(processName)} and lower(Taskname)={QL(taskName)} and lower(Keyvalue)={QL(keyValue)}" +
                    " order by IndexNo,SubIndexNo asc");
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "Error in GetParentTaskXDSOfSubTask");
                return null;
            }
        }

        /// <summary>HasSubTasks: true and the quoted, lower-cased sub task names when the parent has sub tasks.</summary>
        public async Task<(bool HasSubTasks, string SubTaskNames)> HasSubTasksAsync(PegContext ctx, string processName, string parentTaskName, string keyValue)
        {
            if (parentTaskName.Trim() == string.Empty)
            {
                return (false, string.Empty);
            }

            try
            {
                List<DataRow> rows = await QueryAsync(
                    "select Taskname from axprocessdefv2 where " +
                    $"lower(ProcessName)={QL(processName)} and lower(ParentTaskname)={QL(parentTaskName)} and lower(active)='t' " +
                    " order by IndexNo,SubIndexNo asc");
                if (rows.Count == 0)
                {
                    return (false, string.Empty);
                }

                return (true, string.Join(",", rows.Select(row => Q(Str(row, "taskname").ToLowerInvariant()))));
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "Error in HasSubTasks");
                return (false, string.Empty);
            }
        }

        /// <summary>HaveSubTasksCompleted: the task has at least one status record.</summary>
        public async Task<bool> HaveSubTasksCompletedAsync(PegContext ctx, string processName, string taskName, string keyValue)
        {
            try
            {
                List<DataRow> rows = await QueryAsync(
                    "Select TaskId from AxActiveTaskStatus a where " +
                    $"lower(ProcessName)={QL(processName)} and lower(Taskname) = {QL(taskName)} and lower(KeyValue)={QL(keyValue)}");
                return rows.Count > 0;
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "Error in HaveSubTasksCompleted");
                return false;
            }
        }

        /// <summary>HasActiveSubTasks: any of the sub tasks is still open.</summary>
        public async Task<bool> HasActiveSubTasksAsync(PegContext ctx, string processName, string parentTaskName, string keyValue, string subTaskNames)
        {
            try
            {
                List<DataRow> rows = await QueryAsync(
                    "Select TaskId from AxActiveTasks a where " +
                    $"lower(ProcessName)={QL(processName)} and lower(Taskname) in ({subTaskNames}) and lower(KeyValue)={QL(keyValue)} and " +
                    " not exists(select taskid from AxActiveTaskStatus b where a.taskid=b.taskid )");
                return rows.Count > 0;
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "Error in HasActiveSubTasks");
                return false;
            }
        }

        /// <summary>GetTaskParams. paramsFrom 0 = AxActiveTaskParams (latest), 1 = axprocessdefv2.</summary>
        public async Task<string> GetTaskParamsAsync(PegContext ctx, string processName, string taskName, string keyValue, string transId, int paramsFrom)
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
        /// GetTaskParamsValues: resolves 'transid.<type>field' params of the current transid
        /// to 'name=value'; params of other transids are kept; params without '.' are dropped.
        /// </summary>
        public string GetTaskParamsValues(PegContext ctx, string taskParams)
        {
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
                    if (ctx.TransType.ToLowerInvariant() == transId.ToLowerInvariant())
                    {
                        fieldValue = FieldValue(ctx, fieldName);
                        values.Add(paramName + "=" + fieldValue);
                    }
                    else
                    {
                        values.Add(taskParam);
                    }

                    RegisterToParser(ctx, paramName, "c", fieldValue);
                }
            }

            return string.Join(",", values);
        }

        /// <summary>RegisterAxActiveParams: registers the latest task params (with and without the datatype character).</summary>
        public async Task RegisterAxActiveParamsAsync(PegContext ctx, string processName, string taskName, string keyValue, string transId)
        {
            try
            {
                string taskParams = await GetTaskParamsAsync(ctx, processName, taskName, keyValue, transId, 0);
                foreach (string taskParam in SplitStrict(taskParams))
                {
                    string paramName = GetNthString(taskParam, 1, "=");
                    string paramValue = GetNthString(taskParam, 2, "=");
                    if (paramName != string.Empty)
                    {
                        RegisterToParser(ctx, paramName, "c", paramValue);
                        RegisterToParser(ctx, DeleteCharAtIndex(paramName, paramName.IndexOf('.') + 2), "c", paramValue);
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "Error in RegisterAxActiveParams");
            }
        }

        /// <summary>GetTransInitDateTime: eventdatetime of the first make task; '' when absent.</summary>
        public async Task<string> GetTransInitDateTimeAsync(PegContext ctx, string processName, string keyValue)
        {
            try
            {
                List<DataRow> rows = await QueryAsync(
                    "Select eventdatetime from AxActiveTasks a where " +
                    $"lower(ProcessName)={QL(processName)} and lower(TaskType)='make' and lower(KeyValue)={QL(keyValue)} and " +
                    " IndexNo = 1  order by eventdatetime,IndexNo asc");
                return rows.Count > 0 ? Str(rows[0], "eventdatetime") : string.Empty;
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "Error in GetTransInitDateTime");
                return string.Empty;
            }
        }

        /// <summary>GetSameGroupedIndexTaskNames: quoted names of other tasks in the same group-with-prior block.</summary>
        public Task<string> GetSameGroupedIndexTaskNamesAsync(PegContext ctx, string curProcessName, string curTaskName, string transId, string groupWithPriorIndex) =>
            GetSameGroupedIndexTaskNamesCoreAsync(ctx.PEGGlobalKeyValue, curProcessName, curTaskName, transId, groupWithPriorIndex);

        /// <summary>GetMaxIndexNo: latest index reached inside a group-with-prior block.</summary>
        public Task<string> GetMaxIndexNoAsync(PegContext ctx, string processName, string groupedIndexNo) =>
            GetMaxIndexNoCoreAsync(ctx.PEGGlobalKeyValue, processName, groupedIndexNo);

        /// <summary>GetGroupWithPriorIndexNo: group index of the latest record of the task.</summary>
        public Task<string> GetGroupWithPriorIndexNoAsync(PegContext ctx, string processName, string taskName, string transId) =>
            GetGroupWithPriorIndexNoCoreAsync(ctx.PEGGlobalKeyValue, processName, taskName, transId);

        /// <summary>IsSameGroupedIndexTaskExistsAndActive: another task of the same group is still open.</summary>
        public Task<(bool Active, string GroupWithPriorIndex)> IsSameGroupedIndexTaskExistsAndActiveAsync(PegContext ctx, string curProcessName, string taskName, string transId) =>
            IsSameGroupedIndexTaskExistsAndActiveCoreAsync(ctx.PEGGlobalKeyValue, curProcessName, taskName, transId);

        /// <summary>IsPegActiveTaskExists: an open task exists for the current record.</summary>
        public async Task<bool> IsPegActiveTaskExistsAsync(PegContext ctx, string keyField = "")
        {
            try
            {
                if (keyField == string.Empty)
                {
                    keyField = await GetKeyFieldAsync(ctx);
                }

                if (keyField == string.Empty)
                {
                    Log.Debug("IsPegActiveTaskExists: Invalid KeyField.");
                    return false;
                }

                string keyValue = FieldValue(ctx, keyField);
                List<DataRow> rows = await QueryAsync(
                    "SELECT a.taskid, a.taskname, a.processname, a.transid, a.keyfield, a.keyvalue " +
                    "FROM AxActiveTasks a " +
                    "LEFT JOIN AxActiveTaskStatus s ON a.taskid = s.taskid AND a.transid = s.transid " +
                    "AND a.keyfield = s.keyfield AND a.keyvalue = s.keyvalue " +
                    $"WHERE a.transid = {Q(ctx.TransType)} AND a.keyvalue = {Q(keyValue)} AND s.taskstatus IS NULL");
                return rows.Count > 0;
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "Error in IsPegActiveTaskExists");
                return false;
            }
        }

        /// <summary>TStringList with StrictDelimiter := True and Delimiter := ','.</summary>
        private static IEnumerable<string> SplitStrict(string text) =>
            string.IsNullOrEmpty(text) ? Enumerable.Empty<string>() : text.Split(',');
    }
}
