using System;
using System.Linq;
using System.Threading.Tasks;
using Serilog;
using static AxPeg.Services.Peg.PegLegacy;

namespace AxPeg.Services.Storage
{
    /// <summary>
    /// The rows of TStoreData: grid row counts, inserting and deleting rows (with their popup
    /// sub-grid rows), and the RowList maps between screen, page and store data row numbers.
    /// </summary>
    public sealed partial class FormDataStore
    {
        // ---- Counting rows --------------------------------------------------------------------

        /// <summary>RowCount: the most live rows any field of the frame has (through DataRows).</summary>
        public int RowCount(int frameNo)
        {
            int result = 0;
            StructFrame frame = StructDef.Frames[frameNo - 1];
            for (int i = frame.StartIndex; i <= frame.StartIndex + frame.FieldCount - 1; i++)
            {
                StructField field = StructDef.Flds[i];
                if (field.DataRows.Count > 0)
                {
                    int count = field.DataRows.Count(k => FieldList[k].RowNo > -1);
                    if (count > result)
                    {
                        result = count;
                    }
                }
            }

            return result;
        }

        /// <summary>GetRowCount: the highest row number of the frame (also the MDMap callback).</summary>
        public int GetRowCount(int frameNo) =>
            Math.Max(0, FieldList.Where(rec => rec.FrameNo == frameNo).Select(rec => rec.RowNo).DefaultIfEmpty(0).Max());

        /// <summary>
        /// GetPRow: the parent row of a frame row. The Pascal left the result undefined when no
        /// record matched; the port returns 0.
        /// </summary>
        public int GetPRow(int frameNo, int rowNo) =>
            FieldList.FirstOrDefault(rec => rec.FrameNo == frameNo && rec.RowNo == rowNo && rec.TableName != string.Empty)?.ParentRowNo ?? 0;

        /// <summary>GetSubFormLastRow: the highest sub-grid row of a parent row.</summary>
        public int GetSubFormLastRow(int frameNo, int parentRowNo)
        {
            int result = 0;
            foreach (FieldRec rec in FieldList)
            {
                if (rec.FrameNo == frameNo && rec.ParentRowNo == parentRowNo && rec.RowNo > result)
                {
                    result = rec.RowNo;
                }
            }

            return result;
        }

        /// <summary>
        /// GetSubFormRowCount: the live sub-grid rows of a parent row, counted as the row number
        /// rises through the list (the list is sorted by frame and row when this is called).
        /// </summary>
        public int GetSubFormRowCount(int frameNo, int parentRowNo)
        {
            int result = 0;
            int lastRowNo = 0;
            foreach (FieldRec rec in FieldList)
            {
                if (rec.FrameNo == frameNo && rec.ParentRowNo == parentRowNo && rec.RowNo > lastRowNo && rec.RowNo != -1)
                {
                    result++;
                    lastRowNo = rec.RowNo;
                }
            }

            return result;
        }

        // ---- Inserting rows -------------------------------------------------------------------

        /// <summary>InsertRow: moves rows at and after <paramref name="rowNo"/> down one and records the insert.</summary>
        public void InsertRow(int frameNo, int rowNo)
        {
            bool inserted = false;
            foreach (FieldRec rec in FieldList)
            {
                if (rec.FrameNo == frameNo && rec.RowNo >= rowNo)
                {
                    rec.RowNo++;
                    inserted = true;
                }
            }

            if (inserted)
            {
                InsertedRowNoInfo(frameNo, rowNo);
            }
        }

        /// <summary>
        /// InsertFrameRow: moves rows at and after <paramref name="row"/> down one, and the parent
        /// row numbers of the popup frames that pop up from this frame.
        /// </summary>
        public void InsertFrameRow(int frameNo, int row)
        {
            SortForLoad();
            foreach (FieldRec rec in FieldList)
            {
                if (rec.RowNo >= row && rec.FrameNo == frameNo)
                {
                    rec.RowNo++;
                }

                if (ParentFrameOf(rec.FrameNo) is var parentFrameNo && parentFrameNo > 0 && parentFrameNo == frameNo && rec.ParentRowNo >= row)
                {
                    rec.ParentRowNo++;
                }
            }
        }

