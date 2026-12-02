using System;
using System.Collections.Generic;
using System.Data;
using System.Threading.Tasks;
using Serilog;
using static AxPeg.Services.Peg.PegLegacy;

namespace AxPeg.Services.Peg
{
    /// <summary>
    /// TAxAmend.SaveAmend (uAxAmend.pas). That unit was not part of the provided legacy
    /// sources; the default implementation refuses to run so that an amendment is never
    /// started without its AxAmend record.
    /// </summary>
    public interface IPegAmendmentStore
    {
        Task SaveAmendAsync(PegContext context);
    }

    public sealed class PendingPegAmendmentStore : IPegAmendmentStore
    {
        public Task SaveAmendAsync(PegContext context) =>
            throw new NotSupportedException("SaveAmend is not available: uAxAmend.pas (TAxAmend) has not been migrated.");
    }

    // TAxPEG amendment routines.
    public sealed partial class AxPegEngine
    {
        /// <summary>GetNextProcessAmendmentTask: evaluates the amendment process of the transaction.</summary>
        public async Task GetNextProcessAmendmentTaskAsync(PegContext ctx)
        {
            try
            {
                // One transaction has at most one amendment process.
                List<DataRow>? rows = await GetAxProcessDefAsync(ctx, ctx.TransType);
                if (rows == null)
                {
                    throw new InvalidOperationException("GetAxProcessDef returned no dataset.");
                }

                if (rows.Count > 0)
                {
                    await EVALProcessSetAsync(ctx, rows, 0);
                }
                else
                {
                    Log.Debug("GetNextProcessAmendmentTask/Process not found for this transaction.");
                }
            }
            catch (Exception ex)
            {
                Log.Error(ex, "\\uAxPEG\\GetNextProcessAmendmentTask");
            }
        }

        /// <summary>SaveAmend: stores the amendment and starts its approval process. Errors are re-raised.</summary>
        public async Task SaveAmendAsync(PegContext ctx)
        {
            try
            {
                ctx.IsAmendment = true;
                ctx.PEGAttachedForActions = ctx.IsPegAttached;
                await _amendments.SaveAmendAsync(ctx);
                await GetNextProcessAmendmentTaskAsync(ctx);
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "Storedata/SaveAmend/ Error");
                throw new InvalidOperationException(ex.Message, ex);
            }
            finally
            {
                ctx.IsAmendment = false;
                ctx.PEGAttachedForActions = false;
            }
        }

