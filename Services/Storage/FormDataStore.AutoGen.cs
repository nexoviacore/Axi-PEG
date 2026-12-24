using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using Serilog;
using static AxPeg.Services.Peg.PegLegacy;

namespace AxPeg.Services.Storage
{
    /// <summary>
    /// Auto-number routines of TStoreData. Each auto-numbered field has a row in the Sequence
    /// table (or the table named by Axp_SeqTable) per prefix; GetLastNo reads it under a row
    /// lock, formats prefix + zero-padded number and moves lastno on. With PostAutoGen the
    /// field gets a memory number instead, which is replaced after the save.
    /// </summary>
    public sealed partial class FormDataStore
    {
        /// <summary>AutoGenFields, Prefixes, PrefixFields, AutoGenTransid, AutoGenVals: one entry per auto-numbered field.</summary>
        public List<string> AutoGenFields { get; } = new();
        public List<string> Prefixes { get; } = new();
        public List<string> PrefixFields { get; } = new();
        public List<string> AutoGenTransId { get; } = new();
        public List<string> AutoGenVals { get; } = new();

        /// <summary>NoAutoGenStr: ';field;' entries whose value is kept instead of numbered.</summary>
        public string NoAutoGenStr { get; set; } = string.Empty;

        /// <summary>The sequence table: the form's Axp_SeqTable value, or Sequence.</summary>
        private string SeqTable()
        {
            string seqtbl = GetFieldValue("Axp_SeqTable", 1).Trim();
            return seqtbl == string.Empty ? "Sequence" : seqtbl;
        }

        private string Lower(string column) => Settings.SqlLower + "(" + column + ")";

        // ---- SetAutoGenList -----------------------------------------------------------------

        /// <summary>
        /// SetAutoGenList: reads the auto-numbered fields of the transaction from the sequence
        /// table. The desktop client (not a service) caches them in .pfx/.agf/.pff files.
        /// </summary>
        public async Task SetAutoGenListAsync()
        {
            if (AutoGenFields.Count > 0 || !StructDef.HasAutoGenFields)
            {
                return;
            }

            string dir = Settings.StartPath + "Structures\\" + Settings.AppName + "\\";
            if (File.Exists(dir + TransType + ".pfx") && !Settings.IsService)
            {
                Prefixes.AddRange(File.ReadAllLines(dir + TransType + ".pfx"));
                AutoGenFields.AddRange(File.ReadAllLines(dir + TransType + ".agf"));
                if (File.Exists(dir + TransType + ".pff"))
                {
                    PrefixFields.AddRange(File.ReadAllLines(dir + TransType + ".pff"));
                }

                foreach (string _ in Prefixes)
                {
                    AutoGenTransId.Add(TransType);
                    AutoGenVals.Add(string.Empty);
                }

                return;
            }

            string seqtbl = SeqTable();
            List<DataRow> rows = await QueryAsync("Select * FROM " + CompanyName.ToUpperInvariant() + seqtbl + " WHERE "
                + Lower("TRANSTYPE") + " = " + QL(TransType) + " order by activesequence desc ");
            foreach (DataRow row in rows)
            {
                Prefixes.Add(ColumnText(row, "prefix").ToLowerInvariant());
                PrefixFields.Add(ColumnText(row, "prefixfield").ToLowerInvariant());
                AutoGenFields.Add(ColumnText(row, "fieldname").ToLowerInvariant());
                AutoGenTransId.Add(TransType.ToLowerInvariant());
                AutoGenVals.Add(string.Empty);
            }

            if (!Settings.IsService)
            {
                string target = Directory.Exists(Settings.StartPath + "Structures\\" + Settings.AppName)
                    ? dir
                    : Directory.GetCurrentDirectory() + "\\";
                File.WriteAllLines(target + TransType + ".pfx", Prefixes);
                File.WriteAllLines(target + TransType + ".pff", PrefixFields);
                File.WriteAllLines(target + TransType + ".agf", AutoGenFields);
            }
        }

        /// <summary>gf.FindNode(row, name).NodeValue: '' when the column is missing or null.</summary>
        private string ColumnText(DataRow row, string column) =>
            row.Table.Columns.Contains(column) ? AsString(row[column]) : string.Empty;

