using System;
using System.Globalization;
using System.Linq;
using Serilog;
using static AxPeg.Services.Peg.PegLegacy;

namespace AxPeg.Services.Storage
{
    /// <summary>The field records of TStoreData: submitting, finding and reading values.</summary>
    public sealed partial class FormDataStore
    {
        // ---- Sort orders ------------------------------------------------------------------

        /// <summary>SortFieldListSave: primary table first, then table name, row and record id.</summary>
        public static int SortFieldListSave(FieldRec item1, FieldRec item2)
        {
            if (item1.PrimaryTable != item2.PrimaryTable)
            {
                return item1.PrimaryTable < item2.PrimaryTable ? -1 : 1;
            }

            int tableOrder = string.CompareOrdinal(item1.TableName, item2.TableName);
            if (tableOrder != 0)
            {
                return tableOrder < 0 ? -1 : 1;
            }

            if (item1.RowNo != item2.RowNo)
            {
                return item1.RowNo < item2.RowNo ? -1 : 1;
            }

            return item1.RecordId < item2.RecordId ? -1 : item1.RecordId > item2.RecordId ? 1 : 0;
        }

        /// <summary>SortFieldListLoad: frame, then row, then field order.</summary>
        public static int SortFieldListLoad(FieldRec item1, FieldRec item2)
        {
            if (item1.FrameNo != item2.FrameNo)
            {
                return item1.FrameNo < item2.FrameNo ? -1 : 1;
            }

            if (item1.RowNo != item2.RowNo)
            {
                return item1.RowNo < item2.RowNo ? -1 : 1;
            }

            return item1.Orders < item2.Orders ? -1 : item1.Orders > item2.Orders ? 1 : 0;
        }

        /// <summary>FieldList.Sort(SortFieldListLoad) followed by AfterSort.</summary>
        private void SortForLoad()
        {
            DelphiList.QuickSort(FieldList, SortFieldListLoad);
            AfterSort();
        }

        /// <summary>AfterSort: rebuilds every field's DataRows after FieldList was reordered.</summary>
        public void AfterSort()
        {
            ClearDatarows();
            for (int i = 0; i < FieldList.Count; i++)
            {
                FieldList[i].Fld?.DataRows.Add(i);
            }
        }

        /// <summary>ClearDatarows: empties every field's DataRows.</summary>
        public void ClearDatarows()
        {
            foreach (StructField field in StructDef.Flds)
            {
                field.DataRows.Clear();
            }
        }

        // ---- Submitting values -------------------------------------------------------------

        /// <summary>
        /// SetFieldValue: creates or updates the record of a field in a row. Dates in or before
        /// 1900 are stored empty; numbers lose their thousands separators and an empty number is
        /// stored as '0'; image fields ('i') are not stored. Row -1 always adds a new record.
        /// </summary>
        public void SetFieldValue(string fieldName, string dataType, string tableName, string value, string oldValue, int rowNo,
            double idValue, double oldIdValue, int frameNo, double recordId, bool sourceKey, string encryptValue = "", StructField? fp = null)
        {
            dataType = dataType.ToLowerInvariant();
            value = ClearOldDate(dataType, value);
            if (dataType == "i")
            {
                return;
            }

            int p = rowNo == -1 ? -1 : GetIndex(fieldName, tableName, rowNo);
            FieldRec frec;
            if (p == -1)
            {
                fp ??= StructDef.GetField(fieldName);
                frec = NewFieldRec(fieldName, dataType, tableName, oldValue, rowNo, oldIdValue, frameNo, recordId, sourceKey, fp);
                frec.Orders = fp?.OrderNo ?? 0;
                FieldList.Add(frec);
                p = FieldList.Count - 1;
                if (StructDef.QuickLoad)
                {
                    if (fp != null && fp.AsGrid && (value != string.Empty || (dataType == "n" && value != "0" && value != "0.00")))
                    {
                        InsertedRowNoInfo(fp.FrameNo, rowNo);
                    }
                }
                else if (fp != null && fp.AsGrid)
                {
                    InsertedRowNoInfo(fp.FrameNo, rowNo);
                }
            }
            else
            {
                frec = FieldList[p];
            }

            AssignValue(frec, dataType, value, encryptValue, idValue);
            if (frec.Fld != null && !frec.Fld.DataRows.Contains(p))
            {
                frec.Fld.DataRows.Add(p);
            }

            if (value.Trim() != string.Empty && rowNo > 0 && fieldName.ToLowerInvariant() == "axpcurrencydec")
            {
                SetCurrencyDec(value, rowNo);
            }
        }

