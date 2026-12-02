using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.Linq;
using System.Text;
using System.Threading.Tasks;
using Serilog;
using static AxPeg.Services.Peg.PegLegacy;

namespace AxPeg.Services.Storage
{
    /// <summary>
    /// Load routines of TStoreData: LoadTrans, LoadTransForWeb, LoadChildTrans and the queries
    /// behind them. Each table is read with one query into a cursor (the Pascal DQLoad) and its
    /// rows are submitted into FieldList with SetFieldValue.
    /// </summary>
    public sealed partial class StoreData
    {
        /// <summary>Delphi's zero date (TDateTime 0), what AsDateTime returns for a null column.</summary>
        private static readonly DateTime DelphiZeroDate = new(1899, 12, 30);

        // ---- LoadTrans ----------------------------------------------------------------------

        /// <summary>
        /// LoadTrans: loads a saved transaction into FieldList. Table by table, every row becomes
        /// one record per field, its record id goes into RecordIdList, and popup rows get their
        /// parent row. Fields without a table are then filled per row ('old' fields copy the
        /// loaded value), FieldList is sorted for load, and amendment and PEG state are read.
        /// </summary>
        public async Task LoadTransAsync(double recordId)
        {
            AttachmentFiles = string.Empty;
            GridDcAttach = false;
            Log.Debug(">>Loading transaction {TransType} record {RecordId}", TransType, FloatToStr(recordId));
            ClearFieldList();
            RowCountList.Clear();
            ParentControl = 0;
            for (int x = 0; x < StructDef.Frames.Count; x++)
            {
                RowCountList.Add(0);
            }

            PrimaryTableId = recordId;
            RecId = recordId;
            TableName = string.Empty;
            FirstTableName = string.Empty;
            RecordIdList.Clear();
            EntryDocLoaded = false;
            Cancelled = false;
            CancelledTrans = false;
            CancelRemarks = string.Empty;
            Deleted = false;
            _dbTypeForLoad = await DbTypeAsync();

            StructDef.SortFldsLoad();
            try
            {
                await LoadTablesAsync();
                AddMissingFrameRecordIds(RowCount);
            }
            finally
            {
                // The Pascal restored the definition order only after a successful load, so a
                // failed load left the fields sorted for the next call on the same object.
                StructDef.SortFldsDefault();
            }

            Log.Debug("Loading no-save fields");
            LoadNotSavedFields();
            SortForLoad();
            await AfterLoadAsync();
        }

        private async Task LoadTablesAsync()
        {
            List<StructField> flds = StructDef.Flds;
            bool InTable(int index) =>
                index < flds.Count && flds[index].TableName == TableName && flds[index].DataType != "i";

            int i = 0;
            while (i < flds.Count)
            {
                if (flds[i].TableName == string.Empty || flds[i].DataType == "i")
                {
                    i++;
                    continue;
                }

                StructField fld = flds[i];
                TableName = fld.TableName;
                if (FirstTableName == string.Empty)
                {
                    FirstTableName = TableName;
                }

                int bk = i;
                LoadCursor dq = await LoadIntoDataSetAsync(i);
                int priorPr = 0;
                EntryDocLoaded = EntryDocLoaded || !dq.IsEmpty;
                ReadFirstTableState(dq);

                int rowNo = 1;
                if (dq.Eof)
                {
                    while (InTable(i))
                    {
                        fld = flds[i];
                        if (RowCountList.Count < fld.FrameNo)
                        {
                            RowCountList.Add(0);
                        }
                        else if (RowCountList[fld.FrameNo - 1] < 0)
                        {
                            RowCountList[fld.FrameNo - 1] = 0;
                        }

                        i++;
                    }
                }

                int rcount = 0;
                bool pRowDefined = dq.HasColumn("parentrow");
                while (!dq.Eof)
                {
                    i = bk;
                    fld = flds[i];
                    AddLoadedRecordId(fld.FrameNo, rowNo, dq);
                    rcount++;
                    while (InTable(i))
                    {
                        fld = flds[i];
                        if (RowCountList.Count < fld.FrameNo)
                        {
                            RowCountList.Add(rcount);
                        }
                        else if (RowCountList[fld.FrameNo - 1] < rcount)
                        {
                            RowCountList[fld.FrameNo - 1] = rcount;
                        }

                        priorPr = await SubmitLoadedValueAsync(fld, rowNo, dq, pRowDefined, priorPr, passField: true);
                        i++;
                    }

                    dq.Next();
                    rowNo++;
                }
            }
        }

