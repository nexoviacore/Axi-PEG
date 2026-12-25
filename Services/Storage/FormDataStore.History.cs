using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Serilog;
using static AxPeg.Services.Peg.PegLegacy;

namespace AxPeg.Services.Storage
{
    /// <summary>
    /// Change history of TStoreData (track changes): the history memo built by MakeList and
    /// SaveToHistory and written by SaveHistoryToTable, the per-field history rows of
    /// PrepareHistoryDetails and SaveHistoryToDB, and the cancel remarks. All of it goes to
    /// '&lt;schema&gt;&lt;transid&gt;history'.
    /// </summary>
    public sealed partial class FormDataStore
    {
        /// <summary>
        /// tracklist: the history memo lines ('&lt;d&gt;' date and user, '&lt;f&gt;' field, '&lt;o&gt;' old and
        /// '&lt;n&gt;' new values, '&lt;nt&gt;' new transaction, '&lt;cr&gt;' cancel remarks).
        /// </summary>
        public List<string> TrackList { get; private set; } = new();

        /// <summary>UndoAmendment: the save undoes an amendment, so no history is written.</summary>
        public bool UndoAmendment { get; set; }

        /// <summary>Parent_Row_Field_Caption: appended to each field line of a detail structure.</summary>
        public string ParentRowFieldCaption { get; set; } = string.Empty;

        private string HistoryTable() => TableIdent(CompanyName + TransType + "history");

        /// <summary>SetChildTrackListToParent: the parent store data takes over a child's memo lines.</summary>
        public void SetChildTrackListToParent(List<string> childTrackList) => TrackList = childTrackList;

        /// <summary>GetNoofTimesModified: the highest modno in the history of a record (0 when none).</summary>
        public async Task<int> GetNoofTimesModifiedAsync(double primaryTableId)
        {
            List<DataRow> rows = await QueryAsync("select max(modno) as cnt from " + HistoryTable()
                + " where recordid=" + FloatToStr(primaryTableId));
            return rows.Count == 0 ? 0 : AsInteger(rows[0]["cnt"]);
        }

        /// <summary>
        /// MakeList: adds the changed tracked fields to the history memo. A new transaction only
        /// records '&lt;nt&gt;'. Nothing is recorded for an undone amendment or when TransAmended is
        /// not 't'/'yes'. A field is tracked when it is in TrackFieldsList (or all fields are
        /// tracked) and has a table, or always in a detail structure: the Pascal's 'and' binds
        /// before its 'or', which this keeps.
        /// </summary>
        public async Task MakeListAsync(bool transDeleted)
        {
            if (!TrackChanges)
            {
                return;
            }

            if (NewTrans)
            {
                string s = DateTimeToStr(await GetServerDateTimeAsync());
                TrackList.Add("<d>");
                TrackList.Add(s + "," + UserName);
                TrackList.Add("<nt>");
                return;
            }

            if (UndoAmendment)
            {
                return;
            }

            Log.Debug(">>Saving to history table.");
            if (!TransAmended())
            {
                return;
            }

            int modNo = 0;
            if (!DetailStruct)
            {
                modNo = await GetNoofTimesModifiedAsync(LastSavedRecordId);
            }

            for (int i = 0; i < FieldList.Count; i++)
            {
                FieldRec rec = FieldList[i];
                string fname = rec.FieldName.ToLowerInvariant();
                if (!((IsTrackedField(fname) && rec.TableName != string.Empty) || DetailStruct))
                {
                    continue;
                }

                string v = rec.Value;
                string ov;
                if (rec.DataType == "n")
                {
                    // Values such as 1000 and 1000.00 are the same.
                    ov = StrToFloat(rec.Value) != StrToFloat(rec.OldValue) ? rec.OldValue : rec.Value;
                }
                else
                {
                    ov = rec.OldValue;
                }

                if (v == ov && rec.RowNo != -1)
                {
                    continue;
                }

                if (TrackList.Count == 0)
                {
                    string s = DateTimeToStr(await GetServerDateTimeAsync());
                    TrackList.Add("<d>");
                    TrackList.Add(s + "," + UserName);
                }

                SaveToHistory(i, modNo, transDeleted);
            }
        }

