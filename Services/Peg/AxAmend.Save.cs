using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using System.Xml.Linq;
using AxPeg.Services.Storage;
using Serilog;
using static AxPeg.Services.Peg.PegLegacy;

namespace AxPeg.Services.Peg
{
    // TAxAmend: the routines of SaveAmend (StoreFieldList, StoreParserList, StoreOtherLists,
    // PushDataIntoAxAmend) and the unit-level helpers they use.
    public sealed partial class AxAmend
    {
        /// <summary>
        /// StoreFieldList: one '$$'-ended entry per store data field, '~' separated:
        /// <list type="number">
        /// <item>0 field name, 1 row (-1 deleted), 2 row before the deletes, 3 record id,</item>
        /// <item>4 old value, 5 new value (both escaped by EscapeCRLF), 6 auto value 't'/'f',</item>
        /// <item>7 changed and visible 't'/'f', 8 field caption, 9 'dc&lt;frame&gt;', 10 dc caption,</item>
        /// <item>11 data mode 'd'/'n'/'e', 12 deleted rows, 13 deleted dcs, 14 old id value, 15 id value.</item>
        /// </list>
        /// The store data's field list is sorted for load first.
        /// </summary>
        private static void StoreFieldList(AxAmendContext ctx)
        {
            Log.Debug("Storing Fieldlist");
            FormDataStore store = ctx.FormDataStore!;
            string deletedRows = string.Empty;
            string deletedDcs = string.Empty;

            var modifiedList = new DelphiStringList();
            var actualListBeforeDel = new DelphiStringList();
            var deleteRowLists = new DelphiStringList();

            ctx.FieldList.Clear();

            if (ctx.DelRowsNode != null)
            {
                deletedRows = AttributeText(ctx.DelRowsNode, "deletedrno"); // deleted rowno
                deletedDcs = AttributeText(ctx.DelRowsNode, "deleteddcno"); // deleted dcs
                ParseDelRowsXml(ctx.DelRowsNode, deleteRowLists);
            }

            DelphiList.QuickSort(store.FieldList, FormDataStore.SortFieldListLoad);

            // The changed rows are not known here (the values came from the client), so the
            // row each field had before the deletes is worked out from the dc and row list.
            foreach (FieldRec rec in store.FieldList)
            {
                string valueToAdd = "DC" + rec.FrameNo + "=" + rec.RowNo;
                if (modifiedList.IndexOf(valueToAdd) == -1)
                {
                    modifiedList.Add(valueToAdd);
                }
            }

            UpdateRowPositions(modifiedList, actualListBeforeDel);

            foreach (FieldRec rec in store.FieldList)
            {
                string newValue = EscapeCRLF(rec.Value);
                string oldValue = EscapeCRLF(rec.OldValue);

                string recStr = rec.FieldName;                     // field name | @ pos 0
                recStr += "~" + rec.RowNo.ToString(CultureInfo.InvariantCulture); // RowNo | @ pos 1

                string recordId = FloatToStr(rec.RecordId);

                // Actual row number | before delete / update
                string oldRowNo = rec.RowNo == -1
                    ? Values(deleteRowLists, recordId)
                    : Values(actualListBeforeDel, "DC" + rec.FrameNo + rec.RowNo);

                recStr += "~" + oldRowNo;                          // OldRowNumber | @ pos 2
                recStr += "~" + recordId;                          // RecordId | @ pos 3
                recStr += "~" + oldValue + "~" + newValue + "~";   // OldValue, NewValue @ pos 4 & 5
                recStr += rec.AutoValue ? "t" : "f";               // Auto Value @ pos 6

                // A changed value is marked 't' (the load builds the amendment data from these);
                // hidden fields are never shown to the user. A field without a definition counts
                // as visible (the Pascal dereferenced the missing definition).
                bool hidden = rec.Fld?.Hidden ?? false;
                recStr += string.CompareOrdinal(newValue, oldValue) != 0 && !hidden ? "~t" : "~f"; // @ pos 7

                string fieldCaption = rec.Fld != null ? rec.Fld.Caption : rec.FieldName;
                recStr += "~" + fieldCaption;                      // Field caption | @ pos 8
                recStr += "~dc" + rec.FrameNo;                     // DCName | @ pos 9
                recStr += "~" + store.StructDef.Frames[rec.FrameNo - 1].Caption; // DC caption | @ pos 10

                // DataMode | @ pos 11
                if (rec.RowNo == -1)
                {
                    recStr += "~d";
                }
                else
                {
                    recStr += rec.RecordId == 0 ? "~n" : "~e";
                }

                // The deleted rows and dcs are in the same order; they are repeated on every entry.
                recStr += "~" + deletedRows;                       // @ pos 12
                recStr += "~" + deletedDcs;                        // @ pos 13

                // Old and new id values, for normalized fields.
                recStr += "~" + FloatToStr(rec.OldIdValue);        // @ pos 14
                recStr += "~" + FloatToStr(rec.IdValue);           // @ pos 15

                ctx.FieldList.Add(recStr + EndStr);
            }
        }