        /// <summary>
        /// DirectSubmitValue: SetFieldValue for a known field that always adds a new record
        /// (used when loading rows in order).
        /// </summary>
        public void DirectSubmitValue(StructField fld, string value, string oldValue, int rowNo, double idValue, double oldIdValue,
            double recordId, string encryptValue = "")
        {
            value = ClearOldDate(fld.DataType, value);
            if (fld.DataType == "i")
            {
                return;
            }

            FieldRec frec = NewFieldRec(fld.FieldName, fld.DataType, fld.TableName, oldValue, rowNo, oldIdValue, fld.FrameNo, recordId, fld.SourceKey, fld);
            frec.Orders = fld.OrderNo;
            FieldList.Add(frec);
            int p = FieldList.Count - 1;

            AssignValue(frec, fld.DataType, value, encryptValue, idValue);
            if (!fld.DataRows.Contains(p))
            {
                fld.DataRows.Add(p);
            }
        }

        /// <summary>
        /// SetRecFieldValue: SetFieldValue keyed by record id instead of row (the record keeps
        /// record id 0 and takes the given row).
        /// </summary>
        public void SetRecFieldValue(string fieldName, string dataType, string tableName, string value, string oldValue, int rowNo,
            double idValue, double oldIdValue, int frameNo, double recordId, bool sourceKey)
        {
            dataType = dataType.ToLowerInvariant();
            int p = GetRecIndex(fieldName, tableName, recordId);
            FieldRec frec;
            if (p == -1)
            {
                frec = new FieldRec
                {
                    DataType = dataType,
                    FrameNo = frameNo,
                    RecordId = 0,
                    FieldName = fieldName,
                    TableName = tableName.ToUpperInvariant(),
                    RowNo = rowNo,
                    Orders = FieldOrder,
                    SourceKey = sourceKey,
                    ZeroValue = true,
                    PrimaryTable = PrimaryTableFlag(tableName, frameNo),
                    OldValue = dataType == "n" && oldValue == string.Empty ? "0" : oldValue,
                    OldIdValue = oldIdValue,
                    ParentRowNo = 0,
                };
                FieldList.Add(frec);
            }
            else
            {
                frec = FieldList[p];
            }

            if (dataType == "d" && IsDateEmpty(value))
            {
                frec.Value = string.Empty;
            }
            else if (dataType == "n")
            {
                frec.Value = value == string.Empty ? "0" : RemoveCommas(value);
            }
            else
            {
                frec.Value = value;
            }

            frec.IdValue = idValue;
            frec.OldRow = 0;
            frec.RowNo = rowNo;
        }

        /// <summary>
        /// SubmitValue: SetFieldValue for a field of the definition (a non-grid field always goes
        /// to row 1). An unknown name is kept only when it is a table id column ('&lt;table&gt;id').
        /// </summary>
        public void SubmitValue(string fieldName, int rowNo, string value, string oldValue, double idValue, double oldIdValue,
            double recordId, string encryptValue = "") =>
            SubmitValue(StructDef.GetField(fieldName), fieldName, rowNo, value, oldValue, idValue, oldIdValue, recordId, encryptValue);

        /// <summary>SubmitValue with the field already looked up.</summary>
        public void SubmitValue(StructField? fp, string fieldName, int rowNo, string value, string oldValue, double idValue,
            double oldIdValue, double recordId, string encryptValue = "")
        {
            if (fp == null)
            {
                string tableOfId = "," + (CompanyName + Copy(fieldName, 1, fieldName.Length - 2)).ToLowerInvariant() + ",";
                if (("," + Tables.ToLowerInvariant() + ",").Contains(tableOfId, StringComparison.Ordinal))
                {
                    SetFieldValue(fieldName, "n", string.Empty, value, string.Empty, rowNo, 0, 0, 0, 0, false);
                }

                return;
            }

            if (!fp.AsGrid)
            {
                rowNo = 1;
            }

            SetFieldValue(fieldName, fp.DataType, fp.TableName, value, oldValue, rowNo, idValue, oldIdValue, fp.FrameNo, recordId,
                fp.SourceKey, encryptValue, fp);
        }