        /// <summary>
        /// SaveToHistory: adds one field to the memo: '&lt;f&gt;', 'caption,row,delflag' (row 0 for a
        /// field outside a grid, the old row of a deleted row), then the old and new values. Text
        /// fields add one memo line per line of the value.
        /// </summary>
        public void SaveToHistory(int i, int modNo, bool transDeleted)
        {
            FieldRec rec = FieldList[i];
            string fname = rec.FieldName;
            // The Pascal dereferenced a missing definition (access violation).
            StructField tfld = StructDef.GetField(fname)
                ?? throw new FormDataStoreException("Field " + fname + " is not defined in " + TransType);
            if (fname.ToLowerInvariant() == rec.TableName.ToLowerInvariant() + "row")
            {
                return;
            }

            int rowNo = rec.RowNo;
            if (rowNo != -1 && !tfld.AsGrid)
            {
                rowNo = 0;
            }

            string delFlag;
            if (rowNo == -1)
            {
                delFlag = "t";
                rowNo = rec.OldRow;
            }
            else
            {
                delFlag = "f";
            }

            string tstr = tfld.Caption + "," + rowNo + "," + delFlag;
            if (DetailStruct)
            {
                tstr += ParentRowFieldCaption;
            }

            TrackList.Add("<f>");
            TrackList.Add(tstr);
            TrackList.Add("<o>");
            if (tfld.DataType == "t")
            {
                TrackList.AddRange(TextLines(rec.OldValue));
            }
            else
            {
                TrackList.Add(rec.OldValue);
            }

            TrackList.Add("<n>");
            if (rec.DataType.ToLowerInvariant() == "t")
            {
                TrackList.AddRange(TextLines(rec.Value));
            }
            else
            {
                TrackList.Add(rec.Value);
            }
        }

        /// <summary>
        /// SaveHistoryToDB: appends one history row. A new transaction gets a single row marked
        /// newtrans 't'; otherwise the row holds one field's old and new value.
        /// </summary>
        public async Task SaveHistoryToDBAsync(int i, int modNo, bool transDeleted)
        {
            var history = new ModTable(this);
            if (NewTrans)
            {
                history.Append(HistoryTable());
                history.Submit("MODIFIEDDATE", DateTimeToStr(await GetServerDateTimeAsync()), 'd');
                history.Submit("recordid", FloatToStr(LastSavedRecordId), 'n');
                history.Submit("USERNAME", UserName, 'c');
                history.Submit("tablerecid", FloatToStr(LastSavedRecordId), 'n');
                history.Submit("newtrans", "t", 'c');
                history.Submit("canceltrans", "f", 'c');
                history.Submit("cancelremarks", string.Empty, 'c');
            }
            else
            {
                FieldRec rec = FieldList[i];
                string fname = rec.FieldName;
                if (fname.ToLowerInvariant() == rec.TableName.ToLowerInvariant() + "row")
                {
                    return;
                }

                int rowNo = rec.RowNo;
                StructField? fld = rec.Fld ?? StructDef.GetField(fname);
                if (rowNo != -1 && (fld == null || !fld.AsGrid))
                {
                    rowNo = 0;
                }

                string delFlag;
                if (rowNo == -1)
                {
                    delFlag = "t";
                    rowNo = rec.OldRow;
                }
                else
                {
                    delFlag = "f";
                }

                int prow = rec.ParentRowNo < 0 ? rec.OldParentRow : rec.ParentRowNo;
                history.Append(HistoryTable());
                history.Submit("MODIFIEDDATE", DateTimeToStr(await GetServerDateTimeAsync()), 'd');
                history.Submit("recordid", FloatToStr(LastSavedRecordId), 'n');
                history.Submit("USERNAME", UserName, 'c');
                history.Submit("fieldname", fname, 'c');
                history.Submit("modno", (modNo + 1).ToString(), 'c');
                history.Submit("frameno", rec.FrameNo.ToString(), 'n');
                history.Submit("parentrow", prow.ToString(), 'n');
                history.Submit("tablerecid", FloatToStr(rec.RecordId), 'n');
                history.Submit("idvalue", FloatToStr(rec.IdValue), 'n');
                history.Submit("oldidvalue", FloatToStr(rec.OldIdValue), 'n');
                history.Submit("newtrans", "f", 'c');
                history.Submit("canceltrans", "f", 'c');
                history.Submit("cancelremarks", string.Empty, 'c');
                // rowNo is the old row by now, so this branch runs only when OldRow is -1.
                if (rowNo == -1)
                {
                    history.Submit("rowno", rec.OldRow.ToString(), 'n');
                    history.Submit("newvalue", string.Empty, 'c');
                    history.Submit("delflag", "t", 'c');
                }
                else
                {
                    history.Submit("rowno", rowNo.ToString(), 'n');
                    history.Submit("newvalue", rec.Value, 'c');
                    history.Submit("delflag", delFlag, 'c');
                }

                history.Submit("oldvalue", rec.OldValue, 'c');
                history.Submit("transdeleted", Bool2Str(transDeleted), 's');
            }

            await history.PostAsync(_ => Task.CompletedTask);
        }

