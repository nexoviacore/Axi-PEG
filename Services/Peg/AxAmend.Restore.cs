using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.Threading.Tasks;
using AxPeg.Services.Storage;
using Serilog;
using static AxPeg.Services.Peg.PegLegacy;

namespace AxPeg.Services.Peg
{
    // TAxAmend: the routines of AcceptAmend (ReStoreData and what it calls) and of DiscardAmend.
    public sealed partial class AxAmend
    {
        /// <summary>
        /// ReStoreData: reads the latest amendment of the record, then puts its field values and
        /// parser variables back into the form and rebuilds the frames' row counts.
        /// </summary>
        private async Task ReStoreDataAsync(AxAmendContext ctx)
        {
            ctx.FieldList.Clear();
            ctx.ParserList.Clear();

            await LoadDataFromAxAmendAsync(ctx);

            await ReStoreFieldListAsync(ctx);
            RestoreParserList(ctx);
            RestoreOtherLists(ctx);

            PrepareNewMaxRowsList(ctx);
        }

        /// <summary>
        /// LoadDataFromAxAmend: the field, parser and record id lists of the record's latest
        /// amendment (by amendedon). The record id list replaces the store data's. The user who
        /// made the amendment becomes the user of the restore, so that the save records them as
        /// the modifier. Errors are only logged.
        /// </summary>
        private async Task LoadDataFromAxAmendAsync(AxAmendContext ctx)
        {
            Log.Debug("LoadDataFromAxAmend starts.");
            FormDataStore store = ctx.FormDataStore!;

            // AmendedBy may not be required in filter
            string where = " Where PrimaryRecordid= " + Q(FloatToStr(store.LastSavedRecordId)) +
                           " and transid = " + Q(store.TransType);
            string sql = "select fieldlist,parselist,recidlist,amendedby from " + Table + " " + where + " order by amendedon desc";
            try
            {
                Log.Debug("LoadDataFromAxAmend SQL Query : {Sql}", sql);
                List<DataRow> rows = await QueryAsync(sql);
                if (rows.Count > 0)
                {
                    DataRow row = rows[0];
                    LoadFieldValueToStringList(Str(row, "fieldlist"), ctx.FieldList);
                    LoadFieldValueToStringList(Str(row, "parselist"), ctx.ParserList);
                    LoadFieldValueToStringList(Str(row, "recidlist"), store.RecordIdList);

                    // Assign Amendby as username, so that while updating record modified on and
                    // username will be updated properly.
                    ctx.UserName = Str(row, "amendedby");
                }
            }
            catch (Exception e)
            {
                Log.Debug("Error in LoadDataFromAxAmend {Message}", e.Message);
            }

            Log.Debug("LoadDataFromAxAmend ends.");
        }

        /// <summary>
        /// LoadFieldValueToStringList: the column's text, split into lines, replaces the list; an
        /// empty column leaves the list as it is.
        /// </summary>
        /// <remarks>
        /// The Pascal wrote the text as UTF-8 and read it back with TStringList.LoadFromStream
        /// without an encoding, which decodes it with the ANSI code page and garbles non-ASCII
        /// values. Here the text is split as it is (intentional parity deviation, data integrity).
        /// </remarks>
        private static void LoadFieldValueToStringList(string value, List<string> targetList)
        {
            Log.Debug("LoadFieldValueToStringList starts.");
            if (!string.IsNullOrEmpty(value))
            {
                targetList.Clear();
                targetList.AddRange(SplitLines(value));
            }

            Log.Debug("LoadFieldValueToStringList ends.");
        }