        // ---- GetLastNo ----------------------------------------------------------------------

        /// <summary>
        /// GetLastNo: the next number of an auto-numbered field. OnlyGet reads it without
        /// moving the sequence on. A prefix field whose value starts with ':' names a dynamic
        /// prefix (GetPrefixFieldValue).
        /// </summary>
        public async Task<string> GetLastNoAsync(string fieldName, bool onlyGet)
        {
            await SetAutoGenListAsync();
            fieldName = fieldName.ToLowerInvariant();
            int i = AutoGenFields.FindIndex(name => SameName(name, fieldName));
            if (i == -1)
            {
                return string.Empty;
            }

            string transId = AutoGenTransId[i];
            string seqtbl = SeqTable();
            string dbType = await DbTypeAsync();
            string table = CompanyName.ToUpperInvariant() + seqtbl;
            string sql;
            string wstr;
            string sqlWoUpd = string.Empty;
            bool active = false;
            string prefix;
            if (PrefixFields[i] != string.Empty)
            {
                string where = Lower("TRANSTYPE") + "=" + Q(transId).ToLowerInvariant() + " and " + Lower("FIELDNAME") + "=" + Q(fieldName).ToLowerInvariant()
                    + "and " + Lower("prefixfield") + "=" + Q(PrefixFields[i]).ToLowerInvariant();
                sql = "Select * FROM " + table + " WHERE " + where;
                wstr = where;
            }
            else
            {
                prefix = await GetUserActivePrefixAsync(transId, fieldName);
                string where = Lower("TRANSTYPE") + "=" + Q(transId).ToLowerInvariant() + " and " + Lower("FIELDNAME") + "=" + Q(fieldName).ToLowerInvariant();
                if (!onlyGet && dbType == "ms sql")
                {
                    string hint = " " + (Settings.PostAutoGen ? string.Empty : Settings.ForUpdate);
                    sql = "Select * FROM " + table + hint + " WHERE " + where;
                }
                else
                {
                    sql = "Select * FROM " + table + " WHERE " + where;
                }

                wstr = Lower("TRANSTYPE") + " = " + Q(transId).ToLowerInvariant() + " and " + Lower("FIELDNAME") + " = " + Q(fieldName).ToLowerInvariant() + " ";
                if (prefix == string.Empty)
                {
                    sql += " and ACTIVESEQUENCE = 'T'";
                    wstr += " and ACTIVESEQUENCE = 'T'";
                    active = true;
                }
                else
                {
                    sql += " and " + Lower("prefix") + " =" + Q(prefix).ToLowerInvariant();
                    wstr += " and " + Lower("prefix") + " =" + Q(prefix).ToLowerInvariant();
                }

                if (!onlyGet && dbType != "ms sql" && !Settings.PostAutoGen)
                {
                    sqlWoUpd = sql;
                    sql += Settings.ForUpdate;
                }
            }

            List<DataRow> seq = dbType == "mysql" ? await QueryWithRetryAsync(sql) : await QueryAsync(sql);
            if (seq.Count == 0)
            {
                return string.Empty;
            }

            DataRow row = seq[0];
            string lastNo = AsString(row["lastno"]);
            string prefixField = AsString(row["prefixfield"]).Trim();
            prefix = AsString(row["prefix"]).Trim();
            int digits = AsInteger(row["noofdigits"]);
            string sPrefix;
            if (prefixField != string.Empty)
            {
                string sval = GetFieldValue(prefixField, 1);
                if (Copy(sval, 1, 1) == ":")
                {
                    if (dbType == "mysql" && !onlyGet && sqlWoUpd != string.Empty)
                    {
                        await QueryAsync(sqlWoUpd);
                    }

                    return await GetPrefixFieldValueAsync(fieldName, sval, transId, onlyGet, digits);
                }

                sPrefix = sval;
            }
            else
            {
                sPrefix = prefix;
            }

            if (onlyGet)
            {
                return sPrefix + Zeros(digits, lastNo) + lastNo;
            }

            string result;
            if (!Settings.PostAutoGen)
            {
                result = sPrefix + Zeros(digits, lastNo) + lastNo;
                await ExecAsync("update " + CompanyName + seqtbl + " set lastno = "
                    + (int.Parse(lastNo, CultureInfo.InvariantCulture) + 1).ToString(CultureInfo.InvariantCulture) + " where " + wstr);
            }
            else
            {
                result = AddMemoryNumber(fieldName, sPrefix, string.Empty, active);
            }

            RaiseRefreshError(fieldName, result);
            return result;
        }