        /// <summary>The approval, child document and child record id read from the first table's first row.</summary>
        private void ReadFirstTableState(LoadCursor dq)
        {
            if (ChildTrans && TableName == FirstTableName)
            {
                RecId = AsFloat(dq.Value(TableName + "Id"));
            }

            if (TableName != FirstTableName)
            {
                return;
            }

            if (ApprovalDefined)
            {
                Approval = AsInteger(dq.Value("Approval"));
                ApprovalStatus = AsString(dq.Value("ApprovalStatus"));
                MaxApproved = AsInteger(dq.Value("MaxApproved"));
            }

            ChildDoc = AsFloat(dq.Value("SourceId")) > 0 ? "T" : "F";
        }

        private void AddLoadedRecordId(int frameNo, int rowNo, LoadCursor dq)
        {
            string id = AsString(dq.Value(TableName + "id"));
            RecordIdList.Add(Pad(frameNo.ToString(CultureInfo.InvariantCulture), 3)
                + Pad(rowNo.ToString(CultureInfo.InvariantCulture), 5)
                + Pad(id, Settings.MaxRecId) + TableName);
            Log.Debug("Loading from {Id} into frame {FrameNo}, row {RowNo}", id, frameNo, rowNo);
        }

        /// <summary>
        /// The body shared by LoadTrans and LoadTransForWeb for one field of one row: reads the
        /// value (a source key reads the referenced table), submits it and sets the parent row of
        /// popup rows. Returns the new prior parent row.
        /// </summary>
        private async Task<int> SubmitLoadedValueAsync(StructField fld, int rowNo, LoadCursor dq, bool pRowDefined, int priorPr, bool passField)
        {
            string value;
            double id;
            if (fld.SourceKey)
            {
                value = await GetValueFromTableAsync(fld, rowNo, dq);
                id = AsFloat(dq.Value(fld.FieldName));
            }
            else
            {
                object? raw = dq.Value(fld.FieldName);
                if (fld.DataType == "n")
                {
                    double number = AsFloat(raw);
                    value = fld.Dec == 0
                        ? FloatToStr(number)
                        : number.ToString("0.######################", CultureInfo.InvariantCulture);
                }
                else if (fld.CustType == "Timestamp")
                {
                    value = FormatDelphiDateTime("dd/mm/yyyy hh:nn:ss", AsDateTime(raw));
                }
                else
                {
                    value = AsString(raw);
                }

                id = 0;
            }

            FieldOrder = fld.OrderNo;
            if (fld.FieldName.ToLowerInvariant() == "axp_attach" && value != string.Empty)
            {
                GridDcAttach = true;
                AttachmentFiles = "trans data loaded";
            }

            SetFieldValue(fld.FieldName, fld.DataType, fld.TableName, value, value, rowNo, id, id, fld.FrameNo,
                AsFloat(dq.Value(TableName + "id")), fld.SourceKey, string.Empty, passField ? fld : null);

            if (pRowDefined)
            {
                int k = GetFieldIndex(fld.FieldName, rowNo);
                FieldList[k].ParentRowNo = AsInteger(dq.Value("parentrow"));
                return priorPr;
            }

            int f = SubFrames.FindIndex(frame => string.Equals(frame, fld.FrameNo.ToString(CultureInfo.InvariantCulture), StringComparison.OrdinalIgnoreCase));
            if (f == -1)
            {
                return priorPr;
            }

            int pr = GetParentRowNo(int.Parse(SubFramesParent[f].Trim(), CultureInfo.InvariantCulture), AsFloat(dq.Value("ParentRecordid")));
            if (pr < priorPr)
            {
                throw new StoreDataException("Improper RowOrder in Sub form, Frame No " + SubFrames[f]);
            }

            SetParentRowNo(fld.FieldName, rowNo, pr);
            return pr;
        }

