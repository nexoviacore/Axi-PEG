using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Threading.Tasks;
using AxPeg.Lib.Interfaces;
using AxPeg.Repositories.Interfaces;
using Serilog;
using static AxPeg.Services.Peg.PegLegacy;

namespace AxPeg.Services.Peg
{
    /// <summary>
    /// Data access shared by the PEG engines: the TXDS / TAxProvider operations the Pascal
    /// units used (open, submit/post, AddOrEdit, TableFound, WriteStream, Gen_id).
    /// Engines never open, commit or close the connection; the caller owns the transaction.
    /// </summary>
    public abstract class PegSqlBase
    {
        protected readonly IStoreDataRepository _db;
        protected readonly IAxRuntime _runtime;
        private string _dbType = string.Empty;

        protected PegSqlBase(IStoreDataRepository db, IAxRuntime runtime)
        {
            _db = db;
            _runtime = runtime;
        }

        /// <summary>Normalised dbm.Connection.DbType: 'oracle', 'postgre', 'ms sql' or 'mysql'.</summary>
        protected async Task<string> DbTypeAsync()
        {
            if (_dbType == string.Empty)
            {
                _dbType = NormalizeDbType(await _db.GetDbTypeAsync());
            }

            return _dbType;
        }

        protected async Task<bool> IsOracleAsync() => await DbTypeAsync() == "oracle";

        public static string NormalizeDbType(string? dbType)
        {
            string value = (dbType ?? string.Empty).Trim().ToLowerInvariant();
            if (value.Contains("oracle")) return "oracle";
            if (value.Contains("postgre")) return "postgre";
            if (value.Contains("mysql")) return "mysql";
            if (value.Contains("sql server") || value.Contains("mssql") || value.Contains("ms sql")) return "ms sql";
            return value;
        }

        protected async Task<List<DataRow>> QueryAsync(string sql)
        {
            Log.Debug("PEG SQL: {Sql}", sql);
            DataTable? table = await _db.ExecuteQueryAsync(sql);
            return table == null ? new List<DataRow>() : table.Rows.Cast<DataRow>().ToList();
        }

        protected Task<int> ExecAsync(string sql)
        {
            Log.Debug("PEG SQL: {Sql}", sql);
            return _db.ExecuteNonQueryAsync(sql);
        }

        /// <summary>dbm.Gen_id(connection) as the text FloatToStr produced.</summary>
        protected Task<string> GenIdAsync() => _runtime.GenerateIdAsync();

        /// <summary>TXDS.submit / post / AddOrEdit emulation.</summary>
        protected sealed class XdsRecord
        {
            private readonly List<(string Column, string Value, char Type)> _values = new();

            public void Submit(string column, string value, char type)
            {
                _values.RemoveAll(item => string.Equals(item.Column, column, StringComparison.OrdinalIgnoreCase));
                _values.Add((column, value ?? string.Empty, type));
            }

            public string InsertSql(string table) =>
                $"INSERT INTO {table} ({string.Join(", ", _values.Select(v => v.Column))}) VALUES ({string.Join(", ", _values.Select(Literal))})";

            public string UpdateSql(string table, string where) =>
                $"UPDATE {table} SET {string.Join(", ", _values.Select(v => v.Column + " = " + Literal(v)))} WHERE {where}";

            private static string Literal((string Column, string Value, char Type) item) => item.Type switch
            {
                'n' => item.Value.Trim() == string.Empty ? "NULL" : Num(item.Value),
                'd' => item.Value.Trim() == string.Empty ? "NULL" : Q(item.Value),
                _ => Q(item.Value),
            };
        }

        /// <summary>TXDS.Append(table) ... post.</summary>
        protected Task<int> PostAsync(string table, XdsRecord record) => ExecAsync(record.InsertSql(table));

        /// <summary>TXDS.AddOrEdit(table, where): updates the matching rows, otherwise inserts.</summary>
        protected async Task AddOrEditAsync(string table, string where, XdsRecord record)
        {
            List<DataRow> existing = await QueryAsync($"SELECT COUNT(*) FROM {table} WHERE {where}");
            bool found = existing.Count > 0 && Convert.ToInt64(existing[0][0]) > 0;
            await ExecAsync(found ? record.UpdateSql(table, where) : record.InsertSql(table));
        }

        /// <summary>TAxProvider.TableFound.</summary>
        protected async Task<bool> TableFoundAsync(string tableName)
        {
            string sql = await DbTypeAsync() switch
            {
                "oracle" => $"SELECT COUNT(*) FROM user_tables WHERE table_name = {Q(tableName.ToUpperInvariant())}",
                "postgre" => $"SELECT COUNT(*) FROM information_schema.tables WHERE lower(table_name) = {QL(tableName)} AND table_schema = current_schema()",
                _ => $"SELECT COUNT(*) FROM information_schema.tables WHERE lower(table_name) = {QL(tableName)}",
            };
            List<DataRow> rows = await QueryAsync(sql);
            return rows.Count > 0 && Convert.ToInt64(rows[0][0]) > 0;
        }