        /// <summary>
        /// UpdateRowPositions: <paramref name="inputList"/> holds 'DC&lt;frame&gt;=&lt;row&gt;' (row -1
        /// for a deleted row). For every dc the rows are numbered again from 1 in list order; each
        /// entry 'DC&lt;frame&gt;&lt;row&gt;=&lt;position&gt;' goes to <paramref name="outputList"/>
        /// (a deleted row is keyed by its position and does not advance it). A last pass then
        /// renumbers the entries that share a name, as the Pascal did.
        /// </summary>
        private static void UpdateRowPositions(DelphiStringList inputList, DelphiStringList outputList)
        {
            var dataContainers = new DelphiStringList();

            // Extract the unique data container names
            for (int i = 0; i < inputList.Count; i++)
            {
                string dataContainer = inputList.Name(i);
                if (dataContainers.IndexOf(dataContainer) == -1)
                {
                    dataContainers.Add(dataContainer);
                }
            }

            // Update the row numbers for each data container
            for (int i = 0; i < dataContainers.Count; i++)
            {
                int currentRow = 1;
                for (int j = 0; j < inputList.Count; j++)
                {
                    string dataContainer = inputList.Name(j);
                    if (dataContainers[i] != dataContainer)
                    {
                        continue;
                    }

                    string current = currentRow.ToString(CultureInfo.InvariantCulture);
                    if (inputList.ValueFromIndex(j) == "-1")
                    {
                        outputList.Add(dataContainer + current + "=" + current);
                    }
                    else
                    {
                        outputList.Add(dataContainer + inputList.ValueFromIndex(j) + "=" + current);
                        currentRow++;
                    }
                }
            }

            // Update the remaining row numbers based on the original row positions
            for (int i = 0; i < outputList.Count; i++)
            {
                string dataContainer = outputList.Name(i);
                int rowNumber = int.Parse(outputList.ValueFromIndex(i), NumberStyles.Integer, CultureInfo.InvariantCulture);
                if (rowNumber <= 0)
                {
                    continue;
                }

                for (int j = i + 1; j < outputList.Count; j++)
                {
                    if (outputList.Name(j) == dataContainer)
                    {
                        rowNumber++;
                        outputList[j] = dataContainer + "=" + rowNumber.ToString(CultureInfo.InvariantCulture);
                    }
                }
            }
        }