        /// <summary>
        /// The end of LoadTrans and LoadTransForWeb: frames with no record id get one (the
        /// frame's own first row, or the first row of another frame on the same table), and
        /// frames with rows are marked HasDataRows.
        /// </summary>
        private void AddMissingFrameRecordIds(Func<int, int> rowCount)
        {
            foreach (StructFrame frame in StructDef.Frames)
            {
                double id = GetParentDocId(frame.FrameNo, 1);
                if (id == 0)
                {
                    id = GetRecordId(frame.FrameNo, 1);
                    if (id == 0)
                    {
                        id = GetTableId(frame.TableName);
                    }

                    RecordIdList.Add(Pad(frame.FrameNo.ToString(CultureInfo.InvariantCulture), 3) + Pad("1", 5)
                        + Pad(FloatToStr(id), Settings.MaxRecId) + frame.TableName);
                }

                if (rowCount(frame.FrameNo) > 0)
                {
                    frame.HasDataRows = true;
                }
            }
        }

        private async Task AfterLoadAsync()
        {
            FieldOrder = 0;
            LastSavedRecordId = RecId;
            PrimaryTableId = RecId;

            if (LastSavedRecordId > 0 && StructDef.IsAmendmentEnabled)
            {
                Log.Debug("LoadTrans/ LoadAmendment data starts");
                await FetchAmendForLoadDataAsync();
                Log.Debug("LoadTrans/ LoadAmendment data ends.");
            }

            if (StructDef.IsPegAttached)
            {
                AxPegReadOnlyTrans = await IsPegTaskInitiatedAsync();
            }
        }

        /// <summary>GetTableId: the first-row record id of the first frame on this table that has one.</summary>
        public double GetTableId(string tblName)
        {
            double result = 0;
            foreach (StructFrame frame in StructDef.Frames)
            {
                if (frame.TableName == tblName)
                {
                    result = GetParentDocId(frame.FrameNo, 1);
                    if (result > 0)
                    {
                        break;
                    }
                }
            }

            return result;
        }

        // ---- LoadIntoDataSet ----------------------------------------------------------------

        /// <summary>LoadIntoDataSet: reads the table of the field at index i, with every field of that table.</summary>
        private async Task<LoadCursor> LoadIntoDataSetAsync(int i)
        {
            List<StructField> flds = StructDef.Flds;
            StructField fld = flds[i];
            (string select, string from, string where, string order) = BuildLoadQuery(fld.FrameNo);

            bool asGrid = false;
            while (i < flds.Count && flds[i].TableName == TableName && flds[i].DataType != "i")
            {
                select += SelectColumn(flds[i]);
                asGrid = flds[i].AsGrid;
                i++;
            }

            (select, order) = AddRowOrder(select, order, asGrid);
            return await OpenLoadAsync(select, from, where, order);
        }

        /// <summary>
        /// LoadIntoDataSetForWeb: reads the table of a frame with every field of that table,
        /// from the frame's first field to the end of the definition.
        /// </summary>
        private async Task<LoadCursor> LoadIntoDataSetForWebAsync(StructFrame frm)
        {
            List<StructField> flds = StructDef.Flds;
            (string select, string from, string where, string order) = BuildLoadQuery(frm.FrameNo);

            bool asGrid = false;
            bool fldFound = false;
            int i = frm.StartIndex;
            if (i >= 0)
            {
                while (i < flds.Count)
                {
                    if (flds[i].TableName == TableName && flds[i].DataType != "i")
                    {
                        select += SelectColumn(flds[i]);
                        fldFound = true;
                        asGrid = flds[i].AsGrid;
                    }

                    i++;
                }
            }

            (select, order) = AddRowOrder(select, order, asGrid && fldFound);
            return await OpenLoadAsync(select, from, where, order);
        }