        /// <summary>A date in or before 1900 counts as empty (DecodeDate(StrToDateTime(value)) year &lt;= 1900).</summary>
        private string ClearOldDate(string dataType, string value)
        {
            if (dataType == "d" && value != string.Empty &&
                StrToDateTime(value, Settings.ShortDateFormat, Settings.DateSeparator).Year <= 1900)
            {
                return string.Empty;
            }

            return value;
        }

        private FieldRec NewFieldRec(string fieldName, string dataType, string tableName, string oldValue, int rowNo, double oldIdValue,
            int frameNo, double recordId, bool sourceKey, StructField? fld) => new()
        {
            DataType = dataType,
            FrameNo = frameNo,
            RecordId = recordId,
            FieldName = fieldName,
            TableName = tableName.ToUpperInvariant(),
            RowNo = rowNo,
            SourceKey = sourceKey,
            AutoValue = false,
            PrimaryTable = PrimaryTableFlag(tableName, frameNo),
            OldValue = dataType == "n" && oldValue == string.Empty ? "0" : oldValue,
            OldIdValue = oldIdValue,
            ParentRowNo = 0,
            ZeroValue = true,
            Fld = fld,
        };

        /// <summary>'a' for the primary table, 'x' for a popup frame, otherwise 'b'.</summary>
        private char PrimaryTableFlag(string tableName, int frameNo)
        {
            if (tableName.ToLowerInvariant() == PrimaryTableName.ToLowerInvariant())
            {
                return 'a';
            }

            return SubFrames.Contains(frameNo.ToString()) ? 'x' : 'b';
        }

        /// <summary>The value half shared by SetFieldValue and DirectSubmitValue.</summary>
        private void AssignValue(FieldRec frec, string dataType, string value, string encryptValue, double idValue)
        {
            string oldStoredValue = frec.Value;
            if (dataType == "d" && IsDateEmpty(value))
            {
                frec.Value = string.Empty;
            }
            else if (dataType == "n")
            {
                if (value == string.Empty)
                {
                    frec.Value = "0";
                    frec.ZeroValue = false;
                }
                else
                {
                    frec.Value = RemoveCommas(value);
                    frec.ZeroValue = true;
                }
            }
            else
            {
                frec.Value = value;
            }

            if (frec.AutoValue && oldStoredValue != frec.Value)
            {
                frec.AutoValue = false;
            }

            if (WebData)
            {
                frec.WebValue = value;
                frec.EncryptValue = encryptValue;
            }

            frec.ClientNotify = ClientNotify;
            frec.IdValue = idValue;
            frec.OldRow = 0;
        }

        /// <summary>gf.RemoveCommas: drops the thousands separators of a number.</summary>
        private static string RemoveCommas(string value) => value.Replace(",", string.Empty, StringComparison.Ordinal);

        /// <summary>ISDateEmpty: the value is blank once the date separators are removed.</summary>
        public bool IsDateEmpty(string value) => value.Replace(Settings.DateSeparator, ' ').Trim() == string.Empty;

        // ---- Finding records ----------------------------------------------------------------

        /// <summary>GetIndex: the record of a field, table and row; -1 when none.</summary>
        public int GetIndex(string fieldName, string tableName, int rowNo) =>
            FieldList.FindIndex(rec => SameName(rec.FieldName, fieldName) && rec.RowNo == rowNo && SameName(rec.TableName, tableName));

        /// <summary>GetRecIndex: the record of a field, table and record id; -1 when none or the record id is 0.</summary>
        public int GetRecIndex(string fieldName, string tableName, double recordId) =>
            recordId == 0
                ? -1
                : FieldList.FindIndex(rec => SameName(rec.FieldName, fieldName) && rec.RecordId == recordId && SameName(rec.TableName, tableName));

        /// <summary>GetFieldIndex: the record of a field in a row; -1 when none.</summary>
        public int GetFieldIndex(string fieldName, int rowNo) =>
            FieldList.FindIndex(rec => SameName(rec.FieldName, fieldName) && rec.RowNo == rowNo);