        /// <summary>
        /// InsertedRowNoInfo: records 'i&lt;row&gt;,' under DC&lt;frame&gt; in ins_del_rows (web service
        /// only, not during dependent recalculation).
        /// </summary>
        public void InsertedRowNoInfo(int frameNo, int rowNo)
        {
            if (rowNo == -1 || !Settings.IsService || DepCall)
            {
                return;
            }

            int index = InsDelRows.IndexOfName("DC" + frameNo);
            if (index >= 0)
            {
                if (!("," + InsDelRows.ValueFromIndex(index)).Contains(",i" + rowNo + ",", StringComparison.Ordinal))
                {
                    InsDelRows[index] = InsDelRows[index] + "i" + rowNo + ",";
                }
            }
            else
            {
                InsDelRows.Add("DC" + frameNo + "=i" + rowNo + ",");
            }
        }

        /// <summary>
        /// AddGridRow: adds an empty row after the frame's last row. As in the Pascal, the inner
        /// loop tests and submits the frame's first field on every pass (it indexes with k, not
        /// j), so only that field gets a record for the new row.
        /// </summary>
        public void AddGridRow(int frameNo)
        {
            int rowCount = 0;
            foreach (FieldRec rec in FieldList)
            {
                if (rec.FrameNo == frameNo && rowCount < rec.RowNo)
                {
                    rowCount = rec.RowNo;
                }
            }

            rowCount++;
            for (int k = 0; k < StructDef.Flds.Count; k++)
            {
                StructField field = StructDef.Flds[k];
                if (field.FrameNo != frameNo)
                {
                    continue;
                }

                for (int j = k; j < StructDef.Flds.Count && field.FrameNo == frameNo; j++)
                {
                    SetFieldValue(field.FieldName, field.DataType, field.TableName, string.Empty, string.Empty, rowCount, 0, 0, frameNo, 0,
                        field.SourceKey, string.Empty, field);
                }

                break;
            }
        }

        // ---- Deleting rows ---------------------------------------------------------------------

        /// <summary>The frame a popup frame pops up from (0 when the frame is not a popup).</summary>
        private int ParentFrameOf(int frameNo)
        {
            int p = SubFrames.IndexOf(frameNo.ToString());
            return p != -1 ? int.Parse(SubFramesParent[p]) : 0;
        }

        /// <summary>
        /// DeleteRow(frame, row): marks the row and its popup sub-grid rows deleted (row -1),
        /// moves later rows up, tells the map definitions, and records 'd&lt;row&gt;,' in
        /// ins_del_rows (web service only).
        /// </summary>
        public async Task DeleteRowAsync(int frameNo, int row)
        {
            (string subDc, string subDRows) = await DeleteRowCoreAsync(frameNo, row);
            if (!Settings.IsService)
            {
                return;
            }

            string frameName = "DC" + frameNo;
            if (InsDelRows.Count > 0)
            {
                // As in the Pascal, every entry for another frame adds one more entry for this frame.
                int count = InsDelRows.Count;
                for (int i = 0; i < count; i++)
                {
                    if (InsDelRows.Name(i) == frameName)
                    {
                        InsDelRows[i] = InsDelRows[i] + "d" + row + ",";
                    }
                    else
                    {
                        InsDelRows.Add(frameName + "=d" + row + ",");
                    }

                    if (subDc != string.Empty && InsDelRows.Name(i) == "DC" + subDc)
                    {
                        InsDelRows[i] = InsDelRows[i] + subDRows;
                    }
                }
            }
            else
            {
                InsDelRows.Add(frameName + "=d" + row + ",");
                if (subDc != string.Empty)
                {
                    InsDelRows.Add("DC" + subDc + "=" + subDRows.Substring(0, subDRows.Length - 1) + ",");
                }
            }
        }