        /// <summary>copy(dstr, 1, digits - length(lastno)): the zeros that pad the number to its digits.</summary>
        private static string Zeros(int digits, string lastNo) => new('0', Math.Max(0, digits - lastNo.Length));

        /// <summary>RefreshAutoGen: a non-empty answer from the form is raised as the error.</summary>
        private void RaiseRefreshError(string fieldName, string value)
        {
            string s = RefreshAutoGen?.Invoke(fieldName, value) ?? string.Empty;
            if (s != string.Empty)
            {
                throw new FormDataStoreException(s);
            }
        }

        /// <summary>A PostAutoGen memory number: connection number (4) + memory number (3), recorded in AutoGenData.</summary>
        private string AddMemoryNumber(string fieldName, string prefix, string prefixField, bool active)
        {
            AutoGenSession session = Settings.AutoGen;
            string memNo = session.ConnectNo.ToString(CultureInfo.InvariantCulture).PadLeft(4, '0')
                + session.MemNo.ToString(CultureInfo.InvariantCulture).PadLeft(3, '0');
            session.Data.Add(new AutoGenRec
            {
                TransId = TransType,
                FieldName = fieldName,
                Prefix = prefix,
                PrefixField = prefixField,
                Schema = CompanyName,
                TableName = TableName,
                RType = "auto",
                MemNo = memNo,
                RecordId = NewRecId,
                RecordIdUpdated = true,
                RowNo = 1,
                Active = active,
            });
            session.MemNo++;
            return memNo;
        }

        /// <summary>MySQL: the sequence query is retried while the row is locked (up to 99 failures).</summary>
        private async Task<List<DataRow>> QueryWithRetryAsync(string sql)
        {
            int done = 0;
            while (true)
            {
                try
                {
                    return await QueryAsync(sql);
                }
                catch (Exception e)
                {
                    done++;
                    if (done == 99)
                    {
                        throw new FormDataStoreException(e.Message, e);
                    }
                }
            }
        }

        // ---- Dynamic prefixes ---------------------------------------------------------------