        /// <summary>
        /// GetActorFilter: "transid.field=value" pairs ('~' separated) for an actor whose
        /// assignment mode filters on form data. Values of the current form come from
        /// <paramref name="fieldValue"/>; any other name falls back to <paramref name="fallback"/>.
        /// </summary>
        protected async Task<string> GetActorFilterCoreAsync(string assignToActor, string currentTransId,
            Func<string, string> fieldValue, Func<string, string> fallback)
        {
            string sql = await IsOracleAsync()
                ? "SELECT DISTINCT " +
                  " substr(TRIM(REGEXP_SUBSTR(split_value, '[^|]+', 1, 1))," +
                  "INSTR(TRIM(REGEXP_SUBSTR(split_value, '[^|]+', 1, 1)),'-(')+2," +
                  "LENgth(TRIM(REGEXP_SUBSTR(split_value, '[^|]+', 1, 1)))-" +
                  "(INSTR(TRIM(REGEXP_SUBSTR(split_value, '[^|]+', 1, 1)),'-(')+2)) fldname FROM " +
                  " (SELECT DISTINCT trim(REGEXP_SUBSTR(tbl_datagrp, '[^~]+', 1, LEVEL)) split_value, a.stransid FROM " +
                  " axpdef_peg_grpfilter g2, axpdef_peg_actor a " +
                  " WHERE a.axpdef_peg_actorid = g2.axpdef_peg_actorid " +
                  " AND a.assignmodecnd = 3 " +
                  " AND a.actorname = " + Q(assignToActor) +
                  " CONNECT BY REGEXP_SUBSTR (tbl_datagrp,'[^~]+',1,LEVEL) IS NOT NULL " +
                  " ) c "
                : "SELECT DISTINCT substring(unnest(string_to_array(split_part(tbl_datagrp, '|', 1), ',')), position('-(' in " +
                  "unnest(string_to_array(split_part(tbl_datagrp, '|', 1), ',')))+ 2, abs((position('-(' in " +
                  "unnest(string_to_array(split_part(tbl_datagrp, '|', 1), ',')))+ 2) - " +
                  "length(substring(unnest(string_to_array(split_part(tbl_datagrp, '|', 1), ',')), 1, " +
                  "length(unnest(string_to_array(split_part(tbl_datagrp, '|', 1), ','))))))) fldname FROM " +
                  "(SELECT unnest(string_to_array(tbl_datagrp, '~')) tbl_datagrp, a.stransid FROM " +
                  "axpdef_peg_grpfilter g2, axpdef_peg_actor a WHERE a.axpdef_peg_actorid = g2.axpdef_peg_actorid " +
                  "AND a.assignmodecnd = 3 AND a.actorname = " + Q(assignToActor) + ") c";

            List<DataRow> rows = await QueryAsync(sql);
            var pairs = new List<string>();
            foreach (DataRow row in rows)
            {
                string value = string.Empty;
                string name = Str(row, "fldname");
                int dotPos = name.IndexOf('.') + 1;
                if (dotPos > 0)
                {
                    if (name.Substring(0, dotPos - 1).ToLowerInvariant() == currentTransId.ToLowerInvariant())
                    {
                        // transid.<datatype><fieldname>: skip the '.' and the datatype character
                        value = fieldValue(Copy(name, dotPos + 2, name.Length));
                    }

                    if (value == string.Empty)
                    {
                        value = fallback(name);
                    }

                    pairs.Add(name + "=" + value);
                }
            }

            if (pairs.Count == 0)
            {
                return string.Empty;
            }

            string commaText = CommaText(pairs);
            return commaText.Contains(',') ? commaText.Replace(',', '~') : commaText;
        }

        // ---- Group-with-prior blocks (shared by TAxPEG and TAxPEGActions) ----------