        /// <summary>
        /// SaveHistoryToTable: writes the memo to the record's history row (ChangedValue). An
        /// existing row's memo is added after the new lines; the row's modno goes up by one.
        /// A detail structure leaves this to its parent.
        /// </summary>
        public async Task SaveHistoryToTableAsync(bool transDeleted)
        {
            if (DetailStruct || !TrackChanges)
            {
                return;
            }

            int modNo = await GetNoofTimesModifiedAsync(LastSavedRecordId);
            string table = HistoryTable();
            string where = "recordid=" + FloatToStr(LastSavedRecordId);
            var history = new ModTable(this);
            bool found = (await QueryAsync("select * from " + table + " where " + where)).Count > 0;
            if (found)
            {
                List<DataRow> memo = await QueryAsync("select ChangedValue from " + table + " where " + where);
                if (memo.Count > 0)
                {
                    TrackList.AddRange(TextLines(AsString(memo[0][0])));
                }

                history.Edit(table, where);
            }
            else
            {
                history.Append(table);
            }

            history.Submit("recordid", FloatToStr(LastSavedRecordId), 'n');
            history.Submit("modno", (modNo + 1).ToString(), 'c');
            history.Submit("transdeleted", Bool2Str(transDeleted), 'c');
            await history.PostAsync(_ => Task.CompletedTask);

            string text = string.Concat(TrackList.Select(line => line + "\r\n"));
            if (text.Length > 0)
            {
                await ExecAsync("UPDATE " + table + " SET ChangedValue = " + MemoLiteral(await DbTypeAsync(), text) + " WHERE " + where);
            }
        }

        /// <summary>
        /// PrepareHistoryDetails: one history row per changed tracked field (SaveHistoryToDB).
        /// A deleted transaction records every tracked field; a deleted row records fields that
        /// had a value (numbers other than 0); otherwise changed values are recorded, numbers
        /// compared as numbers.
        /// </summary>
        public async Task PrepareHistoryDetailsAsync(bool transDeleted)
        {
            if (!TrackChanges)
            {
                return;
            }

            if (NewTrans)
            {
                // The Pascal passed uninitialised locals; a new transaction's row does not read them.
                await SaveHistoryToDBAsync(0, 0, transDeleted);
                return;
            }

            if (UndoAmendment)
            {
                return;
            }

            Log.Debug(">>Saving to history table.");
            // The Pascal read the newvalue and oldvalue column sizes here and never used them;
            // the query still fails when the history table does not have the columns.
            await QueryAsync("select * from " + HistoryTable() + " where recordid=0");
            if (!TransAmended())
            {
                return;
            }

            int modNo = await GetNoofTimesModifiedAsync(LastSavedRecordId);
            for (int i = 0; i < FieldList.Count; i++)
            {
                FieldRec rec = FieldList[i];
                if (!IsTrackedField(rec.FieldName.ToLowerInvariant()) || rec.TableName == string.Empty)
                {
                    continue;
                }

                string v = rec.Value;
                string ov = rec.OldValue;
                if (transDeleted)
                {
                    await SaveHistoryToDBAsync(i, modNo, transDeleted);
                }
                else if (rec.RowNo == -1 && ov != string.Empty)
                {
                    if ((rec.DataType == "n" && StrToFloat(ov) != 0) || rec.DataType != "n")
                    {
                        await SaveHistoryToDBAsync(i, modNo, transDeleted);
                    }
                }
                else if (rec.DataType == "n")
                {
                    double f = v != string.Empty ? StrToFloat(v) : 0;
                    double olf = ov != string.Empty ? StrToFloat(ov) : 0;
                    if (f != olf)
                    {
                        await SaveHistoryToDBAsync(i, modNo, transDeleted);
                    }
                }
                else if (v != ov)
                {
                    await SaveHistoryToDBAsync(i, modNo, transDeleted);
                }
            }
        }

        /// <summary>
        /// SaveCancelRemarksToHistotyTable: a history table with per-field rows (a 'fieldname'
        /// column) gets a canceltrans row; otherwise the memo is replaced by the cancel remarks
        /// and saved as a deleted transaction.
        /// </summary>
        public async Task SaveCancelRemarksToHistotyTableAsync(bool crem, string rem)
        {
            string table = HistoryTable();
            if (crem && await ColumnFoundAsync("fieldname", CompanyName + TransType + "history"))
            {
                var history = new ModTable(this);
                history.Append(table);
                history.Submit("MODIFIEDDATE", DateTimeToStr(await GetServerDateTimeAsync()), 'd');
                history.Submit("recordid", FloatToStr(LastSavedRecordId), 'n');
                history.Submit("USERNAME", UserName, 'c');
                history.Submit("newtrans", "f", 'c');
                history.Submit("canceltrans", "t", 'c');
                history.Submit("cancelremarks", rem, 'c');
                await history.PostAsync(_ => Task.CompletedTask);
            }
            else
            {
                TrackList.Clear();
                string s = DateTimeToStr(await GetServerDateTimeAsync());
                TrackList.Add("<d>");
                TrackList.Add(s + "," + UserName);
                TrackList.Add("<cr>");
                TrackList.Add(rem);
                await SaveHistoryToTableAsync(true);
            }
        }