        /// <summary>
        /// GetPrefixFieldValue: numbering by a dynamic prefix. sval is
        /// ':field,start,digits,transid,fieldname'; the prefix is the named field's value (or
        /// the text itself). A prefix without a sequence row gets one, starting at 'start'.
        /// </summary>
        public async Task<string> GetPrefixFieldValueAsync(string fieldName, string sval, string transId, bool onlyGet, int digits)
        {
            string result = string.Empty;
            string s = GetNthString(sval, 1);
            string fval = Copy(s, 2, s.Length);
            string pval = StructDef.GetField(fval) != null ? GetFieldValue(fval, 1) : fval;
            s = GetNthString(sval, 4);
            string aTransId = s != string.Empty ? s : transId;
            s = GetNthString(sval, 5);
            string aFName = s != string.Empty ? s : fieldName;

            string seqtbl = SeqTable();
            string dbType = await DbTypeAsync();
            string table = CompanyName.ToUpperInvariant() + seqtbl;
            string where = Lower("TRANSTYPE") + "=" + Q(aTransId).ToLowerInvariant()
                + " and " + Lower("FIELDNAME") + "=" + Q(aFName).ToLowerInvariant()
                + " and " + Lower("prefix") + "=" + Q(pval).ToLowerInvariant();
            string sql = "Select * FROM " + table + " WHERE " + where;
            string wstr = Lower("TRANSTYPE") + " = " + Q(aTransId).ToLowerInvariant() + " and "
                + Lower("FIELDNAME") + " = " + Q(aFName).ToLowerInvariant()
                + " and " + Lower("prefix") + "=" + Q(pval).ToLowerInvariant();

            string lastNo = string.Empty;
            bool getVal;
            List<DataRow> existing = await QueryAsync(sql);
            if (existing.Count == 0)
            {
                s = GetNthString(sval, 2);
                lastNo = s != string.Empty ? s : "1";
                s = GetNthString(sval, 3);
                if (s != string.Empty)
                {
                    digits = int.Parse(s, CultureInfo.InvariantCulture);
                }

                if (onlyGet)
                {
                    getVal = false;
                }
                else
                {
                    string id = await GenIdAsync();
                    string insert = "insert into " + table + "(sequenceid, prefix,transtype,fieldname,activesequence,"
                        + "description,prefixfield,lastno,noofdigits) values("
                        + Num(id) + "," + Q(pval) + "," + Q(aTransId) + "," + Q(aFName) + "," + Q("F") + ","
                        + Q("~dynamic prefix") + "," + Q("'") + ","
                        + (int.Parse(lastNo, CultureInfo.InvariantCulture) + 1).ToString(CultureInfo.InvariantCulture) + ","
                        + digits.ToString(CultureInfo.InvariantCulture) + ")";
                    try
                    {
                        await ExecAsync(insert);
                        if (Settings.PostAutoGen)
                        {
                            result = AddMemoryNumber(fieldName, pval, Copy(sval, 2, sval.Length), false);
                        }

                        getVal = false;
                    }
                    catch (Exception e)
                    {
                        Log.Error(e, "\\uStoreData\\GetPrefixFieldValue - {Message}", e.Message);
                        if (!e.Message.ToLowerInvariant().Contains("unique", StringComparison.Ordinal))
                        {
                            throw;
                        }

                        // Another session added the prefix first: number from its row.
                        getVal = true;
                    }
                }
            }
            else
            {
                getVal = true;
            }

            try
            {
                if (getVal)
                {
                    string readSql = !onlyGet && dbType == "ms sql"
                        ? "Select * FROM " + table + " " + Settings.ForUpdate + " WHERE " + where
                        : sql;

                    // The Pascal read the row first and locked it afterwards, so two sessions
                    // could read the same lastno. The row is read by the locking query instead
                    // (intentional parity deviation: avoids duplicate numbers).
                    bool lockIt = !Settings.PostAutoGen && !onlyGet && dbType != "access";
                    if (lockIt && dbType != "ms sql")
                    {
                        readSql += Settings.ForUpdate;
                    }

                    List<DataRow> rows = lockIt && dbType == "mysql" ? await QueryWithRetryAsync(readSql) : await QueryAsync(readSql);
                    if (rows.Count > 0)
                    {
                        DataRow row = rows[0];
                        lastNo = ColumnText(row, "LASTNO");
                        string digitText = ColumnText(row, "NOOFDIGITS");
                        if (digitText != string.Empty)
                        {
                            digits = int.Parse(digitText, CultureInfo.InvariantCulture);
                        }

                        pval = ColumnText(row, "PREFIX").Trim();
                    }
                    else
                    {
                        pval = string.Empty;
                    }
                }

                if (pval != string.Empty)
                {
                    result = pval + Zeros(digits, lastNo) + lastNo;
                    if (!onlyGet)
                    {
                        if (!Settings.PostAutoGen)
                        {
                            RaiseRefreshError(fieldName, result);
                        }

                        if (getVal)
                        {
                            if (!Settings.PostAutoGen)
                            {
                                await ExecAsync("update " + CompanyName + seqtbl + " set lastno = "
                                    + (int.Parse(lastNo, CultureInfo.InvariantCulture) + 1).ToString(CultureInfo.InvariantCulture) + " where " + wstr);
                            }
                            else
                            {
                                result = AddMemoryNumber(fieldName, pval, Copy(sval, 2, sval.Length), false);
                            }
                        }
                    }
                }
            }
            catch (Exception e)
            {
                Log.Error(e, "\\uStoreData\\GetPrefixFieldValue - {Message}", e.Message);
                throw;
            }

            return result;
        }