        /// <summary>The select, from, where and order parts LoadIntoDataSet builds before the field columns.</summary>
        private (string Select, string From, string Where, string Order) BuildLoadQuery(int frameNo)
        {
            char alias = 'a';
            string order = string.Empty;
            MasterTableName = PrimaryTableName;
            int sfn = SubFrames.FindIndex(frame => string.Equals(frame, frameNo.ToString(CultureInfo.InvariantCulture), StringComparison.OrdinalIgnoreCase));

            string select;
            if (TableName == FirstTableName)
            {
                select = "Select a." + TableName + "id, a.SourceId ";
                if (IsMapNameDefined) select += ", a.mapname ";
                if (IsCancelDefined) select += ", a.cancel, a.cancelremarks ";
                if (ApprovalDefined) select += ", a.Approval, a.ApprovalStatus, a.MaxApproved";
                if (IsCreatedOnDefined) select += ", a.CreatedOn, a.CreatedBy ";
                if (IsModifiedOnDefined) select += ", a.ModifiedOn ";
                if (IsUserNameDefined) select += ", a.UserName ";
                if (IsSiteNoDefined) select += ", a.SiteNo ";
            }
            else
            {
                select = "Select a." + TableName + "id";
            }

            if (sfn != -1)
            {
                // ParentRowDefined[sfn+1]: a frame past the end of the string reads as not 't'.
                if (sfn < ParentRowDefined.Length && ParentRowDefined[sfn] == 't')
                {
                    select += ", a.ParentRow";
                    order = " order by a.ParentRow";
                }
                else
                {
                    select += ", a.ParentRecordId";
                }
            }

            bool access = _dbTypeForLoad == "access";
            string from;
            string where;
            if (MasterTableName == string.Empty || MasterTableName == FirstTableName)
            {
                from = access
                    ? " from " + (CompanyName + "\"" + TableName + "\"").ToUpperInvariant() + " as " + alias
                    : " from " + (CompanyName + TableName).ToUpperInvariant() + " " + alias;
                where = ChildTrans && TableName == FirstTableName
                    ? " where a.SourceId = " + FloatToStr(PrimaryTableId) + " and a.mapname = " + Q(MapName)
                    : " where a." + FirstTableName + "id = " + FloatToStr(RecId);
            }
            else
            {
                from = access
                    ? " from " + (CompanyName + "\"" + TableName + "\"").ToUpperInvariant() + " as " + alias + ", "
                    : " from " + (CompanyName + TableName).ToUpperInvariant() + " " + alias + ", ";
                alias++;
                from += (CompanyName + MasterTableName).ToUpperInvariant() + " " + alias;
                where = " where b." + FirstTableName + "id = " + FloatToStr(RecId)
                    + " and a." + MasterTableName + "id = b." + MasterTableName + "id";
            }

            return (select, from, where, order);
        }

        private string SelectColumn(StructField field) =>
            Settings.MsDbVerNo == "Above 2012" && field.DataType == "t"
                ? ", cast(a." + field.FieldName + " as " + Settings.MsSqlUnicodeChar + "text) as " + field.FieldName
                : ", a." + field.FieldName;

        /// <summary>Grid tables read their row column and are ordered by it.</summary>
        private (string Select, string Order) AddRowOrder(string select, string order, bool asGrid)
        {
            string rowColumn = TableName.ToLowerInvariant() + "row";
            if (asGrid && !select.ToLowerInvariant().Contains(rowColumn, StringComparison.Ordinal)
                && TableName.ToLowerInvariant() != PrimaryTableName.ToLowerInvariant())
            {
                select += ",a." + TableName + "row";
            }

            if (select.ToLowerInvariant().Contains(rowColumn, StringComparison.Ordinal))
            {
                order = order == string.Empty ? " Order by " + rowColumn : order + ", " + rowColumn;
            }

            return (select, order);
        }

