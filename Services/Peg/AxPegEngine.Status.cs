using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Threading.Tasks;
using Serilog;
using static AxPeg.Services.Peg.PegLegacy;

namespace AxPeg.Services.Peg
{
    // TAxPEG routines used when a PEG transaction is loaded: read-only state, the status
    // line and action flags sent to the client, and the task data JSON.
    public sealed partial class AxPegEngine
    {
        private const string StatusSeparator = "$##$";

        /// <summary>
        /// IsPegTaskInitiated: decides whether the loaded transaction is read-only because of PEG,
        /// and appends the PEG status to ctx.AxPegStatus. Sets and returns ctx.AxPegReadOnlyTrans.
        /// </summary>
        public async Task<bool> IsPegTaskInitiatedAsync(PegContext ctx)
        {
            bool getLastStatusOfPeg = false;
            bool keepAsEditableTrans = false;

            string keyField = await GetKeyFieldAsync(ctx);
            if (keyField == string.Empty)
            {
                Log.Debug("Invalid KeyField.");
                return false;
            }

            string curUserTaskName = string.Empty;
            string keyValue = FieldValue(ctx, keyField);
            string processName = await GetProcessNameAsync(ctx, ctx.TransType, keyField, keyValue);

            List<DataRow> tasks = await QueryAsync(
                "SELECT a.*, " +
                "ats.taskstatus, " +
                "ats.statustext, " +
                "ats.username AS actuser " +
                "FROM AxActiveTasks a " +
                "INNER JOIN axpdef_peg_processmaster p " +
                "ON LOWER(a.processname) = LOWER(p.caption) " +
                "LEFT JOIN ( " +
                "SELECT b.taskstatus, " +
                "b.statustext, " +
                "b.username, " +
                "ROW_NUMBER() OVER (ORDER BY b.eventdatetime desc) AS rn " +
                "FROM AxActiveTaskStatus b " +
                $"WHERE LOWER(b.processname) = {QL(processName)}" +
                $" AND LOWER(b.KeyValue) = {QL(keyValue)}" +
                " ) ats ON ats.rn = 1 " +
                $"WHERE LOWER(a.processname) = {QL(processName)}" +
                $" AND LOWER(a.KeyValue) = {QL(keyValue)}" +
                " AND a.IndexNo <> 1 " +
                "AND NOT EXISTS ( " +
                "SELECT taskid " +
                "FROM AxActiveTaskStatus b " +
                "WHERE a.taskid = b.taskid) " +
                "AND (LOWER(p.amendment) <> 't' " +
                "OR p.amendment IS NULL " +
                "OR p.amendment = '') " +
                "ORDER BY a.eventdatetime DESC");

            if (tasks.Count == 0)
            {
                // Was the current user the maker in this process?
                tasks = await QueryAsync(
                    "select taskid,taskname from axactivetaskstatus a " +
                    $" where LOWER(a.processname) = {QL(processName)}" +
                    $" AND LOWER(a.KeyValue) = {QL(keyValue)}" +
                    $" and LOWER(a.transid) = {QL(ctx.TransType)}" +
                    " and LOWER(a.tasktype) = 'make' " +
                    $" and {Q(ctx.UserName)} in (a.username) ");

                string lastStatusSql =
                    " SELECT a.*, s.taskstatus, s.statustext, s.username as actuser, s.eventdatetime FROM AxActiveTasks a " +
                    " INNER JOIN axpdef_peg_processmaster p ON LOWER(a.processname) = LOWER(p.caption) " +
                    " INNER JOIN AxActiveTaskStatus s ON a.taskid = s.taskid " +
                    $" WHERE LOWER(a.processname) = {QL(processName)}" +
                    $" AND LOWER(a.KeyValue) = {QL(keyValue)}" +
                    " AND LOWER(a.tasktype) <> 'make' " +
                    " and EXISTS (  SELECT taskid  FROM AxActiveTaskStatus b WHERE a.taskid = b.taskid  ) " +
                    " AND (lower(p.amendment) <> 't' or p.amendment is null or p.amendment = '') ";

                getLastStatusOfPeg = true;
                if (tasks.Count > 0)
                {
                    curUserTaskName = Str(tasks, "Taskname");
                    tasks = await QueryAsync(lastStatusSql + " ORDER BY s.eventdatetime desc ");
                }
                else
                {
                    tasks = await QueryAsync(lastStatusSql + " ORDER BY s.eventdatetime desc, a.EVENTDATETIME desc ");
                    curUserTaskName = Str(tasks, "Taskname");
                }
            }
            else
            {
                // An open make task assigned to the current user keeps the form editable
                // (a recalled or returned process being worked again).
                keepAsEditableTrans = tasks.Any(row =>
                    Str(row, "tasktype").ToLowerInvariant() == "make" &&
                    Str(row, "touser").ToLowerInvariant() == ctx.UserName);
            }

            bool isAmendTransReadonly = ctx.IsAmendmentEnabled && ctx.AxPegReadOnlyTrans;

            ctx.AxPegReadOnlyTrans = false;
            if (tasks.Count > 0)
            {
                processName = Str(tasks, "Processname");
                ctx.CurrentPEGInitiator = Str(tasks, "Initiator");
                if (!getLastStatusOfPeg && !keepAsEditableTrans)
                {
                    ctx.AxPegReadOnlyTrans = true;
                }

                // The amendment status (if any) comes first; '$#*#$' separates it from the PEG status.
                ctx.AxPegStatus = ctx.AxPegStatus + "$#*#$" + "false" + StatusSeparator +
                                  await GetProcessStatusNewAsync(ctx, curUserTaskName, ctx.TransType, keyValue, getLastStatusOfPeg, tasks);
            }

            if (ctx.PegLastApproved || (ctx.PEGRejectedOrReturned && ctx.CurrentPEGInitiator != ctx.UserName))
            {
                ctx.AxPegReadOnlyTrans = true;
            }

            if (ctx.AxPegReadOnlyTrans)
            {
                ctx.AxPegReadOnlyTrans = !ctx.IsPegEdit;
            }

            // With PEG and amendment on the same form, a withdrawn, rejected or returned process
            // lets its initiator edit the transaction so that the amendment can start.
            if (ctx.AxPegReadOnlyTrans && ctx.IsAmendmentEnabled &&
                ((ctx.PEGWithdrawn && ctx.CurrentPEGInitiator == ctx.UserName) ||
                 (ctx.PEGRejectedOrReturned && ctx.CurrentPEGInitiator == ctx.UserName)))
            {
                ctx.AxPegReadOnlyTrans = false;
            }

            // A user who recalled the process edits it while the make task is pending with them.
            if (!ctx.PegLastApproved && ctx.AxPegReadOnlyTrans && await IsPegRecalledByCurUserAsync(ctx, processName, keyValue))
            {
                ctx.AxPegReadOnlyTrans = !await IsRecentPEGTaskPendingWithCurUserAsync(ctx, processName, keyValue);
            }

            if (isAmendTransReadonly)
            {
                ctx.AxPegReadOnlyTrans = true;
            }

            return ctx.AxPegReadOnlyTrans;
        }