        /// <summary>
        /// ReStoreFieldList: entries span lines until one ends with '$$'. A first pass deletes
        /// the rows the amendment deleted (once per deleted record, at the row it had before the
        /// deletes); a second pass submits the values of the other rows.
        /// </summary>
        /// <remarks>
        /// As in the Pascal, the field record whose frame and auto-value flag are used is the
        /// store data's record at the same index as the stored line, and a deleted row's field is
        /// submitted to row 1 with an empty value. Values are submitted as stored (escaped by
        /// EscapeCRLF).
        /// </remarks>
        private async Task ReStoreFieldListAsync(AxAmendContext ctx)
        {
            Log.Debug("AxAmend/ReStoreFieldList starts...");
            FormDataStore store = ctx.FormDataStore!;
            IAxAmendFormSession dbCall = ctx.DBCall
                ?? throw new InvalidOperationException("AxAmend/ReStoreFieldList DBCall not assigned.");

            // Set actual user
            store.UserName = ctx.UserName;

            string tempStr = string.Empty;
            double oRecid = 0;
            bool isFirstTime = true;

            // RemoveDeletedWebRowsFromStoreDate
            for (int i = 0; i < ctx.FieldList.Count; i++)
            {
                string rStr = ctx.FieldList[i].Trim();
                tempStr += rStr;
                if (!rStr.EndsWith(EndStr, StringComparison.Ordinal))
                {
                    continue;
                }

                rStr = tempStr.Substring(0, tempStr.Length - EndStr.Length);
                tempStr = string.Empty;
                string fName = GetNthString(rStr, 1, "~");
                int rowNo = StrToInt(GetNthString(rStr, 2, "~"));
                if (rowNo >= 0)
                {
                    // not a deleted row
                    continue;
                }

                int oldRowNo = StrToInt(GetNthString(rStr, 3, "~"));
                double recid = StrToFloat(GetNthString(rStr, 4, "~")); // recordid
                FieldRec fldRec = store.FieldList[i];

                if (isFirstTime || (oRecid != 0 && oRecid != recid))
                {
                    await dbCall.DeleteRowAsync(fldRec.FrameNo, oldRowNo);
                    isFirstTime = false;
                }

                oRecid = recid;
                string oVal = GetNthString(rStr, 5, "~"); // oldvalue
                string val = GetNthString(rStr, 6, "~");  // newvalue
                Log.Debug("{Field} {Row} {Value} {OldValue} {RecordId}", fName, rowNo, val, oVal, FloatToStr(recid));
                // Intentional parity deviation: with no row left in the frame the Pascal's blank
                // submit to row 1 makes a new row, which is then validated, saved and posted.
                if (store.GetRowCount(store.StructDef.GetField(fName)?.FrameNo ?? fldRec.FrameNo) > 0)
                {
                    dbCall.SubmitValue(fName, 1, string.Empty, oVal, 0, 0, recid);
                }

                fldRec.AutoValue = GetNthString(rStr, 7, "~") == "t"; // autoval
            }

            // Add / update values
            for (int i = 0; i < ctx.FieldList.Count; i++)
            {
                string rStr = ctx.FieldList[i].Trim();
                tempStr += rStr;
                if (!rStr.EndsWith(EndStr, StringComparison.Ordinal))
                {
                    continue;
                }

                rStr = tempStr.Substring(0, tempStr.Length - EndStr.Length);
                tempStr = string.Empty;

                // GetNthString counts from 1: the positions in StoreFieldList's comments are one less.
                string fName = GetNthString(rStr, 1, "~");                  // fieldname
                int rowNo = StrToInt(GetNthString(rStr, 2, "~"));           // rowno
                if (rowNo == -1)
                {
                    // deleted row
                    continue;
                }

                double recid = StrToFloat(GetNthString(rStr, 4, "~"));      // recordid
                string oVal = GetNthString(rStr, 5, "~");                   // oldvalue
                string val = GetNthString(rStr, 6, "~");                    // newvalue
                Log.Debug("{Field} {Row} {Value} {OldValue} {RecordId}", fName, rowNo, val, oVal, FloatToStr(recid));

                double oIdVal = StrToFloat(GetNthString(rStr, 15, "~"));    // oldIDvalue
                double idVal = StrToFloat(GetNthString(rStr, 16, "~"));     // newIDvalue

                dbCall.SubmitValue(fName, rowNo, val, oVal, idVal, oIdVal, recid);
                FieldRec fldRec = store.FieldList[i];
                fldRec.AutoValue = GetNthString(rStr, 7, "~") == "t";       // autoval
            }
        }