        /// <summary>
        /// Opens the load query and reads the first table's header columns (cancel, map name,
        /// source id, created/modified stamps, user and site) from its first row.
        /// </summary>
        private async Task<LoadCursor> OpenLoadAsync(string select, string from, string where, string order)
        {
            string sql = select + from + where + order;
            LoadCursor dq;
            try
            {
                Log.Debug("PEG SQL: {Sql}", sql);
                dq = new LoadCursor(await _db.ExecuteQueryAsync(sql));
                if (TableName == FirstTableName)
                {
                    if (IsCancelDefined)
                    {
                        Cancelled = AsBoolean(dq.Value("cancel"));
                        CancelRemarks = AsString(dq.Value("cancelremarks"));
                        CancelledTrans = Cancelled;
                    }

                    if (IsMapNameDefined)
                    {
                        MapName = AsString(dq.Value("MapName"));
                    }

                    SourceId = AsFloat(dq.Value("Sourceid"));
                    if (IsCreatedOnDefined)
                    {
                        CreatedOn = DateTimeToStr(AsDateTime(dq.Value("CreatedOn")));
                        CreatedBy = AsString(dq.Value("CreatedBy"));
                    }

                    if (IsUserNameDefined)
                    {
                        SUserName = AsString(dq.Value("UserName"));
                    }

                    if (IsSiteNoDefined)
                    {
                        SSiteNo = AsString(dq.Value("SiteNo"));
                    }

                    if (IsModifiedOnDefined)
                    {
                        SModifiedOn = DateTimeToStr(AsDateTime(dq.Value("ModifiedOn")));
                    }
                }

                if (ParentControl == 0 && dq.HasColumn("axp_parentcontrol"))
                {
                    ParentControl = AsInteger(dq.Value("axp_parentcontrol"));
                }
            }
            catch (Exception e)
            {
                Log.Error(e, "\\uStoreData\\LoadIntoDataSet - {Message}", e.Message);
                throw new StoreDataException("Unable to load. SQL : " + sql, e);
            }

            if (TableName.ToLowerInvariant() == PrimaryTableName.ToLowerInvariant() && dq.IsEmpty && !ChildTrans)
            {
                throw new StoreDataException("Data stored in " + TableName + " is improper. Cannot load transaction");
            }

            return dq;
        }

        /// <summary>connection.dbtype, read once per load for the Access quoting branch.</summary>
        private string _dbTypeForLoad = string.Empty;

        // ---- GetValueFromTable --------------------------------------------------------------

        /// <summary>
        /// GetValueFromTable: the display value of a source-key field, read from its source table
        /// by the stored id. When the field's company field (CField) has a value, the source
        /// table is read from that schema.
        /// </summary>
        private async Task<string> GetValueFromTableAsync(StructField fld, int rowNo, LoadCursor dq)
        {
            string sf = fld.SourceField.ToUpperInvariant();
            string st = fld.SourceTable.ToUpperInvariant();
            int cPos = st.IndexOf('.');
            string tst = cPos >= 0 ? st.Substring(cPos + 1) : st;

            int k = GetFieldIndex(fld.CField, rowNo);
            if (k == -1)
            {
                k = GetFieldIndex(fld.CField, 1);
            }

            string est = k == -1 ? st : FieldList[k].Value.Trim() + "." + st;
            string idText = AsString(dq.Value(fld.FieldName));
            string sql = _dbTypeForLoad == "access"
                ? "Select " + sf + " from \"" + est + "\" Where " + tst + "id = " + idText
                : "Select " + sf + " from " + est + " Where " + tst + "id = " + idText;

            DataTable? table;
            try
            {
                // The schema comes from a field value and the id from a stored column, so both
                // are checked before they are concatenated into SQL (intentional parity deviation).
                if (k != -1)
                {
                    Ident(FieldList[k].Value.Trim());
                }

                Num(idText);
                Log.Debug("PEG SQL: {Sql}", sql);
                table = await _db.ExecuteQueryAsync(sql);
            }
            catch (Exception e)
            {
                Log.Error(e, "\\uStoreData\\GetValueFromTable - {Message}", e.Message);
                throw new StoreDataException("Unable to load. SQL : Select " + sf + " from " + est + " Where " + tst + "id = " + idText, e);
            }

            return table == null || table.Rows.Count == 0 || table.Columns.Count == 0
                ? string.Empty
                : AsString(table.Rows[0][0]);
        }

        // ---- LoadNotSavedFields -------------------------------------------------------------