        /// <summary>
        /// SetPrefix: makes a prefix the active sequence of a field (all others inactive) and
        /// records it as the user's prefix in USERSEQUENCE. Runs on the caller's transaction.
        /// </summary>
        public async Task SetPrefixAsync(string transId, string fieldName, string prefix)
        {
            if (fieldName == string.Empty)
            {
                return;
            }

            await SetAutoGenListAsync();
            fieldName = fieldName.ToLowerInvariant();
            int i = AutoGenFields.FindIndex(name => SameName(name, fieldName));
            if (i == -1)
            {
                return;
            }

            if (transId != string.Empty)
            {
                AutoGenTransId[i] = transId.ToLowerInvariant();
            }

            transId = transId.ToLowerInvariant();
            if (transId == string.Empty)
            {
                transId = TransType.ToLowerInvariant();
            }

            if (Settings.RemoteLogin)
            {
                throw new NotSupportedException("SetPrefix over a remote login (axprovider.RemoteSetPrefix) is not ported.");
            }

            string seqtbl = SeqTable();
            string table = CompanyName.ToUpperInvariant() + seqtbl;
            string wstr = Lower("TRANSTYPE") + " = " + Q(transId) + " and " + Lower("FIELDNAME") + " = " + Q(fieldName) + " and ACTIVESEQUENCE = 'T'";
            await LockSequenceRowAsync(table, wstr, spaceBeforeWhere: false);
            await ExecAsync("UPDATE " + table + " SET activesequence = 'F' WHERE " + wstr);

            wstr = Lower("TRANSTYPE") + " = " + Q(transId) + " and " + Lower("FIELDNAME") + " = " + Q(fieldName) + " and PREFIX = " + Q(prefix);
            await LockSequenceRowAsync(table, wstr, spaceBeforeWhere: true);
            await ExecAsync("UPDATE " + table + " SET activesequence = 'T' WHERE " + wstr);

            wstr = Lower("TRANSTYPE") + " = " + Q(transId) + " and " + Lower("FIELDNAME") + " = " + Q(fieldName)
                + " and " + Lower("uname") + " = " + Q(UserName.ToLowerInvariant());
            string userSeq = CompanyName.ToUpperInvariant() + "USERSEQUENCE";
            await LockSequenceRowAsync(userSeq, wstr, spaceBeforeWhere: true);
            var record = new XdsRecord();
            record.Submit("transtype", transId, 'c');
            record.Submit("fieldname", fieldName, 'c');
            record.Submit("uname", UserName, 'c');
            record.Submit("prefix", prefix, 'c');
            await AddOrEditAsync(userSeq, wstr, record);
        }

        /// <summary>QLockSeq: selects the rows to change with the row-lock clause (not on Access).</summary>
        private async Task LockSequenceRowAsync(string table, string wstr, bool spaceBeforeWhere)
        {
            string dbType = await DbTypeAsync();
            if (dbType == "access")
            {
                return;
            }

            string sql = dbType == "ms sql"
                ? "Select * FROM " + table + " " + Settings.ForUpdate + (spaceBeforeWhere ? " WHERE " : "WHERE ") + wstr
                : "Select * FROM " + table + " WHERE " + wstr + Settings.ForUpdate;
            await QueryAsync(sql);
        }

        // ---- NoAutoGen, CheckAutoGen, prefixes ----------------------------------------------

        /// <summary>NoAutoGen: keeps the entered value of an auto-numbered field on the next save.</summary>
        public async Task NoAutoGenAsync(string fieldName)
        {
            if (fieldName == string.Empty)
            {
                return;
            }

            await SetAutoGenListAsync();
            if (!AutoGenFields.Any(name => SameName(name, fieldName)))
            {
                return;
            }

            if (!NoAutoGenStr.Contains(";" + fieldName + ";", StringComparison.Ordinal))
            {
                NoAutoGenStr += ";" + fieldName + ";";
            }
        }

        /// <summary>
        /// RemoveNoAutoGen: numbers the field again. As in the Pascal the trailing ';' of the
        /// removed entry stays in NoAutoGenStr.
        /// </summary>
        public void RemoveNoAutoGen(string fieldName)
        {
            if (fieldName == string.Empty || !AutoGenFields.Any(name => SameName(name, fieldName)))
            {
                return;
            }

            int cpos = Pos(";" + fieldName + ";", NoAutoGenStr);
            if (cpos == 0)
            {
                return;
            }

            int len = (";" + fieldName + ";").Length;
            string ls = Copy(NoAutoGenStr, 1, cpos - 1);
            string rs = Copy(NoAutoGenStr, cpos + len - 1, NoAutoGenStr.Length);
            NoAutoGenStr = (ls + rs).Trim();
        }