        /// <summary>GetFieldFirstIndex: the first record of a field in any row; -1 when none.</summary>
        public int GetFieldFirstIndex(string fieldName) => FieldList.FindIndex(rec => SameName(rec.FieldName, fieldName));

        private static bool SameName(string a, string b) => a.ToLowerInvariant() == b.ToLowerInvariant();

        /// <summary>GetFieldValue: the value of a field in a row ('' when none); remembers its IdValue in LastIdValue.</summary>
        public string GetFieldValue(string fieldName, int rowNo)
        {
            int k = GetFieldIndex(fieldName, rowNo);
            if (k == -1)
            {
                return string.Empty;
            }

            LastIdValue = FieldList[k].IdValue;
            return FieldList[k].Value;
        }

        /// <summary>GetOldValue: the loaded value of a field in a row ('' when none).</summary>
        public string GetOldValue(string fieldName, int rowNo)
        {
            int k = GetFieldIndex(fieldName, rowNo);
            return k == -1 ? string.Empty : FieldList[k].OldValue;
        }

        /// <summary>GetFieldRec(name, row): the record of a field in a row, or null.</summary>
        public FieldRec? GetFieldRec(string fieldName, int rowNo)
        {
            int k = GetFieldIndex(fieldName, rowNo);
            return k == -1 ? null : FieldList[k];
        }

        /// <summary>GetFieldRec(fld, row): the record of a field in a row through its DataRows, or null.</summary>
        public FieldRec? GetFieldRec(StructField fld, int rowNo)
        {
            foreach (int k in fld.DataRows)
            {
                if (FieldList[k].RowNo == rowNo)
                {
                    return FieldList[k];
                }
            }

            return null;
        }

        /// <summary>
        /// GetFieldData (the MDMap callback): the value of a field for a map definition. The
        /// pseudo fields __autoinc / __autodec give 1 / -1 and '&lt;primary table&gt;id' the primary
        /// record id; a missing grid row falls back to row 1.
        /// </summary>
        public void GetFieldData(string fieldName, int rowNo, FieldData? fieldData)
        {
            if (fieldData == null)
            {
                return;
            }

            if (fieldName == "__autoinc" || fieldName == "__autodec")
            {
                string value = fieldName == "__autoinc" ? "1" : "-1";
                SetFieldData(fieldData, value, NewTrans ? "0" : value, "n", 0, 0, string.Empty);
            }
            else if (fieldName.ToLowerInvariant() == PrimaryTableName.ToLowerInvariant() + "id")
            {
                string value = FloatToStr(PrimaryTableId);
                SetFieldData(fieldData, value, NewTrans ? "0" : value, "n", 0, 0, CompanyName + PrimaryTableName);
            }
            else
            {
                int k = GetFieldIndex(fieldName, rowNo);
                if (k == -1 && rowNo > 1)
                {
                    k = GetFieldIndex(fieldName, 1);
                }

                if (k == -1)
                {
                    SetFieldData(fieldData, string.Empty, string.Empty, string.Empty, 0, 0, string.Empty);
                }
                else
                {
                    FieldRec rec = FieldList[k];
                    SetFieldData(fieldData, rec.Value, rec.OldValue, rec.DataType, rec.IdValue, rec.OldIdValue, CompanyName + rec.TableName);
                }
            }
        }

        private static void SetFieldData(FieldData data, string value, string oldValue, string dataType, double id, double oldId, string table)
        {
            data.Value = value;
            data.OldValue = oldValue;
            data.DataType = dataType;
            data.Id = id;
            data.OldId = oldId;
            data.Table = table;
        }

        /// <summary>GetRecordId: the record id of a row of a frame (0 when none).</summary>
        public double GetRecordId(int frameNo, int rowNo) =>
            FieldList.FirstOrDefault(rec => rec.FrameNo == frameNo && rec.RowNo == rowNo && rec.TableName != string.Empty)?.RecordId ?? 0;

        /// <summary>GetFrameNo: the frame of the first record of a table (0 when none).</summary>
        public int GetFrameNo(string tableName) =>
            FieldList.FirstOrDefault(rec => SameName(rec.TableName, tableName))?.FrameNo ?? 0;