        /// <summary>
        /// DeleteRow(frame, row, init): DeleteRow that, when <paramref name="init"/>, records the
        /// whole frame ('d*,') as deleted instead of the row.
        /// </summary>
        public async Task DeleteRowAsync(int frameNo, int row, bool init)
        {
            (string subDc, _) = await DeleteRowCoreAsync(frameNo, row);
            if (!init || !Settings.IsService)
            {
                return;
            }

            if (InsDelRows.IndexOf("DC" + frameNo + "=d*,") < 0)
            {
                InsDelRows.Add("DC" + frameNo + "=d*,");
            }

            if (subDc != string.Empty && InsDelRows.IndexOf("DC" + subDc + "=d*,") < 0)
            {
                InsDelRows.Add("DC" + subDc + "=d*,");
            }
        }

        /// <summary>The record changes the two DeleteRow overloads share. Returns the sub-grid frame and its 'd&lt;row&gt;,' list.</summary>
        private async Task<(string SubDc, string SubDRows)> DeleteRowCoreAsync(int frameNo, int row)
        {
            if (MDMap != null)
            {
                MDMap.Bind(GetFieldData, GetRowCount, NewTrans);
                if (GetRecordId(frameNo, row) > 0)
                {
                    await MDMap.DeleteRowAsync(TransType, frameNo, row);
                }
            }

            SortForLoad();
            int k = 0;
            int subRow = -1;
            string delRows = string.Empty;
            string subDc = string.Empty;
            string subDRows = string.Empty;
            foreach (FieldRec rec in FieldList)
            {
                if (rec.RowNo == row && rec.FrameNo == frameNo)
                {
                    rec.OldRow = rec.RowNo;
                    rec.RowNo = -1;
                    DeletedSubgridRedids(FloatToStr(rec.RecordId), rec.FrameNo.ToString());
                }

                if (rec.RowNo > row && rec.FrameNo == frameNo)
                {
                    rec.RowNo--;
                }

                int parentFrameNo = ParentFrameOf(rec.FrameNo);
                if (parentFrameNo > 0 && parentFrameNo == frameNo)
                {
                    if (rec.ParentRowNo == row)
                    {
                        if (k == 0)
                        {
                            k = GetSubFormRowCount(rec.FrameNo, rec.ParentRowNo);
                        }

                        subRow = rec.RowNo;
                        if (MDMap != null && !delRows.Contains(subRow + ",", StringComparison.Ordinal) && rec.RecordId > 0)
                        {
                            await MDMap.DeleteRowAsync(TransType, rec.FrameNo, row);
                            delRows += subRow + ",";
                            subDRows += "d" + subRow + ",";
                            subDc = rec.FrameNo.ToString();
                        }

                        rec.OldRow = rec.RowNo;
                        rec.RowNo = -1;
                        rec.OldParentRow = rec.ParentRowNo;
                        rec.ParentRowNo = -1;
                    }
                    else if (rec.ParentRowNo > row)
                    {
                        rec.ParentRowNo--;
                    }

                    if (rec.RowNo > subRow && subRow != -1)
                    {
                        rec.RowNo -= k;
                    }
                }
            }

            return (subDc, subDRows);
        }

        /// <summary>DeleteSubFormRow: marks a sub-grid row of a parent row deleted and moves the frame's later rows up.</summary>
        public void DeleteSubFormRow(int frameNo, int parentRow, int row)
        {
            foreach (FieldRec rec in FieldList)
            {
                if (rec.RowNo == row && rec.FrameNo == frameNo && rec.ParentRowNo == parentRow)
                {
                    rec.OldRow = rec.RowNo;
                    rec.RowNo = -1;
                }

                if (rec.RowNo > row && rec.FrameNo == frameNo)
                {
                    rec.RowNo--;
                }
            }
        }

        /// <summary>DeleteSubFormBreakup: marks every live sub-grid row of a parent row deleted.</summary>
        public void DeleteSubFormBreakup(int frameNo, int parentRowNo)
        {
            foreach (FieldRec rec in FieldList)
            {
                if (rec.RowNo != -1 && rec.FrameNo == frameNo && rec.ParentRowNo == parentRowNo)
                {
                    rec.RowNo = -1;
                }
            }
        }