        /// <summary>
        /// LoadNotSavedFields: fields without a table get one record per loaded row of their
        /// frame. An 'old' field ('oldxxx') takes the loaded value of field 'xxx'; the rest are
        /// empty. Popup rows get the parent row of the frame's loaded rows.
        /// </summary>
        public void LoadNotSavedFields()
        {
            List<StructField> flds = StructDef.Flds;
            for (int x = 0; x < flds.Count; x++)
            {
                if (flds[x].TableName.Trim() != string.Empty)
                {
                    continue;
                }

                StructField fld = flds[x];
                FieldOrder = fld.OrderNo;
                int rows = RowCountList[fld.FrameNo - 1];
                for (int i = 1; i <= rows; i++)
                {
                    string fname = fld.FieldName;
                    string fieldValue = string.Empty;
                    if (Copy(fname, 1, 3).ToLowerInvariant() == "old")
                    {
                        fieldValue = GetFieldValue(Copy(fname, 4, fname.Length), i);
                    }

                    SetFieldValue(fname, fld.DataType, fld.TableName, fieldValue, fieldValue, i, 0, 0, fld.FrameNo, 0,
                        fld.SourceKey, string.Empty, fld);

                    int f = SubFrames.FindIndex(frame => string.Equals(frame, fld.FrameNo.ToString(CultureInfo.InvariantCulture), StringComparison.OrdinalIgnoreCase));
                    if (f != -1)
                    {
                        SetParentRowNo(fld.FieldName, i, GetPRow(fld.FrameNo, i));
                    }
                }
            }
        }

        // ---- LoadTransForWeb ----------------------------------------------------------------

        /// <summary>
        /// LoadTransForWeb: LoadTrans for the web client. It reads frame by frame (each table
        /// once), takes every returned column that is a field of the frame's table, and records
        /// frames with calculated or component fields in NoSaveFldDcs. Unlike LoadTrans it does
        /// not reset RowCountList, fill no-save fields or sort FieldList.
        /// </summary>
        public async Task LoadTransForWebAsync(double recordId)
        {
            AttachmentFiles = string.Empty;
            GridDcAttach = false;
            Log.Debug(">>Loading transaction {TransType} record {RecordId}", TransType, FloatToStr(recordId));
            ClearFieldList();
            ParentControl = 0;
            PrimaryTableId = recordId;
            RecId = recordId;
            TableName = string.Empty;
            FirstTableName = string.Empty;
            RecordIdList.Clear();
            EntryDocLoaded = false;
            Cancelled = false;
            CancelledTrans = false;
            CancelRemarks = string.Empty;
            Deleted = false;
            _dbTypeForLoad = await DbTypeAsync();

            string tnames = string.Empty;
            foreach (StructFrame frm in StructDef.Frames)
            {
                TableName = frm.TableName;
                if (tnames.Contains("," + TableName + ",", StringComparison.Ordinal))
                {
                    continue;
                }

                tnames += ",," + TableName + ",";
                if (FirstTableName == string.Empty)
                {
                    FirstTableName = TableName;
                }

                LoadCursor dq = await LoadIntoDataSetForWebAsync(frm);
                int priorPr = 0;
                ReadFirstTableState(dq);

                int rowNo = 1;
                bool pRowDefined = dq.HasColumn("parentrow");
                while (!dq.Eof)
                {
                    AddLoadedRecordId(frm.FrameNo, rowNo, dq);
                    foreach (string column in dq.ColumnNames)
                    {
                        StructField? fld = StructDef.GetField(column);
                        if (fld == null || fld.TableName == string.Empty || frm.TableName != fld.TableName)
                        {
                            continue;
                        }

                        if ((fld.ModeOfEntry == "calculate" && fld.CExp != string.Empty) || fld.ComponentType != string.Empty)
                        {
                            string dcNo = fld.FrameNo.ToString(CultureInfo.InvariantCulture);
                            NoSaveFldDcs ??= new List<string>();
                            if (!NoSaveFldDcs.Any(dc => string.Equals(dc, dcNo, StringComparison.OrdinalIgnoreCase)))
                            {
                                NoSaveFldDcs.Add(dcNo);
                            }
                        }

                        priorPr = await SubmitLoadedValueAsync(fld, rowNo, dq, pRowDefined, priorPr, passField: false);
                    }

                    dq.Next();
                    rowNo++;
                }
            }

            AddMissingFrameRecordIds(RowCountForWeb);
            Log.Debug("Loading no-save fields");
            await AfterLoadAsync();
        }