        /// <summary>
        /// GetProcessStatusNew: the '$##$'-separated PEG status for the client
        /// (status text, actions, data JSON, withdraw, confirmation, status, comments, recall, final approval).
        /// '' when there is no row or on error.
        /// </summary>
        public async Task<string> GetProcessStatusNewAsync(PegContext ctx, string curUserTaskName, string transId, string keyValue,
            bool getLastStatusOfPeg, IReadOnlyList<DataRow>? rows)
        {
            try
            {
                if (rows == null || rows.Count == 0)
                {
                    return string.Empty;
                }

                DataRow row = rows[0];
                string activeTaskType = string.Empty;
                string lastStatus = string.Empty;
                string approverComments = string.Empty;
                string pegDataJson = string.Empty;
                bool enablePegActions = false;
                string enablePEGWithdraw = "false";
                string enablePEGRecall = "false";

                string processName = Str(row, "Processname");
                if (!getLastStatusOfPeg)
                {
                    activeTaskType = Str(row, "tasktype").ToLowerInvariant();
                }

                if (row.Table.Columns.Contains("taskstatus") && row.Table.Columns.Contains("statustext"))
                {
                    lastStatus = Str(row, "taskstatus").ToLowerInvariant();
                    approverComments = Str(row, "statustext");
                    if (lastStatus is "returned" or "rejected")
                    {
                        ctx.PEGRejectedOrReturned = true;
                    }
                    else if (lastStatus == "withdrawn")
                    {
                        ctx.PEGWithdrawn = true;
                    }
                    else if (lastStatus == "recalled")
                    {
                        ctx.PEGRecalled = true;
                    }
                }

                if (getLastStatusOfPeg && lastStatus == "approved")
                {
                    ctx.PegLastApproved = true;
                }

                string toUsers = string.Empty;
                if (!getLastStatusOfPeg)
                {
                    (toUsers, pegDataJson) = await GetTaskPendingWithUsersAsync(ctx, processName, transId, keyValue, pegDataJson);

                    if (toUsers != string.Empty && UserExists(toUsers, ctx.UserName))
                    {
                        toUsers = DeleteAndAddValue(toUsers, ctx.UserName, "you");
                        enablePegActions = true;
                    }

                    enablePegActions = enablePegActions && transId.ToLowerInvariant() == Str(row, "transid").ToLowerInvariant();
                    enablePEGWithdraw = ctx.CurrentPEGInitiator == ctx.UserName ? "true" : "false";
                    enablePEGRecall = await IsPriorTaskUserAsync(ctx, processName, Str(row, "priortaskname"), keyValue, Str(row, "priorindex"), ctx.UserName)
                        ? "true"
                        : "false";

                    if (activeTaskType == "make")
                    {
                        enablePegActions = false;
                    }
                }
                else
                {
                    pegDataJson = await CreatePEGorAmendDataJSONAsync(ctx, rows, pegDataJson);
                }

                string enablePEGActions = enablePegActions ? "true" : "false";

                string Stamp() => ConvertTimestampToDateTime(Str(row, "EventDateTime"), ctx.ShortDateFormat, ctx.LongTimeFormat);
                string PriorUser() => Str(row, "priorusername") == ctx.UserName ? "you" : Str(row, "priorusername");
                bool rejectedOrRecalled = ctx.PEGRejectedOrReturned || ctx.PEGRecalled;

                string result;
                if (!getLastStatusOfPeg)
                {
                    if (activeTaskType == "make")
                    {
                        if (rejectedOrRecalled)
                        {
                            result = lastStatus == "returned"
                                ? Str(row, "taskname") + " done " + " on " + Stamp() +
                                  " has been " + lastStatus + " to " + await GetNickNameAsync(ctx, Str(row, "touser")) +
                                  " by " + await GetNickNameAsync(ctx, Str(row, "actuser"))
                                : Str(row, "taskname") + " done " + " on " + Stamp() +
                                  " has been " + lastStatus + " by " + await GetNickNameAsync(ctx, Str(row, "actuser"));
                        }
                        else
                        {
                            result = Str(row, "PriorTaskName") + " done by " + await GetNickNameAsync(ctx, PriorUser()) +
                                     " on " + Stamp() + " and " + Str(row, "TaskName") + " is pending";
                            result += toUsers.Trim() != string.Empty
                                ? " with " + await GetNickNameAsync(ctx, toUsers == ctx.UserName ? "you" : toUsers) + "."
                                : ".";
                        }
                    }
                    else if (rejectedOrRecalled)
                    {
                        result = Str(row, "PriorTaskName") + " done by " + await GetNickNameAsync(ctx, PriorUser()) +
                                 " on " + Stamp() + " is " + lastStatus + " by " + await GetNickNameAsync(ctx, Str(row, "actuser")) + ".";
                    }
                    else
                    {
                        result = Str(row, "PriorTaskName") + " done by " + await GetNickNameAsync(ctx, PriorUser()) +
                                 " on " + Stamp() + " is awaiting approval";
                        result += toUsers.Trim() != string.Empty
                            ? " with " + await GetNickNameAsync(ctx, toUsers) + "."
                            : ".";
                    }
                }
                else if (ctx.PegLastApproved || ctx.PEGRejectedOrReturned || ctx.PEGRecalled)
                {
                    result = Str(row, "priortaskname") + " done by " + await GetNickNameAsync(ctx, Str(row, "priorusername")) +
                             " on " + Stamp() + " is " + lastStatus + " by " + await GetNickNameAsync(ctx, Str(row, "actuser"));
                }
                else
                {
                    result = curUserTaskName + " done by " + await GetNickNameAsync(ctx, Str(row, "priorusername")) +
                             " on " + Stamp() + " is " + lastStatus + " by " + await GetNickNameAsync(ctx, Str(row, "actuser"));
                }

                if (pegDataJson.Trim() == string.Empty)
                {
                    pegDataJson = "{}";
                }

                string pegConfirmMsg = FillDynamicParams(ctx, string.Empty); // not implemented for PEG
                string pegStatus = string.Empty;
                return result +
                       StatusSeparator + enablePEGActions +
                       StatusSeparator + pegDataJson +
                       StatusSeparator + enablePEGWithdraw +
                       StatusSeparator + pegConfirmMsg +
                       StatusSeparator + pegStatus +
                       StatusSeparator + approverComments +
                       StatusSeparator + enablePEGRecall +
                       StatusSeparator + (ctx.PegLastApproved ? "true" : "false");
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "Error in GetProcessStatusNew");
                return string.Empty;
            }
        }