        /// <summary>
        /// DeletedSubgridRedids: records a deleted record id under DC&lt;frame&gt;. As in the Pascal,
        /// an id is skipped when it occurs anywhere in the list text (a substring test).
        /// </summary>
        public void DeletedSubgridRedids(string recordId, string frameNo)
        {
            int index = SubgridDelRecidList.IndexOfName("DC" + frameNo);
            if (index >= 0)
            {
                if (!SubgridDelRecidList.ValueFromIndex(index).Contains(recordId, StringComparison.Ordinal))
                {
                    SubgridDelRecidList[index] = SubgridDelRecidList[index] + recordId + ",";
                }
            }
            else
            {
                SubgridDelRecidList.Add("DC" + frameNo + "=" + recordId + ",");
            }
        }

        // ---- Row maps ------------------------------------------------------------------------------

        /// <summary>ClearRowList: drops every row map.</summary>
        public void ClearRowList() => RowList.Clear();

        public void AddRowRec(int frmNo, int sgRow, int pgRow, int sdRow, int pPgRow)
        {
            Log.Debug("  Adding RowRec. FrameNo= {FrmNo} SgRow= {SgRow} PgRow= {PgRow} SdRow= {SdRow} PPgRow= {PPgRow}", frmNo, sgRow, pgRow, sdRow, pPgRow);
            RowList.Add(new RowRec { FrmNo = frmNo, SgRow = sgRow, PgRow = pgRow, SdRow = sdRow, PPgRow = pPgRow });
        }

        /// <summary>InsertRowRec: shifts the frame's rows at and after the screen row down, then inserts at list index SgRow.</summary>
        public void InsertRowRec(int frmNo, int sgRow, int pgRow, int sdRow, int pPgRow)
        {
            Log.Debug("  Inserting RowRec. FrameNo= {FrmNo} SgRow= {SgRow} PgRow= {PgRow} SdRow= {SdRow} PPgRow= {PPgRow}", frmNo, sgRow, pgRow, sdRow, pPgRow);
            foreach (RowRec rec in RowList)
            {
                if (rec.FrmNo == frmNo && rec.SgRow >= sgRow)
                {
                    rec.SgRow++;
                    if (rec.PgRow > 0)
                    {
                        rec.PgRow++;
                    }

                    if (rec.SdRow > 0)
                    {
                        rec.SdRow++;
                    }
                }
            }

            RowList.Insert(sgRow, new RowRec { FrmNo = frmNo, SgRow = sgRow, PgRow = pgRow, SdRow = sdRow, PPgRow = pPgRow });
        }

        /// <summary>InsertStaticRowRec: InsertRowRec for a static row (no page or store data row).</summary>
        public void InsertStaticRowRec(int frmNo, int sgRow)
        {
            Log.Debug("  Inserting Static RowRec. FrameNo= {FrmNo} SgRow= {SgRow}", frmNo, sgRow);
            foreach (RowRec rec in RowList)
            {
                if (rec.FrmNo == frmNo && rec.SgRow >= sgRow)
                {
                    rec.SgRow++;
                }
            }

            RowList.Insert(sgRow, new RowRec { FrmNo = frmNo, SgRow = sgRow });
        }

        public void AddStaticRowRec(int frmNo, int sgRow)
        {
            Log.Debug("  Adding Static RowRec. FrameNo= {FrmNo} SgRow= {SgRow}", frmNo, sgRow);
            RowList.Add(new RowRec { FrmNo = frmNo, SgRow = sgRow });
        }

        /// <summary>DeleteRowRec: removes the map of a screen row and moves the frame's later rows up.</summary>
        public void DeleteRowRec(int frmNo, int sgRow)
        {
            Log.Debug("  Deleting RowRec. FrameNo= {FrmNo} SgRow= {SgRow}", frmNo, sgRow);
            int index = RowList.FindIndex(rec => rec.FrmNo == frmNo && rec.SgRow == sgRow);
            if (index >= 0)
            {
                RowList.RemoveAt(index);
            }

            foreach (RowRec rec in RowList)
            {
                if (rec.FrmNo == frmNo && rec.SgRow > sgRow)
                {
                    ShiftUp(rec);
                }
            }
        }