        /// <summary>GetSameGroupedIndexTaskNames: quoted names of other tasks in the same group-with-prior block.</summary>
        /// <remarks>The TASBPegObj copy (<paramref name="restCopy"/>) also filters by transid.</remarks>
        protected async Task<string> GetSameGroupedIndexTaskNamesCoreAsync(string keyValue, string curProcessName, string curTaskName, string transId, string groupWithPriorIndex, bool restCopy = false)
        {
            try
            {
                List<DataRow> rows = await QueryAsync(
                    "select Taskname from AxActiveTasks where " +
                    (restCopy ? $"lower(transid)={QL(transId)} and " : string.Empty) +
                    $"lower(ProcessName)={QL(curProcessName)} and lower(Taskname)<>{QL(curTaskName)} and " +
                    $"lower(KeyValue)={QL(keyValue)} and groupwithpriorindex = {Num(groupWithPriorIndex)}");
                return string.Join(",", rows.Select(row => Q(Str(row, "TaskName"))));
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "Error in GetSameGroupedIndexTaskNames");
                return string.Empty;
            }
        }

        /// <summary>GetMaxIndexNo: latest index reached inside a group-with-prior block.</summary>
        /// <remarks>The TASBPegObj copy (<paramref name="restCopy"/>) orders by indexno only.</remarks>
        protected async Task<string> GetMaxIndexNoCoreAsync(string keyValue, string processName, string groupedIndexNo, bool restCopy = false)
        {
            try
            {
                List<DataRow> rows = await QueryAsync(
                    (restCopy ? "select indexno from axactivetasks a where " : "select indexno,eventdatetime from axactivetasks a where ") +
                    $"lower(ProcessName) = {QL(processName)} and lower(Keyvalue) = {QL(keyValue)} and " +
                    $" groupwithpriorindex={Num(groupedIndexNo)}" +
                    (restCopy ? " order by indexno desc" : " order by eventdatetime desc,indexno desc"));
                return rows.Count > 0 ? Str(rows[0], "indexno") : groupedIndexNo;
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "Error in GetMaxIndexNo");
                return groupedIndexNo;
            }
        }

        /// <summary>GetGroupWithPriorIndexNo: group index of the latest record of the task.</summary>
        /// <remarks>
        /// The TASBPegObj copy (<paramref name="restCopy"/>) has no order by, so it takes whichever
        /// row the database returns first.
        /// </remarks>
        protected async Task<string> GetGroupWithPriorIndexNoCoreAsync(string keyValue, string processName, string taskName, string transId, bool restCopy = false)
        {
            try
            {
                List<DataRow> rows = await QueryAsync(
                    (restCopy ? "select groupwithpriorindex from axactivetasks a where " : "select groupwithpriorindex,eventdatetime from axactivetasks a where ") +
                    $"lower(ProcessName) = {QL(processName)} and lower(TaskName) = {QL(taskName)} and " +
                    $"lower(Transid) = {QL(transId)} and lower(Keyvalue) = {QL(keyValue)}" +
                    (restCopy ? string.Empty : " order by eventdatetime desc"));
                return rows.Count > 0 ? Str(rows[0], "groupwithpriorindex") : string.Empty;
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "Error in GetGroupWithPriorIndexNo");
                return string.Empty;
            }
        }

        /// <summary>IsSameGroupedIndexTaskExistsAndActive: another task of the same group is still open.</summary>
        /// <remarks>The TASBPegObj copy (<paramref name="restCopy"/>) also filters the open tasks by transid.</remarks>
        protected async Task<(bool Active, string GroupWithPriorIndex)> IsSameGroupedIndexTaskExistsAndActiveCoreAsync(string keyValue, string curProcessName, string taskName, string transId, bool restCopy = false)
        {
            string groupWithPriorIndex = string.Empty;
            try
            {
                groupWithPriorIndex = await GetGroupWithPriorIndexNoCoreAsync(keyValue, curProcessName, taskName, transId, restCopy);
                string taskNames = await GetSameGroupedIndexTaskNamesCoreAsync(keyValue, curProcessName, taskName, transId, groupWithPriorIndex, restCopy);
                if (taskNames == string.Empty)
                {
                    return (false, groupWithPriorIndex);
                }

                List<DataRow> rows = await QueryAsync(
                    "select TaskId from AxActiveTasks a where " +
                    $"lower(ProcessName) = {QL(curProcessName)} and " +
                    (restCopy ? $"lower(transid)={QL(transId)} and " : string.Empty) +
                    $"lower(TaskName) in ({taskNames.ToLowerInvariant()}) and " +
                    $"lower(Keyvalue) = {QL(keyValue)} and " +
                    " not exists(select taskid from AxActiveTaskStatus b where a.taskid=b.taskid )");
                return (rows.Count > 0, groupWithPriorIndex);
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "Error in IsSameGroupedIndexTaskExistsAndActive");
                return (false, groupWithPriorIndex);
            }
        }

        /// <summary>WriteStream: writes a memo column.</summary>
        protected Task WriteStreamAsync(string fieldName, string table, string where, string data) =>
            ExecAsync($"UPDATE {table} SET {fieldName} = {Q(data)} WHERE {where}");
    }
}