        // ---- Record ids ---------------------------------------------------------------------

        /// <summary>InitRecordIds: forgets every record id, so the next save inserts.</summary>
        public void InitRecordIds()
        {
            foreach (FieldRec rec in FieldList)
            {
                rec.RecordId = 0;
            }

            LastSavedRecordId = 0;
            PrimaryTableId = 0;
            RecId = 0;
        }

        /// <summary>SetRecid: the saved record id of the transaction.</summary>
        public void SetRecid(double recordId)
        {
            LastSavedRecordId = recordId;
            PrimaryTableId = recordId;
            RecId = recordId;
        }

        /// <summary>
        /// ClearFieldList: drops every record and resets the transaction state (approval,
        /// record ids, cancel and delete flags).
        /// </summary>
        public void ClearFieldList()
        {
            FieldList.Clear();
            Approval = 0;
            ApprovalStatus = string.Empty;
            MaxApproved = 0;
            PrimaryTableId = 0;
            LastSavedRecordId = 0;
            RecId = 0;
            ChildDoc = "F";
            Cancelled = false;
            CancelledTrans = false;
            CancelRemarks = string.Empty;
            Deleted = false;
            RecordIdList.Clear();
            ClearDatarows();
        }

        /// <summary>The fixed-width parts of a RecordIdList entry.</summary>
        private int EntryFrame(string entry) => int.Parse(Copy(entry, 1, 3).Trim(), CultureInfo.InvariantCulture);
        private int EntryRow(string entry) => int.Parse(Copy(entry, 4, 5).Trim(), CultureInfo.InvariantCulture);
        private double EntryRecordId(string entry) => double.Parse(Copy(entry, 9, Settings.MaxRecId).Trim(), CultureInfo.InvariantCulture);

        /// <summary>GetParentDocId: the record id stored for a frame row (0 when none).</summary>
        public double GetParentDocId(int frameNo, int rowNo)
        {
            foreach (string entry in RecordIdList)
            {
                if (EntryFrame(entry) == frameNo && EntryRow(entry) == rowNo)
                {
                    return EntryRecordId(entry);
                }
            }

            return 0;
        }

        /// <summary>SetParentDocId: adds a row-1 entry for the frame with the record id of the table's first entry.</summary>
        public void SetParentDocId(string tableName, int frameNo)
        {
            foreach (string entry in RecordIdList.ToList())
            {
                if (Copy(entry, 24, 20).Trim().ToLowerInvariant() == tableName.Trim().ToLowerInvariant())
                {
                    double recordId = EntryRecordId(entry);
                    RecordIdList.Add(Pad(frameNo.ToString(), 3) + Pad("1", 5) + Pad(FloatToStr(recordId), Settings.MaxRecId) + tableName);
                    break;
                }
            }
        }

        /// <summary>
        /// gf.Pad(s, n, ' '), reconstructed: left-justified to n characters. Every reader trims
        /// the parts, so only the width matters.
        /// </summary>
        private static string Pad(string value, int width) => value.PadRight(width);

        /// <summary>GetParentRowNo: the row stored for a frame and record id (0 when none).</summary>
        public int GetParentRowNo(int frameNo, double recordId)
        {
            foreach (string entry in RecordIdList)
            {
                if (EntryFrame(entry) == frameNo && EntryRecordId(entry) == recordId)
                {
                    return EntryRow(entry);
                }
            }

            return 0;
        }

        // ---- Sub-grid values -----------------------------------------------------------------

        /// <summary>
        /// GetBreakupCumilation: the sum of a field over the live sub-grid rows of a parent row.
        /// Empty values are set to '0'; values that are not numbers are logged and skipped.
        /// </summary>
        public decimal GetBreakupCumilation(int frameNo, int parentRowNo, string fieldName)
        {
            decimal result = 0;
            foreach (FieldRec rec in FieldList)
            {
                if (rec.FrameNo != frameNo || rec.ParentRowNo != parentRowNo || rec.RowNo == -1)
                {
                    continue;
                }

                if (SameName(rec.FieldName, fieldName))
                {
                    if (rec.Value == string.Empty)
                    {
                        rec.Value = "0";
                    }

                    try
                    {
                        // StrToCurr: a Currency value, 4 decimals.
                        result += Math.Round(decimal.Parse(rec.Value, NumberStyles.Number, CultureInfo.InvariantCulture), 4);
                    }
                    catch (FormatException ex)
                    {
                        Log.Debug(ex, "uStoreData/GetBreakupCumilation");
                    }
                    catch (OverflowException ex)
                    {
                        Log.Debug(ex, "uStoreData/GetBreakupCumilation");
                    }
                }
            }

            return result;
        }