        /// <summary>
        /// GetTaskPendingWithUsers: the users the open task is pending with (comma separated) and the
        /// task data JSON built on <paramref name="pegDataJson"/>. Sets ctx.CurrentPEGInitiator.
        /// </summary>
        public async Task<(string ToUsers, string PegDataJson)> GetTaskPendingWithUsersAsync(PegContext ctx, string processName, string transId, string keyValue, string pegDataJson)
        {
            string toUsers = string.Empty;
            try
            {
                string sql = await IsOracleAsync(ctx)
                    ? "SELECT (  " +
                      " SELECT LISTAGG(a.ToUser, ',') WITHIN GROUP (ORDER BY a.ToUser) AS ToUsers " +
                      " FROM AxActiveTasks a " +
                      " LEFT JOIN AxActiveTaskStatus s " +
                      " ON a.Taskid = s.Taskid " +
                      " AND a.keyvalue = s.keyvalue " +
                      " AND a.processname = s.processname " +
                      $" WHERE a.keyvalue = {Q(keyValue)}" +
                      $" AND a.processname = {Q(processName)}" +
                      " AND s.Taskid IS NULL " +
                      " ) AS ToUsers, " +
                      " a.* " +
                      " FROM AxActiveTasks a " +
                      " WHERE a.TaskId NOT IN (SELECT TaskId FROM AxActiveTaskStatus WHERE TaskId IS NOT NULL) " +
                      $" AND a.keyvalue = {Q(keyValue)}" +
                      $" AND a.processname = {Q(processName)}" +
                      " AND ROWNUM = 1 "
                    : "SELECT ToUsers, a.* " +
                      "FROM ( " +
                      "  SELECT STRING_AGG(a.ToUser, ',') AS ToUsers " +
                      "  FROM AxActiveTasks a " +
                      "  LEFT JOIN AxActiveTaskStatus s " +
                      "    ON a.Taskid = s.Taskid " +
                      "       AND a.keyvalue = s.keyvalue " +
                      "       AND a.processname = s.processname " +
                      "  WHERE " +
                      $"    a.keyvalue = {Q(keyValue)}" +
                      $"    AND a.processname = {Q(processName)}" +
                      "    AND s.Taskid IS NULL " +
                      ") subquery " +
                      "CROSS JOIN ( " +
                      "  SELECT DISTINCT a.Taskid, a.* " +
                      "  FROM AxActiveTasks a " +
                      "  LEFT JOIN AxActiveTaskStatus s " +
                      "    ON a.Taskid = s.Taskid " +
                      "       AND a.transid = s.transid " +
                      "       AND a.keyvalue = s.keyvalue " +
                      "       AND a.processname = s.processname " +
                      "  WHERE " +
                      $"    a.keyvalue = {Q(keyValue)}" +
                      $"    AND a.processname = {Q(processName)}" +
                      "    AND s.Taskid IS NULL " +
                      "  LIMIT 1 " +
                      ") a";

                List<DataRow> rows = await QueryAsync(sql);
                if (rows.Count > 0)
                {
                    toUsers = Str(rows, "ToUsers");
                    ctx.CurrentPEGInitiator = Str(rows, "initiator");
                    pegDataJson = await CreatePEGorAmendDataJSONAsync(ctx, rows, pegDataJson);
                }
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "Error in GetTaskPendingWithUsers");
                ctx.NoteStartError(ex);
            }