        /// <summary>GetProcessStatusForAmend: "TaskName##TaskStatus##StatusReason##StatusText" of the latest action.</summary>
        public async Task<string> GetProcessStatusForAmendAsync(PegContext ctx, string transId, string keyValue)
        {
            try
            {
                List<DataRow> rows = await QueryAsync(
                    "Select TaskName,TaskStatus,StatusReason,StatusText from AxActiveTaskStatus " +
                    $"where Transid = {Q(transId)} and KeyValue = {Q(keyValue)}  order by eventdatetime desc");
                return rows.Count > 0
                    ? Str(rows, "TaskName") + "##" + Str(rows, "TaskStatus") + "##" + Str(rows, "StatusReason") + "##" + Str(rows, "StatusText")
                    : string.Empty;
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "Error in GetProcessStatusForAmend");
                return string.Empty;
            }
        }

        /// <summary>GetAmendmentConfirmation: the confirmation message configured for the amendment process.</summary>
        public async Task<string> GetAmendmentConfirmationAsync(PegContext ctx, string processName)
        {
            try
            {
                List<DataRow> rows = await QueryAsync(
                    "select amendconfirmmsg from axpdef_peg_processmaster app " +
                    $" where lower(caption) = {QL(processName)}" +
                    " and lower(amendment) = 't' and lower(amendconfirm) = 't' ");
                return Str(rows, "amendconfirmmsg");
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "Error in GetAmendmentConfirmation");
                return string.Empty;
            }
        }

        /// <summary>
        /// FetchAmendForLoadData: sets ctx.AxPegReadOnlyTrans and ctx.AxPegStatus for a transaction
        /// with an amendment process.
        /// </summary>
        public async Task FetchAmendForLoadDataAsync(PegContext ctx)
        {
            string keyField = await GetKeyFieldAsync(ctx);
            if (keyField == string.Empty)
            {
                Log.Debug("Invalid KeyField.");
                return;
            }

            string keyValue = FieldValue(ctx, keyField);
            bool getLastStatusOfAmend = false;
            string tasksSql = await IsOracleAsync(ctx)
                ? " WITH FilteredTasks AS ( " +
                  " SELECT a.* " +
                  " FROM AxActiveTasks a " +
                  " INNER JOIN axpdef_peg_processmaster p ON LOWER(a.processname) = LOWER(p.caption) " +
                  " WHERE " +
                  $"  LOWER(a.transid) = {QL(ctx.TransType)}" +
                  $"  AND LOWER(a.KeyField) = {QL(keyField)}" +
                  $"  AND LOWER(a.KeyValue) = {QL(keyValue)}" +
                  "  AND LOWER(a.tasktype) <> 'make' " +
                  "  AND NOT EXISTS ( " +
                  "   SELECT 1 " +
                  "  FROM AxActiveTaskStatus b " +
                  "  WHERE a.taskid = b.taskid  " +
                  " ) " +
                  " AND LOWER(p.amendment) = 't' " +
                  " ) " +
                  " SELECT * " +
                  " FROM FilteredTasks " +
                  " ORDER BY eventdatetime, IndexNo DESC"
                : " SELECT a.* FROM AxActiveTasks a " +
                  " INNER JOIN axpdef_peg_processmaster p " +
                  " ON LOWER(a.processname) = LOWER(p.caption) " +
                  $" WHERE LOWER(a.transid) = {QL(ctx.TransType)}" +
                  $" AND LOWER(a.KeyField) = {QL(keyField)}" +
                  $" AND LOWER(a.KeyValue) = {QL(keyValue)}" +
                  " AND LOWER(a.tasktype) <> 'make' " +
                  " AND NOT EXISTS ( " +
                  " SELECT taskid FROM AxActiveTaskStatus b " +
                  " WHERE a.taskid = b.taskid " +
                  " ORDER BY eventdatetime, IndexNo DESC " +
                  " ) " +
                  " AND lower(p.amendment) = 't'";
            List<DataRow> tasks = await QueryAsync(tasksSql);

            if (tasks.Count == 0)
            {
                getLastStatusOfAmend = true;
                tasks = await QueryAsync(
                    " SELECT a.*, s.taskstatus, s.statustext, s.username, s.eventdatetime FROM AxActiveTasks a " +
                    " INNER JOIN axpdef_peg_processmaster p ON LOWER(a.processname) = LOWER(p.caption) " +
                    " INNER JOIN AxActiveTaskStatus s ON a.taskid = s.taskid " +
                    $" WHERE LOWER(a.transid) = {QL(ctx.TransType)}" +
                    $" AND LOWER(a.KeyField) = {QL(keyField)}" +
                    $" AND LOWER(a.KeyValue) = {QL(keyValue)}" +
                    " AND LOWER(a.tasktype) <> 'make' " +
                    " and EXISTS ( " +
                    " SELECT taskid " +
                    " FROM AxActiveTaskStatus b " +
                    " WHERE a.taskid = b.taskid " +
                    " ) " +
                    " AND LOWER(p.amendment) = 't' " +
                    " ORDER BY s.eventdatetime DESC ");
            }

            ctx.AxPegReadOnlyTrans = false;
            if (tasks.Count == 0)
            {
                return;
            }

            DataRow task = tasks[0];
            string amendInitiator = Str(task, "Initiator");
            string lastActUser = string.Empty;
            if (!getLastStatusOfAmend)
            {
                // An amendment in progress is read-only for every user.
                ctx.AxPegReadOnlyTrans = true;
            }
            else
            {
                // A finished amendment stays read-only only for the approver who acted last
                // (and not when the initiator withdrew it).
                lastActUser = Str(task, "username");
                ctx.AxPegReadOnlyTrans = lastActUser == ctx.UserName && lastActUser != amendInitiator;
            }

            List<DataRow> amendRows = await QueryAsync(
                " select amendedby,amendedon,fieldlist from AxAmend " +
                $" where primaryrecordid = {FloatToStr(ctx.LastSavedRecordId)}" +
                " order by amendedon desc");
            if (amendRows.Count == 0)
            {
                Log.Debug("StoreData/FetchAmendForLoadData/ Amend data not found.");
                return;
            }

            DataRow amend = amendRows[0];
            string lastStatus = string.Empty;
            string amendConfirmMsg = string.Empty;
            string approverComments = string.Empty;
            string toUsers = string.Empty;
            bool enableAmendActions = false;
            string enablePEGWithdraw = "false";
            string enablePEGRecall = "false";

            string processName = Str(task, "Processname");
            if (!getLastStatusOfAmend)
            {
                amendConfirmMsg = await GetAmendmentConfirmationAsync(ctx, processName);
            }
            else
            {
                lastStatus = Str(task, "taskstatus").ToLowerInvariant();
                approverComments = Str(task, "statustext");
            }

            string amendDataJson = ConvertDataStringToJson(Str(amend, "fieldlist"));

            if (!getLastStatusOfAmend)
            {
                (toUsers, amendDataJson) = await GetTaskPendingWithUsersAsync(ctx, processName, ctx.TransType, keyValue, amendDataJson);
                if (toUsers != string.Empty && UserExists(toUsers, ctx.UserName))
                {
                    toUsers = DeleteAndAddValue(toUsers, ctx.UserName, "you");
                    enableAmendActions = true;
                }

                enablePEGWithdraw = ctx.CurrentPEGInitiator == ctx.UserName ? "true" : "false";
                enablePEGRecall = await IsPriorTaskUserAsync(ctx, processName, Str(task, "priortaskname"), Str(task, "keyvalue"), Str(task, "priorindex"), ctx.UserName)
                    ? "true"
                    : "false";
            }
            else
            {
                amendDataJson = await CreatePEGorAmendDataJSONAsync(ctx, tasks, amendDataJson);
            }

            string amendStatus;
            string status;
            if (!getLastStatusOfAmend)
            {
                amendStatus = "Amendments done by " +
                              (ctx.CurrentPEGInitiator == ctx.UserName ? "you" : Str(amend, "amendedby")) +
                              " on " + Str(amend, "amendedon");
                status = amendStatus + " are awaiting approval with " + toUsers + ".";
            }
            else
            {
                amendStatus = "Amendments done by " +
                              (amendInitiator == ctx.UserName ? "you" : amendInitiator) +
                              " on " + Str(amend, "amendedon");
                status = amendStatus + " is " + lastStatus + " by " + (lastActUser == ctx.UserName ? "you" : lastActUser);
            }

            ctx.AxPegStatus = "true" + StatusSeparator +
                              status + StatusSeparator +
                              (enableAmendActions ? "true" : "false") +
                              StatusSeparator + amendDataJson +
                              StatusSeparator + enablePEGWithdraw +
                              StatusSeparator + FillDynamicParams(ctx, amendConfirmMsg) +
                              StatusSeparator + amendStatus +
                              StatusSeparator + approverComments +
                              StatusSeparator + enablePEGRecall;
        }

        /// <summary>
        /// ConvertDataStringToJson: the AxAmend field list ('$$' rows of '~' columns) as JSON
        /// keyed by "field_row", with the deleted rows and DCs of the last row read.
        /// </summary>
        public static string ConvertDataStringToJson(string dataString)
        {
            var json = new PegJsonObject();
            string deletedRows = string.Empty;
            string deletedDcs = string.Empty;
            int tmpRowValue = -1;

            foreach (string rowData in SplitString(dataString.Trim(), "$$"))
            {
                List<string> columns = SplitString(rowData.Trim(), "~");
                if (columns.Count < 12)
                {
                    continue;
                }

                string columnName = columns[0];
                string rowValue = columns[1];
                string actualRowNo = columns[2];
                string oldValue = columns[4];
                string newValue = columns[5];
                string fieldCaption = columns[8];
                string dcName = columns[9];
                string dcCaption = columns[10];
                string dataMode = columns[11];

                // The Pascal read columns 12 and 13 after checking for only 12 columns; a short
                // row read past the array. Missing columns are treated as empty here
                // (intentional parity deviation, reliability).
                deletedRows = columns.Count > 12 ? columns[12].Trim() : string.Empty;
                deletedDcs = columns.Count > 13 ? columns[13].Trim() : string.Empty;

                if (columns[7].ToLowerInvariant() != "t")
                {
                    continue;
                }

                var columnObj = new PegJsonObject()
                    .Add("row", actualRowNo)
                    .Add("oldvalue", oldValue)
                    .Add("newvalue", newValue)
                    .Add("fieldcaption", fieldCaption)
                    .Add("dcname", dcName)
                    .Add("dccaption", dcCaption)
                    .Add("datamode", dataMode);

                if (json.Contains(columnName + "_" + rowValue) && rowValue == "-1")
                {
                    // Deleted rows all arrive as -1: number them -2, -3 ... to keep the keys apart.
                    tmpRowValue--;
                    rowValue = tmpRowValue.ToString(System.Globalization.CultureInfo.InvariantCulture);
                }

                json.Add(columnName + "_" + rowValue, columnObj);
            }

            json.Add("axdeleterows", new PegJsonObject()
                .Add("deletedrno", deletedRows)
                .Add("deleteddcno", deletedDcs));
            return json.ToString();
        }
    }
}