        /// <summary>RowCountForWeb: 1 when any field of the frame has a live record, else 0.</summary>
        public int RowCountForWeb(int frameNo)
        {
            StructFrame fm = StructDef.GetFrame(frameNo);
            if (fm.FieldCount == 0)
            {
                return 0;
            }

            for (int i = fm.StartIndex; i <= fm.StartIndex + fm.FieldCount - 1; i++)
            {
                StructField field = StructDef.Flds[i];
                if (field.DataRows.Count > 0 && field.DataRows.Any(k => FieldList[k].RowNo > -1))
                {
                    return 1;
                }
            }

            return 0;
        }

        // ---- Child transactions and tracking ------------------------------------------------

        /// <summary>LoadChildTrans: loads the child transaction a map created from a source record.</summary>
        public async Task LoadChildTransAsync(string mapName, double sourceId)
        {
            MapName = mapName;
            SourceId = sourceId;
            PublicSourceId = SourceId;
            await LoadTransAsync(SourceId);
            MapName = string.Empty;
            SourceId = 0;
            MapParentRecordId = 0;
            ChildDoc = "F";
        }

        /// <summary>LoadTrackDetails: the tracked fields of the transaction (TRACKFIELDS), when TrackChanges is on.</summary>
        public async Task LoadTrackDetailsAsync()
        {
            TrackFieldsList = new List<string>();
            if (!TrackChanges)
            {
                return;
            }

            List<DataRow> rows = await QueryAsync(
                "Select * from TRACKFIELDS where " + Settings.SqlLower + "(transid)=" + QL(TransType));
            foreach (DataRow row in rows)
            {
                TrackFieldsList.Add(AsString(row["fieldname"]).ToLowerInvariant());
            }
        }

        // ---- PEG hooks used by the load -----------------------------------------------------

        private async Task FetchAmendForLoadDataAsync()
        {
            Log.Debug("Storedata/Executing FetchAmendForLoadData...");
            if (FetchAmendForLoadDataHook == null)
            {
                Log.Debug("Storedata/FetchAmendForLoadData/ AxPEG is not assigned.");
                return;
            }

            await FetchAmendForLoadDataHook(this);
        }

        private async Task<bool> IsPegTaskInitiatedAsync()
        {
            if (IsPegTaskInitiatedHook == null)
            {
                Log.Debug("Storedata/IsPegTaskInitiated/ AxPEG is not assigned.");
                return false;
            }

            return await IsPegTaskInitiatedHook(this);
        }

        // ---- TField conversions -------------------------------------------------------------

        /// <summary>TField.AsString: null is '', numbers as FloatToStr, dates as DateTimeToStr.</summary>
        private string AsString(object? value) => value switch
        {
            null or DBNull => string.Empty,
            string text => text,
            DateTime date => DateTimeToStr(date),
            bool flag => flag ? "True" : "False",
            double or float or decimal => FloatToStr(Convert.ToDouble(value, CultureInfo.InvariantCulture)),
            IFormattable formattable => formattable.ToString(null, CultureInfo.InvariantCulture),
            _ => value.ToString() ?? string.Empty,
        };

        /// <summary>TField.AsFloat: null and '' are 0.</summary>
        private static double AsFloat(object? value) => value switch
        {
            null or DBNull => 0,
            string text => text.Trim() == string.Empty ? 0 : double.Parse(text, NumberStyles.Float, CultureInfo.InvariantCulture),
            bool flag => flag ? 1 : 0,
            _ => Convert.ToDouble(value, CultureInfo.InvariantCulture),
        };

        private static int AsInteger(object? value) => (int)Math.Round(AsFloat(value), MidpointRounding.ToEven);

        /// <summary>TField.AsBoolean: text starting with T or Y is true; numbers are true when not 0.</summary>
        private static bool AsBoolean(object? value) => value switch
        {
            null or DBNull => false,
            bool flag => flag,
            string text => text.Length > 0 && "TtYy".Contains(text[0]),
            _ => AsFloat(value) != 0,
        };