        /// <summary>
        /// RestoreParserList: registers UserName (the amendment's user), then every stored
        /// variable except 'username' with its stored type and value.
        /// </summary>
        private static void RestoreParserList(AxAmendContext ctx)
        {
            Action<string, char, string> registerVar = ctx.ParserRegisterVar
                ?? throw new InvalidOperationException("AxAmend/RestoreParserList Parser not assigned.");

            // reg username | actual user who created the transaction
            registerVar("UserName", 'c', ctx.UserName);
            string tempStr = string.Empty;
            foreach (string line in ctx.ParserList)
            {
                tempStr += line.Trim();
                if (!tempStr.EndsWith(EndStr, StringComparison.Ordinal))
                {
                    continue;
                }

                string tempListValue = tempStr.Substring(0, tempStr.Length - EndStr.Length);
                tempStr = string.Empty;
                string vName = GetNthString(tempListValue, 1);
                string vType = GetNthString(tempListValue, 2);
                string val = GetNthString(tempListValue, 3);
                if (vName != "username") // to give access to all the users
                {
                    // An entry without a type read past the empty string in the Pascal; it is
                    // registered as a character variable (intentional parity deviation, reliability).
                    registerVar(vName, vType.Length > 0 ? vType[0] : 'c', val);
                }
            }
        }

        /// <summary>RestoreOtherLists: nothing (the record id list is restored by LoadDataFromAxAmend).</summary>
        private static void RestoreOtherLists(AxAmendContext ctx)
        {
        }

        /// <summary>PrepareNewMaxRowsList: dbCall.NewMaxRows gets the row count of every frame.</summary>
        private static void PrepareNewMaxRowsList(AxAmendContext ctx)
        {
            Log.Debug("PrepareNewMaxRowsList starts...");
            if (ctx.DBCall != null)
            {
                FormDataStore store = ctx.DBCall.Store;
                ctx.DBCall.NewMaxRows.Clear();
                for (int i = 0; i < store.StructDef.Frames.Count; i++)
                {
                    ctx.DBCall.NewMaxRows.Add(store.GetRowCount(i + 1).ToString(CultureInfo.InvariantCulture));
                }
            }
            else
            {
                Log.Debug("PrepareNewMaxRowsList/ DBCall not assigned.");
            }

            Log.Debug("PrepareNewMaxRowsList ends.");
        }

        /// <summary>
        /// DiscardAmendData: deletes every amendment of the record. Not reached: DiscardAmend
        /// returns before calling it (kept under ADR 0012). Errors are logged and raised.
        /// </summary>
        private async Task DiscardAmendDataAsync(AxAmendContext ctx)
        {
            Log.Debug("DiscardAmendData starts.");
            FormDataStore store = ctx.FormDataStore!;

            // Control using AmendNo
            string where = " Where PrimaryRecordid= " + Q(FloatToStr(store.LastSavedRecordId)) +
                           " and transid = " + Q(store.TransType);
            try
            {
                await ExecAsync("Delete from " + Table + " " + where);
            }
            catch (Exception e)
            {
                Log.Debug("Error in DiscardAmendData {Message}", e.Message);
                throw new InvalidOperationException(e.Message, e);
            }

            Log.Debug("DiscardAmendData ends.");
        }

        /// <summary>StrToInt: raises on text that is not an integer.</summary>
        private static int StrToInt(string value) =>
            int.Parse(value.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture);

        /// <summary>StrToFloat: raises on text that is not a number (FloatToStr wrote it invariantly).</summary>
        private static double StrToFloat(string value) =>
            double.Parse(value.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture);
    }
}