        /// <summary>
        /// DelRowRecWithSdRow: removes the map of a store data row and moves the frame's later rows
        /// up. The Pascal read an uninitialized screen row when no map matched; the port then
        /// moves only the rows after the store data row.
        /// </summary>
        public void DelRowRecWithSdRow(int frmNo, int sdRow)
        {
            Log.Debug("  Deleting RowRec with sdrow. FrameNo= {FrmNo} SdRow= {SdRow}", frmNo, sdRow);
            int removedSgRow = int.MaxValue;
            int index = RowList.FindIndex(rec => rec.FrmNo == frmNo && rec.SdRow == sdRow);
            if (index >= 0)
            {
                removedSgRow = RowList[index].SgRow;
                RowList.RemoveAt(index);
            }

            foreach (RowRec rec in RowList)
            {
                if (rec.FrmNo == frmNo && (rec.SdRow > sdRow || rec.SgRow > removedSgRow))
                {
                    ShiftUp(rec);
                }
            }
        }

        private static void ShiftUp(RowRec rec)
        {
            rec.SgRow--;
            if (rec.PgRow > 0)
            {
                rec.PgRow--;
            }

            if (rec.SdRow > 0)
            {
                rec.SdRow--;
            }
        }

        /// <summary>SetRowRec: sets the page, store data and parent rows of a screen row (adding a map when none).</summary>
        public void SetRowRec(int frmNo, int sgRow, int pgRow, int sdRow, int pPgRow)
        {
            Log.Debug("  Setting RowRec. FrameNo= {FrmNo} SgRow= {SgRow} PgRow= {PgRow} SdRow= {SdRow} PPgRow= {PPgRow}", frmNo, sgRow, pgRow, sdRow, pPgRow);
            int p = GetRowIndex(frmNo, sgRow);
            RowRec rec;
            if (p == -1)
            {
                // The Pascal left FrmNo and SgRow of a new map uninitialized; the port sets them to 0.
                rec = new RowRec();
                RowList.Add(rec);
            }
            else
            {
                rec = RowList[p];
            }

            rec.PgRow = pgRow;
            rec.SdRow = sdRow;
            rec.PPgRow = pPgRow;
        }

        public int GetRowIndex(int frmNo, int sgRow) => RowList.FindIndex(rec => rec.FrmNo == frmNo && rec.SgRow == sgRow);

        public int Sg2Pg(int frmNo, int sgRow) => RowList.FirstOrDefault(rec => rec.FrmNo == frmNo && rec.SgRow == sgRow)?.PgRow ?? -1;
        public int Pg2Sg(int frmNo, int pgRow) => RowList.FirstOrDefault(rec => rec.FrmNo == frmNo && rec.PgRow == pgRow)?.SgRow ?? -1;
        public int Pg2Sd(int frmNo, int pgRow) => RowList.FirstOrDefault(rec => rec.FrmNo == frmNo && rec.PgRow == pgRow)?.SdRow ?? -1;
        public int Sg2Sd(int frmNo, int sgRow) => RowList.FirstOrDefault(rec => rec.FrmNo == frmNo && rec.SgRow == sgRow)?.SdRow ?? -1;
        public int Sd2Sg(int frmNo, int sdRow) => RowList.FirstOrDefault(rec => rec.FrmNo == frmNo && rec.SdRow == sdRow)?.SgRow ?? -1;
        public int Sd2Pg(int frmNo, int sdRow) => RowList.FirstOrDefault(rec => rec.FrmNo == frmNo && rec.SdRow == sdRow)?.PgRow ?? -1;

        public int PrPg2Sd(int frmNo, int pPgRow, int pgRow) =>
            RowList.FirstOrDefault(rec => rec.FrmNo == frmNo && rec.PPgRow == pPgRow && rec.PgRow == pgRow)?.SdRow ?? -1;

        /// <summary>GetSubRowCount: the maps of a frame under a parent page row.</summary>
        public int GetSubRowCount(int frmNo, int pPgRow) => RowList.Count(rec => rec.FrmNo == frmNo && rec.PPgRow == pPgRow);

        /// <summary>DeleteRowList: removes every map of a frame.</summary>
        public void DeleteRowList(int frmNo) => RowList.RemoveAll(rec => rec.FrmNo == frmNo);
    }
}