        /// <summary>TField.AsDateTime: null is Delphi's zero date.</summary>
        private DateTime AsDateTime(object? value) => value switch
        {
            null or DBNull => DelphiZeroDate,
            DateTime date => date,
            string text => text.Trim() == string.Empty ? DelphiZeroDate : StrToDateTime(text, Settings.ShortDateFormat, Settings.DateSeparator),
            _ => DelphiZeroDate.AddDays(AsFloat(value)),
        };

        /// <summary>DateTimeToStr: the short date, then ' hh:nn:ss' unless the time is midnight.</summary>
        private string DateTimeToStr(DateTime value)
        {
            string date = FormatDelphiDateTime(Settings.ShortDateFormat, value);
            return value.TimeOfDay == TimeSpan.Zero ? date : date + " " + FormatDelphiDateTime("hh:nn:ss", value);
        }

        /// <summary>
        /// FormatDateTime for the Delphi specifiers the store data uses: d, dd, m, mm, yy, yyyy,
        /// h, hh, n, nn, s, ss, zzz; '/' is the session date separator. Hours are 24-hour.
        /// </summary>
        private string FormatDelphiDateTime(string format, DateTime value)
        {
            var result = new StringBuilder();
            int i = 0;
            while (i < format.Length)
            {
                char c = char.ToLowerInvariant(format[i]);
                int run = 1;
                while (i + run < format.Length && char.ToLowerInvariant(format[i + run]) == c)
                {
                    run++;
                }

                switch (c)
                {
                    case 'd': result.Append(run >= 2 ? value.Day.ToString("00", CultureInfo.InvariantCulture) : value.Day.ToString(CultureInfo.InvariantCulture)); break;
                    case 'm': result.Append(run >= 2 ? value.Month.ToString("00", CultureInfo.InvariantCulture) : value.Month.ToString(CultureInfo.InvariantCulture)); break;
                    case 'y': result.Append(run >= 3 ? value.Year.ToString("0000", CultureInfo.InvariantCulture) : (value.Year % 100).ToString("00", CultureInfo.InvariantCulture)); break;
                    case 'h': result.Append(run >= 2 ? value.Hour.ToString("00", CultureInfo.InvariantCulture) : value.Hour.ToString(CultureInfo.InvariantCulture)); break;
                    case 'n': result.Append(run >= 2 ? value.Minute.ToString("00", CultureInfo.InvariantCulture) : value.Minute.ToString(CultureInfo.InvariantCulture)); break;
                    case 's': result.Append(run >= 2 ? value.Second.ToString("00", CultureInfo.InvariantCulture) : value.Second.ToString(CultureInfo.InvariantCulture)); break;
                    case 'z': result.Append(value.Millisecond.ToString("000", CultureInfo.InvariantCulture)); break;
                    case '/': result.Append(Settings.DateSeparator, run); break;
                    default: result.Append(format, i, run); break;
                }

                i += run;
            }

            return result.ToString();
        }

        /// <summary>DQLoad: the rows of one load query with a current-row position.</summary>
        private sealed class LoadCursor
        {
            private readonly DataTable? _table;
            private int _position;

            public LoadCursor(DataTable? table) => _table = table;

            public bool IsEmpty => _table == null || _table.Rows.Count == 0;
            public bool Eof => _table == null || _position >= _table.Rows.Count;
            public IEnumerable<string> ColumnNames => _table == null ? Enumerable.Empty<string>() : _table.Columns.Cast<DataColumn>().Select(c => c.ColumnName).ToList();

            public bool HasColumn(string name) => _table != null && _table.Columns.Contains(name);

            public void Next() => _position++;

            /// <summary>FieldByName(name) on the current row: null past the last row; a missing column raises.</summary>
            public object? Value(string name)
            {
                if (_table == null || !_table.Columns.Contains(name))
                {
                    throw new StoreDataException($"Field '{name}' not found");
                }

                return Eof ? null : _table.Rows[_position][name];
            }
        }
    }
}