        /// <summary>
        /// AddSubFormIdElement: writes the id field into each live sub-grid row of a parent row,
        /// row numbers rising as the Pascal walked the list.
        /// </summary>
        public void AddSubFormIdElement(string fieldName, string dataType, string value, double idValue, int frameNo, int rowNo, bool sourceKey)
        {
            int lastRowNo = 0;
            int count = FieldList.Count; // a Delphi for loop fixes its bound before the first pass
            for (int i = 0; i < count; i++)
            {
                FieldRec rec = FieldList[i];
                if (rec.RowNo == -1 || rec.FrameNo != frameNo || rec.ParentRowNo != rowNo)
                {
                    continue;
                }

                if (rec.RowNo > lastRowNo)
                {
                    lastRowNo = rec.RowNo;
                    int parentRowNo = rec.ParentRowNo;
                    SetFieldValue(fieldName, dataType, string.Empty, value, string.Empty, lastRowNo, idValue, 0, frameNo, 0, sourceKey);
                    SetParentRowNo(fieldName, lastRowNo, parentRowNo);
                }
            }
        }

        /// <summary>
        /// CheckIdFieldChanged: a live sub-grid row of the parent row has a different id (source
        /// key) or value for the id field. <paramref name="idField"/> is compared as given, so the
        /// caller passes it lowercase.
        /// </summary>
        public bool CheckIdFieldChanged(string idField, string value, int frameNo, int rowNo, double idValue, bool sourceKey)
        {
            foreach (FieldRec rec in FieldList)
            {
                if (rec.RowNo == -1 || rec.FrameNo != frameNo || rec.ParentRowNo != rowNo || rec.FieldName.ToLowerInvariant() != idField)
                {
                    continue;
                }

                if (sourceKey ? rec.IdValue != idValue : rec.Value.ToLowerInvariant().Trim() != value.ToLowerInvariant().Trim())
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>SetParentRowNo: the parent row of a field's record in a row.</summary>
        public void SetParentRowNo(string fieldName, int rowNo, int parentRowNo)
        {
            int k = GetFieldIndex(fieldName, rowNo);
            if (k != -1)
            {
                FieldList[k].ParentRowNo = parentRowNo;
            }
        }

        /// <summary>
        /// SetCurrencyDec: applies an AxpCurrencyDec value 'dec,field,field~dec,field' to the
        /// decimals of the named fields. Raises when a decimal count is not a number or is above
        /// the field's CurDec.
        /// </summary>
        public void SetCurrencyDec(string curStr, int rowNo)
        {
            curStr += "~";
            for (int j = 1; GetNthString(curStr, j, "~") is var group && group != string.Empty; j++)
            {
                string decText = GetNthString(group, 1);
                if (!double.TryParse(decText, NumberStyles.Float, CultureInfo.InvariantCulture, out _))
                {
                    throw new InvalidOperationException("AxpCurrencyDec field is having invalid decimal value");
                }

                int dec = int.Parse(decText, CultureInfo.InvariantCulture);
                for (int i = 2; GetNthString(group, i) is var fieldName && fieldName != string.Empty; i++)
                {
                    StructField? currencyField = StructDef.GetField(fieldName);
                    if (currencyField == null)
                    {
                        continue;
                    }

                    if (dec > currencyField.CurDec)
                    {
                        throw new InvalidOperationException(currencyField.FieldName + " field should not have decimal value " +
                            " greater than defined decimal value(" + currencyField.CurDec + ") in tstruct field properties.");
                    }

                    if (currencyField.Dec != dec)
                    {
                        currencyField.Dec = dec;
                        RefreshCurrencyFld?.Invoke(currencyField);
                    }
                }
            }
        }
    }
}