        /// <summary>
        /// CheckAutoGen (BeforePost of a new transaction): an auto number already used by
        /// another record of the table is replaced by the next number; after ten passes the
        /// save fails.
        /// </summary>
        private async Task CheckAutoGenAsync(ModTable mod)
        {
            if (!NewTrans)
            {
                return;
            }

            bool flag = true;
            int x = 10;
            while (flag)
            {
                flag = false;
                string agenstr = ",";
                foreach (string fname in AutoGenFields.ToList())
                {
                    int k = GetFieldIndex(fname, 1);
                    if (k == -1)
                    {
                        continue;
                    }

                    string tname = FieldList[k].TableName;
                    if (tname.ToLowerInvariant() != TableName.ToLowerInvariant() || agenstr.Contains("," + fname + ",", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    agenstr += fname + ",";
                    string value = FieldList[k].Value;
                    List<DataRow> used = await QueryAsync("select " + fname + " from " + tname + " where " + fname + " = " + Q(value)
                        + " and " + tname + "id <> " + FloatToStr(NewRecId));
                    if (used.Count > 0)
                    {
                        Log.Debug("Changed value of {Field}", fname);
                        FieldList[k].Value = await GetLastNoAsync(fname, false);
                        mod.Submit(fname, FieldList[k].Value, 'c');
                        flag = true;
                    }
                }

                if (x == 1)
                {
                    throw new FormDataStoreException("Unable to get unique number. Please Save again");
                }

                x--;
            }
        }

        /// <summary>GetUserActivePrefix: the prefix the user chose for a field (USERSEQUENCE), or ''.</summary>
        public async Task<string> GetUserActivePrefixAsync(string transId, string fieldName)
        {
            string wstr = Lower("TRANSTYPE") + " = " + Q(transId).ToLowerInvariant() + " and " + Lower("FIELDNAME") + " = " + Q(fieldName).ToLowerInvariant()
                + " and " + Lower("uname") + "=" + Q(UserName);
            List<DataRow> rows = await QueryAsync("select prefix from " + CompanyName.ToUpperInvariant() + "USERSEQUENCE where " + wstr);
            return rows.Count == 0 ? string.Empty : AsString(rows[0]["prefix"]);
        }

        /// <summary>GetActivePrefix: the prefix field of the user's prefix, or of the active sequence.</summary>
        public async Task<string> GetActivePrefixAsync(string transId, string fieldName)
        {
            string wstr = Lower("TRANSTYPE") + " = " + Q(transId).ToLowerInvariant() + " and " + Lower("FIELDNAME") + " = " + Q(fieldName).ToLowerInvariant()
                + " and " + Lower("uname") + "=" + Q(UserName);
            List<DataRow> userPrefix = await QueryAsync("select prefix from " + CompanyName.ToUpperInvariant() + "USERSEQUENCE where " + wstr);
            string seqtbl = SeqTable();
            string sql = "Select prefixfield FROM " + CompanyName.ToUpperInvariant() + seqtbl + " WHERE " + Lower("TRANSTYPE") + "=" + Q(transId).ToLowerInvariant()
                + " and " + Lower("FIELDNAME") + "=" + Q(fieldName).ToLowerInvariant();
            sql += userPrefix.Count == 0
                ? " and ACTIVESEQUENCE = 'T'"
                : " and prefix = " + Q(AsString(userPrefix[0]["prefix"]));
            List<DataRow> rows = await QueryAsync(sql);
            return rows.Count == 0 ? string.Empty : AsString(rows[0]["prefixfield"]).Trim();
        }

        /// <summary>UpdateRecIdInAutoGenData: memory numbers of this row take the saved record id.</summary>
        public void UpdateRecIdInAutoGenData(int rowNo)
        {
            foreach (AutoGenRec rec in Settings.AutoGen.Data)
            {
                if (rec.TransId == TransType && rec.RowNo == rowNo && !rec.RecordIdUpdated
                    && rec.Schema.ToLowerInvariant() == CompanyName.ToLowerInvariant()
                    && rec.TableName.ToLowerInvariant() == TableName.ToLowerInvariant())
                {
                    rec.RecordId = NewRecId;
                    rec.RecordIdUpdated = true;
                }
            }
        }
    }
}