        /// <summary>The TransAmended field, when the form has one, must be 't' or 'yes' to record history.</summary>
        private bool TransAmended()
        {
            int p = GetFieldIndex("TransAmended", 1);
            if (p == -1)
            {
                return true;
            }

            string value = FieldList[p].Value.ToLowerInvariant();
            return value == "t" || value == "yes";
        }

        /// <summary>trackFieldsList.IndexOf (case-insensitive), or every field when TrackAllFields is set.</summary>
        private bool IsTrackedField(string fieldName) =>
            StructDef.TrackAllFields || TrackFieldsList.Any(name => string.Equals(name, fieldName, StringComparison.OrdinalIgnoreCase));

        /// <summary>
        /// gf.bool2str (not in the sources): assumed 'T' / 'F', the flag values the store data
        /// writes elsewhere (cancel).
        /// </summary>
        private static string Bool2Str(bool value) => value ? "T" : "F";

        /// <summary>
        /// TStringList.Text := value: one line per CR, LF or CRLF; a final line break does not
        /// add an empty line, and '' gives no lines.
        /// </summary>
        public static List<string> TextLines(string text)
        {
            var lines = new List<string>();
            var line = new StringBuilder();
            int i = 0;
            while (i < text.Length)
            {
                char c = text[i];
                if (c == '\r' || c == '\n')
                {
                    lines.Add(line.ToString());
                    line.Clear();
                    if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n')
                    {
                        i++;
                    }
                }
                else
                {
                    line.Append(c);
                }

                i++;
            }

            if (line.Length > 0)
            {
                lines.Add(line.ToString());
            }

            return lines;
        }

        /// <summary>
        /// dbm.WriteMemo wrote the memo through a stream parameter (uAxProvider is not in the
        /// sources). Here it is a literal: Oracle limits a string literal to 4000 bytes, so its
        /// text is joined from TO_CLOB pieces of 1000 characters.
        /// </summary>
        public static string MemoLiteral(string dbType, string text)
        {
            if (dbType != "oracle" || text.Length <= 1000)
            {
                return Q(text);
            }

            var parts = new List<string>();
            for (int start = 0; start < text.Length; start += 1000)
            {
                parts.Add("TO_CLOB(" + Q(text.Substring(start, Math.Min(1000, text.Length - start))) + ")");
            }

            return string.Join(" || ", parts);
        }

        /// <summary>
        /// axprovider.FieldFound(column, table) (uAxProvider is not in the sources): the column
        /// exists, read from the database catalog. A 'schema.table' name is looked up in that schema.
        /// </summary>
        private async Task<bool> ColumnFoundAsync(string column, string table)
        {
            int dot = table.LastIndexOf('.');
            string schema = dot >= 0 ? table.Substring(0, dot) : string.Empty;
            string name = dot >= 0 ? table.Substring(dot + 1) : table;
            string sql = await DbTypeAsync() switch
            {
                "oracle" => (schema == string.Empty
                        ? "select count(*) from user_tab_columns where table_name = " + Q(name.ToUpperInvariant())
                        : "select count(*) from all_tab_columns where owner = " + Q(schema.ToUpperInvariant()) + " and table_name = " + Q(name.ToUpperInvariant()))
                    + " and column_name = " + Q(column.ToUpperInvariant()),
                "postgre" => "select count(*) from information_schema.columns where lower(table_name) = " + QL(name)
                    + " and lower(column_name) = " + QL(column)
                    + (schema == string.Empty ? " and table_schema = current_schema()" : " and lower(table_schema) = " + QL(schema)),
                _ => "select count(*) from information_schema.columns where lower(table_name) = " + QL(name)
                    + " and lower(column_name) = " + QL(column)
                    + (schema == string.Empty ? string.Empty : " and lower(table_schema) = " + QL(schema)),
            };
            List<DataRow> rows = await QueryAsync(sql);
            return rows.Count > 0 && AsFloat(rows[0][0]) > 0;
        }
    }
}