        /// <summary>
        /// ParseDelRowsXML: for each 'axp_recid*' child of each dc node of &lt;delrows&gt;, in
        /// document order, adds '&lt;record id&gt;=&lt;deleted row&gt;', the deleted row being the
        /// entry at the same position of the deletedrno attribute.
        /// </summary>
        private static void ParseDelRowsXml(XElement? delRowsNode, DelphiStringList outputList)
        {
            if (delRowsNode == null)
            {
                return;
            }

            // TStringList.CommaText
            List<string> deletedrnoList = ParseDelimitedText(AttributeText(delRowsNode, "deletedrno"), ',', '"');

            int pos = -1;
            foreach (XElement dcNode in delRowsNode.Elements())
            {
                foreach (XElement recIdNode in dcNode.Elements())
                {
                    if (!recIdNode.Name.LocalName.StartsWith("axp_recid", StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    pos++;
                    if (pos >= 0 && pos < deletedrnoList.Count)
                    {
                        outputList.Add(recIdNode.Value + "=" + deletedrnoList[pos]);
                    }
                }
            }
        }

        /// <summary>
        /// EscapeCRLF: double quotes become '^^dq', tabs '&amp;#9;' and line breaks '&lt;br&gt;', so
        /// that a value stays on one line of the stored list (and in the amendment JSON).
        /// </summary>
        private static string EscapeCRLF(string input)
        {
            string result = input ?? string.Empty;
            result = result.Replace("\"", "^^dq", StringComparison.Ordinal);
            result = result.Replace("\t", "&#9;", StringComparison.Ordinal);
            result = result.Replace("\r\n", "<br>", StringComparison.Ordinal);
            result = result.Replace("\r", "<br>", StringComparison.Ordinal);
            result = result.Replace("\n", "<br>", StringComparison.Ordinal);
            return result;
        }

        /// <summary>
        /// StoreParserList: 'name,type,value$$' for every parser variable. Nothing is stored when
        /// the parser or its variable list is not assigned.
        /// </summary>
        private static void StoreParserList(AxAmendContext ctx)
        {
            Log.Debug("Storing Parser variables list");
            ctx.ParserList.Clear();
            if (ctx.ParserVarList == null || ctx.ParserGetVarValue == null)
            {
                Log.Debug("StoreParserList/Parser or Varlist not assigned.");
                return;
            }

            IReadOnlyList<KeyValuePair<string, string>> vars = ctx.ParserVarList();
            if (vars == null)
            {
                Log.Debug("StoreParserList/Parser or Varlist not assigned.");
                return;
            }

            foreach (KeyValuePair<string, string> variable in vars)
            {
                string value = ctx.ParserGetVarValue(variable.Key);
                ctx.ParserList.Add(variable.Key + "," + variable.Value + "," + value + EndStr);
            }
        }

        /// <summary>StoreOtherLists: a copy of the store data's record id list.</summary>
        private static void StoreOtherLists(AxAmendContext ctx)
        {
            Log.Debug("Storing RecordId lists");
            ctx.RecordIdList.Clear();
            ctx.RecordIdList.AddRange(ctx.FormDataStore!.RecordIdList);
        }

        /// <summary>
        /// WriteStringList: writes the list's text (each line followed by CRLF) to the memo
        /// column <paramref name="fieldName"/>; an empty list writes nothing. The Pascal bound the
        /// text to a memo parameter; here it is a memo literal (see FormDataStore.MemoLiteral).
        /// </summary>
        private async Task WriteStringListAsync(string fieldName, string table, string where, List<string>? list)
        {
            if (list == null)
            {
                Log.Debug("AxAmend\\WriteStringList\\ sList is not assigned.");
                return;
            }

            string text = JoinLines(list);
            if (text.Length == 0)
            {
                return;
            }

            string sql = "UPDATE " + table + " SET " + fieldName + " = " + FormDataStore.MemoLiteral(await DbTypeAsync(), text) + " WHERE " + where;
            await ExecAsync(sql);
        }

        /// <summary>
        /// PushDataIntoAxAmend: adds an AxAmend row for the saved record (new AmendNo from
        /// Gen_id, the user, the session and the server time), then writes its field, parser and
        /// record id lists. Errors are logged and raised.
        /// </summary>
        /// <remarks>
        /// The Pascal used AddOrEdit with the condition ' 1=2 ', which always appends; this
        /// inserts directly. AmendedOn takes the database's own current time instead of the
        /// server time read first and written back as a literal.
        /// </remarks>
        private async Task PushDataIntoAxAmendAsync(AxAmendContext ctx)
        {
            Log.Debug("PushDataIntoAxAmend starts.");
            FormDataStore store = ctx.FormDataStore!;
            try
            {
                string amendNo = await GenIdAsync();
                string dbType = await DbTypeAsync();
                await ExecAsync(
                    "INSERT INTO " + Table + " (transid, usersession, PrimaryRecordid, AmendNo, AmendedBy, AmendedOn) VALUES (" +
                    Q(store.TransType) + ", " +
                    Q(ctx.SessionId) + ", " +
                    Num(FloatToStr(store.LastSavedRecordId)) + ", " +
                    Q(amendNo) + ", " +
                    Q(ctx.UserName) + ", " +
                    ServerDateTimeSql(dbType) + ")");

                string where = " AmendNo = " + Q(amendNo);
                await WriteStringListAsync("fieldlist", Table, where, ctx.FieldList);
                await WriteStringListAsync("parselist", Table, where, ctx.ParserList);
                await WriteStringListAsync("recidlist", Table, where, ctx.RecordIdList);
            }
            catch (Exception e)
            {
                Log.Debug("Error in PushDataIntoAxAmend {Message}", e.Message);
                throw new InvalidOperationException(e.Message, e);
            }

            Log.Debug("PushDataIntoAxAmend ends.");
        }

        /// <summary>dbm.getserverdatetime as an SQL expression of the database.</summary>
        private static string ServerDateTimeSql(string dbType) => dbType switch
        {
            "oracle" => "sysdate",
            "ms sql" => "getdate()",
            _ => "now()",
        };

        /// <summary>VarToStr(node.Attributes[name]): '' when the attribute is missing.</summary>
        private static string AttributeText(XElement node, string name) => (string?)node.Attribute(name) ?? string.Empty;

        /// <summary>TStringList.Values[name]: the value of the first entry with that name ('' when none).</summary>
        private static string Values(DelphiStringList list, string name)
        {
            int index = list.IndexOfName(name);
            return index >= 0 ? list.ValueFromIndex(index) : string.Empty;
        }
    }
}