            return (toUsers, pegDataJson);
        }

        /// <summary>CreatePEGorAmendDataJSON: task details, PEG configuration and the amendment data.</summary>
        public async Task<string> CreatePEGorAmendDataJSONAsync(PegContext ctx, IReadOnlyList<DataRow>? rows, string dataJson)
        {
            string transId = string.Empty, taskId = string.Empty, indexNo = string.Empty, taskName = string.Empty;
            string processName = string.Empty, keyField = string.Empty, keyValue = string.Empty, taskType = string.Empty;
            string displayTitle = string.Empty, approvalComments = string.Empty, rejectComments = string.Empty, returnComments = string.Empty;
            string approveReasons = string.Empty, defAppText = string.Empty, returnReasons = string.Empty, defRetText = string.Empty;
            string rejectReasons = string.Empty, defRegText = string.Empty;

            if (rows != null && rows.Count > 0)
            {
                DataRow row = rows[0];
                transId = Str(row, "transid");
                taskId = Str(row, "taskid");
                indexNo = Str(row, "indexno");
                taskName = Str(row, "taskname");
                processName = Str(row, "processname");
                keyField = Str(row, "keyfield");
                keyValue = Str(row, "keyvalue");
                taskType = Str(row, "tasktype");
                displayTitle = Str(row, "displaytitle");
                approvalComments = Str(row, "approvalcomments");
                rejectComments = Str(row, "rejectcomments");
                returnComments = Str(row, "returncomments");
                approveReasons = Str(row, "approvereasons");
                defAppText = Str(row, "defapptext");
                returnReasons = Str(row, "returnreasons");
                defRetText = Str(row, "defrettext");
                rejectReasons = Str(row, "rejectreasons");
                defRegText = Str(row, "defregtext");
            }

            string amendData = dataJson.Trim() != string.Empty ? PegJsonObject.NormalizeObject(dataJson) : "{}";

            var json = new PegJsonObject()
                .Add("transid", transId)
                .Add("taskid", taskId)
                .Add("levelno", indexNo)
                .Add("taskname", taskName)
                .Add("processname", processName)
                .Add("keyfield", keyField)
                .Add("keyvalue", keyValue)
                .Add("tasktype", taskType)
                .Add("displaytitle", displayTitle)
                .Add("approvalcomments", approvalComments)
                .Add("rejectcomments", rejectComments)
                .Add("returncomments", returnComments)
                .Add("approvereasons", approveReasons)
                .Add("defapptext", defAppText)
                .Add("returnreasons", returnReasons)
                .Add("defrettext", defRetText)
                .Add("rejectreasons", rejectReasons)
                .Add("defregtext", defRegText);

            await AddPEGConfigsAsync(ctx, processName, taskName, transId, json);
            json.AddRaw("amenddata", amendData);
            return json.ToString();
        }

        /// <summary>AddPEGConfigs: the task's button and message configuration from axprocessdefv2.</summary>
        public async Task AddPEGConfigsAsync(PegContext ctx, string processName, string taskName, string transId, PegJsonObject? dataJson)
        {
            if (dataJson == null)
            {
                Log.Debug("AddPEGConfigs/DataJson object is not assigned.");
                return;
            }

            List<DataRow> rows = await QueryAsync(
                "select returnable,action_buttons,taskbuttons,showbuttons,cmsg_appcheck," +
                "cmsg_return,cmsg_reject,approve_forwardto,return_to_priorindex from axprocessdefv2 where " +
                $"lower(ProcessName) = {QL(processName)} and lower(Taskname) = {QL(taskName)} and lower(Transid) = {QL(transId)}");
            if (rows.Count == 0)
            {
                return;
            }

            foreach (string column in new[] { "returnable", "action_buttons", "taskbuttons", "showbuttons", "cmsg_appcheck", "cmsg_return", "cmsg_reject", "approve_forwardto", "return_to_priorindex" })
            {
                dataJson.Add(column, Str(rows, column));
            }
        }

        /// <summary>
        /// HasPegActiveTasks: the current user has a returned or recalled make task open for this
        /// record, or the process was withdrawn.
        /// </summary>
        public async Task<bool> HasPegActiveTasksAsync(PegContext ctx)
        {
            try
            {
                string keyField = await GetKeyFieldAsync(ctx);
                if (keyField == string.Empty)
                {
                    Log.Debug("Invalid KeyField.");
                    return false;
                }

                string keyValue = FieldValue(ctx, keyField);
                string processName = await GetProcessNameAsync(ctx, ctx.TransType, keyField, keyValue);
                List<DataRow> rows = await QueryAsync(
                    " SELECT * FROM axactivetasks " +
                    $" WHERE lower(transid) = {QL(ctx.TransType)}" +
                    $" AND keyvalue = {Q(keyValue)} AND lower(processname) = {QL(processName)}" +
                    " AND lower(tasktype) = 'make' " +
                    $" AND {Q(ctx.UserName)} in (touser) " +
                    " AND NOT EXISTS ( " + " SELECT 1 " + " FROM axactivetaskstatus a " +
                    " WHERE a.taskid = axactivetasks.taskid " + ")");
                if (rows.Count > 0)
                {
                    return true;
                }

                rows = await QueryAsync(
                    "SELECT a.taskid,a.processname,a.keyvalue,s.taskstatus,s.eventdatetime " +
                    " FROM axactivetasks a JOIN axactivetaskstatus s " +
                    " ON a.taskid = s.taskid AND a.processname = s.processname " +
                    " AND a.keyvalue = s.keyvalue " +
                    " AND lower(s.taskstatus) = 'withdrawn' WHERE " +
                    $" lower(a.processname) = {QL(processName)}" +
                    $" AND a.keyvalue = {Q(keyValue)}" +
                    " ORDER BY s.eventdatetime DESC ");
                return rows.Count > 0;
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "Error in HasPegActiveTasks");
                ctx.NoteStartError(ex);
                return false;
            }
        }
    }
}
