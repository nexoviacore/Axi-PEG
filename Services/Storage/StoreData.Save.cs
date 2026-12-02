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
    /// Save routines of TStoreData: StoreTrans and the row writes behind it, deleted rows,
    /// tree links and image tables. Rows are written through ModTable, the port of the Pascal
    /// modtable cursor (Edit or Append, Submit, Post).
    /// </summary>
    public sealed partial class StoreData
    {
        // ---- Save state (Pascal public fields the form runtime sets) -------------------------

        /// <summary>username: the session user.</summary>
        public string UserName { get; set; } = string.Empty;

        /// <summary>ApprovalNo: the approval level of the user saving.</summary>
        public int ApprovalNo { get; set; }

        /// <summary>DataValidate: check approval, the save control field and export state before saving.</summary>
        public bool DataValidate { get; set; }

        /// <summary>ControlField: a field whose value must be 't' to save; any other value is the error message.</summary>
        public string ControlField { get; set; } = string.Empty;

        /// <summary>timezone_diff: days added to client dates and the server time (TDateTime arithmetic).</summary>
        public double TimeZoneDiff { get; set; }

        /// <summary>ModifiedOn: a modified-on value set by the caller; when set it is stored instead of the server time.</summary>
        public string ModifiedOn { get; set; } = string.Empty;

        public bool DetailStruct { get; set; }
        public string DetailTableName { get; set; } = string.Empty;
        public double MasterRecord { get; set; }
        public double SecondaryRecord { get; set; }
        public bool HasWorkflow { get; set; }
        public bool IsFromAdx { get; set; }
        public double SourcePrimaryId { get; set; }

        /// <summary>imgPath: the folder of uploaded image files.</summary>
        public string ImgPath { get; set; } = string.Empty;

        /// <summary>AxpImagePath: images are kept as files under this path, not in image tables.</summary>
        public string AxpImagePath { get; set; } = string.Empty;

        /// <summary>The record id the current row is written with.</summary>
        public double NewRecId { get; private set; }

        /// <summary>IsInsertToOutbound: set from the outbound definition (outbound group).</summary>
        public bool IsInsertToOutbound { get; set; }

        public string ToSites { get; set; } = string.Empty;

        public List<string> StatusIdFieldList { get; } = new();
        public List<string> StatusFlagFieldList { get; } = new();
        public List<string> StatusIdValueList { get; } = new();

        // PEG and amendment state of a save.
        public bool CallFromAcceptAmend { get; set; }
        public bool DoPegApprovalOnSave { get; set; }
        public string PegTaskId { get; set; } = string.Empty;
        public bool DoNotInitPeg { get; set; }
        public bool DoNotInitAmendment { get; set; }
        public bool AxDataAmended { get; set; }
        private bool _callFromStoreTrans;

        /// <summary>SDEvaluateExpr: evaluates an expression in the form's parser (Axp_ProcessHold).</summary>
        public Func<string, string>? SDEvaluateExpr { get; set; }

        /// <summary>RefreshAutoGen(ModTable, FieldName, NewValue): tells the form a new auto number; a non-empty result is an error.</summary>
        public Func<string, string, string>? RefreshAutoGen { get; set; }

        /// <summary>lm.GetNoOfTrans(transtype, table, idfield): the licence check of a new transaction; null when there is no licence manager.</summary>
        public Func<string, string, string, string>? LicenseNoOfTrans { get; set; }

        /// <summary>axprovider.SaveImage(imgPath, fileName, table, recordId): stores an image file in its image table.</summary>
        public Func<string, string, string, double, Task>? SaveImageHook { get; set; }

        /// <summary>
        /// AxPEG calls made by the save (PEG hooks group). Null means AxPEG is not assigned:
        /// the Pascal then logged it and went on.
        /// </summary>
        public Func<StoreData, Task<bool>>? HasPegActiveTasksHook { get; set; }
        public Func<StoreData, Task>? SaveAmendHook { get; set; }
        public Func<StoreData, Task>? CheckAxProcessDefHook { get; set; }
        public Func<StoreData, string, Task>? CallPegApproveUsingTaskIdHook { get; set; }

        private bool _first;
        private ModTable? _modTable;

        // ---- StoreTrans ---------------------------------------------------------------------

        /// <summary>
        /// StoreTrans: writes FieldList to the tables. Rows are sorted for save (primary table
        /// first), deleted rows and images are removed, then each row is edited or appended
        /// and posted. Auto numbers, map, site, outbound and PEG steps follow.
        /// </summary>
        public async Task StoreTransAsync()
        {
            if (LastSavedRecordId > 0)
            {
                if ((CallFromAcceptAmend && StructDef.IsPegAttached)
                    || (StructDef.IsPegAttached && !StructDef.IsAmendmentEnabled && await HasPegActiveTasksAsync()))
                {
                    DoNotInitPeg = false;
                    DoNotInitAmendment = true;
                }
                else
                {
                    DoNotInitPeg = true;
                    if (DoPegApprovalOnSave)
                    {
                        DoNotInitPeg = true;
                        DoNotInitAmendment = true;
                    }
                }
            }

            _callFromStoreTrans = true;
            DoNotInitPeg = IsProcessOnHold();
            _callFromStoreTrans = false;

            if (!DoNotInitAmendment && LastSavedRecordId > 0 && StructDef.IsAmendmentEnabled)
            {
                Log.Debug("StoreTrans/ calling SaveAmend.");
                await SaveAmendAsync();
                AxDataAmended = true;
                Log.Debug("StoreTrans/ SaveAmend completed.");
                return;
            }

            Log.Debug(">>Writing to tables {TransType}", TransType);
            await SetAutoGenListAsync();
            if (DataValidate)
            {
                ValidateBeforeSave();
            }

            ToSites = string.Empty;
            _first = true;
            DelphiList.QuickSort(FieldList, SortFieldListSave);
            AfterSort();
            TableName = string.Empty;
            MasterTableName = string.Empty;
            int row = 0;
            RecordIdList.Clear();
            ModTable mod = _modTable = new ModTable(this);
            await RemoveDeletedRowsAsync(mod);
            await DeleteImagesAsync();
            CreatedOn = string.Empty;
            CreatedBy = string.Empty;
            SUserName = string.Empty;
            SSiteNo = string.Empty;
            SModifiedOn = string.Empty;

            string fldName = string.Empty;
            for (int i = 0; i < FieldList.Count; i++)
            {
                FieldRec rec = FieldList[i];
                if (rec.TableName == string.Empty || rec.RowNo < 0)
                {
                    continue;
                }

                if (TableName.ToLowerInvariant() != rec.TableName.ToLowerInvariant())
                {
                    if (TableName != string.Empty)
                    {
                        SubmitGridRow(mod, fldName, row);
                        if (mod.Editing || mod.Inserting)
                        {
                            await PostRowAsync(mod);
                        }
                    }

                    TableName = rec.TableName;
                    Log.Debug("Saving to table {TableName}", TableName);
                    row = rec.RowNo;
                    await SaveRowAsync(i, mod);
                    _first = false;
                }
                else if (row != rec.RowNo)
                {
                    SubmitGridRow(mod, fldName, row);
                    if (mod.Inserting || mod.Editing)
                    {
                        await PostRowAsync(mod);
                    }

                    row = rec.RowNo;
                    await SaveRowAsync(i, mod);
                }

                fldName = rec.FieldName;
                await SubmitFieldAsync(i, mod);

                if (GetParentDocId(rec.FrameNo, rec.RowNo) == 0)
                {
                    SetParentDocId(rec.TableName, rec.FrameNo);
                }
            }

            if (mod.Editing || mod.Inserting)
            {
                SubmitGridRow(mod, fldName, row);
                await PostRowAsync(mod);
            }

            foreach (StructFrame frame in StructDef.Frames)
            {
                double rid = GetParentDocId(frame.FrameNo, 1);
                if (rid == 0)
                {
                    rid = GetRecordId(frame.FrameNo, 1);
                    if (rid == 0)
                    {
                        rid = GetTableId(frame.TableName);
                    }

                    RecordIdList.Add(Pad(frame.FrameNo.ToString(CultureInfo.InvariantCulture), 3) + Pad("1", 5)
                        + Pad(FloatToStr(rid), Settings.MaxRecId) + frame.TableName);
                }
            }

            if (MDMap != null && !Cancelled)
            {
                MDMap.Bind(GetFieldData, GetRowCount, NewTrans);
                await MDMap.SubmitAsync(TransType, false);
            }

            if (HasSendToSite)
            {
                await SendToSitesAsync(SendOperation.NewTran);
            }

            if (IsInsertToOutbound && !IsFromAdx)
            {
                await InsertInOutboundTableAsync(TransType, PrimaryTableId);
            }

            ParentControl = 0;
            if (StructDef.IsPegAttached)
            {
                await CheckAxProcessDefAsync();
            }

            if (DoPegApprovalOnSave)
            {
                await CallPegApproveUsingTaskIdAsync(PegTaskId);
            }
        }

        private void ValidateBeforeSave()
        {
            if (Approval > ApprovalNo && ApprovalStatus.ToLowerInvariant() != "e")
            {
                throw new StoreDataException("Transaction has been approved by higher authority. Cannot change");
            }

            if (ControlField != string.Empty)
            {
                Log.Debug("Evaluating save control {ControlField}", ControlField);
                int kf = GetFieldIndex(ControlField, 1);
                if (kf == -1)
                {
                    throw new StoreDataException("Invalid control field");
                }

                if (FieldList[kf].Value.ToLowerInvariant() != "t")
                {
                    throw new StoreDataException(FieldList[kf].Value);
                }
            }

            int k = GetFieldIndex("axp_parentcontrol", 1);
            if (k > -1)
            {
                ParentControl = int.Parse(FieldList[k].Value, CultureInfo.InvariantCulture);
            }

            if (PrimaryTableId > 0 && ParentControl > 0 && !NewTrans && !ChildTrans)
            {
                throw new StoreDataException("Transaction has been exported. Cannot change");
            }
        }

        /// <summary>
        /// Grid rows of tables other than the primary table store their row number in
        /// '&lt;table&gt;row'. The Pascal read AsGrid from the last submitted field and failed when
        /// that name was not a form field; such a row is treated as not a grid row.
        /// </summary>
        private void SubmitGridRow(ModTable mod, string fldName, int row)
        {
            if (TableName.ToLowerInvariant() == PrimaryTableName.ToLowerInvariant())
            {
                return;
            }

            if (StructDef.GetField(fldName)?.AsGrid == true)
            {
                mod.Submit(TableName + "row", row.ToString(CultureInfo.InvariantCulture), 'n');
            }
        }

        private Task PostRowAsync(ModTable mod)
        {
            Log.Debug("Posting record");
            return mod.PostAsync(CheckAutoGenAsync);
        }

        /// <summary>The value one field submits to the row being written.</summary>
        private async Task SubmitFieldAsync(int i, ModTable mod)
        {
            FieldRec rec = FieldList[i];
            if (AutoGenFields.Any(name => SameName(name, rec.FieldName)))
            {
                if (rec.RecordId > 0 || NoAutoGenStr.Contains(";" + rec.FieldName + ";", StringComparison.Ordinal))
                {
                    mod.Submit(rec.FieldName, rec.Fld?.EncryptValue == true ? rec.EncryptValue : rec.Value, 'c');
                }
                else
                {
                    rec.Value = await GetLastNoAsync(rec.FieldName, false);
                    mod.Submit(rec.FieldName, rec.Value, 'c');
                }
            }
            else if (rec.Value == "primaryrecordid")
            {
                mod.Submit(rec.FieldName, FloatToStr(SourcePrimaryId), 'n');
                if (rec.SourceKey)
                {
                    rec.IdValue = SourcePrimaryId;
                }
                else
                {
                    rec.Value = FloatToStr(SourcePrimaryId);
                }
            }
            else if (rec.Value == "sourcerecordid")
            {
                mod.Submit(rec.FieldName, FloatToStr(SourceId), 'n');
                if (rec.SourceKey)
                {
                    rec.IdValue = SourceId;
                }
                else
                {
                    rec.Value = FloatToStr(SourceId);
                }
            }
            else if (rec.Value == "parentrecordid")
            {
                mod.Submit(rec.FieldName, FloatToStr(MapParentRecordId), 'n');
            }
            else if (rec.SourceKey)
            {
                mod.Submit(rec.FieldName, FloatToStr(rec.IdValue), 'n');
            }
            else if (rec.FieldName.ToLowerInvariant() == TableName.ToLowerInvariant() + "row")
            {
                mod.Submit(rec.FieldName, rec.RowNo.ToString(CultureInfo.InvariantCulture), 'n');
            }
            else
            {
                mod.Submit(rec.FieldName, rec.Fld?.EncryptValue == true ? rec.EncryptValue : rec.Value, rec.DataType.Length > 0 ? rec.DataType[0] : 'c');
                string imgFldName = "dc" + rec.FrameNo.ToString(CultureInfo.InvariantCulture).Trim() + "_image";
                if (rec.FieldName.ToLowerInvariant() == imgFldName)
                {
                    await SaveImagesAsync(i);
                }
            }
        }

        // ---- SaveRow and AddRow -------------------------------------------------------------

        /// <summary>
        /// SaveRow: starts writing the row of the record at index i. An existing record is
        /// edited, a new one appended; then the audit, approval, detail, parent and site
        /// columns the table has are submitted.
        /// </summary>
        private async Task SaveRowAsync(int i, ModTable mod)
        {
            FieldRec rec = FieldList[i];
            string table = CompanyName + TableName;
            DataTable xtemp = await _db.ExecuteQueryAsync(
                "select * from " + table + " where " + TableName + "id=" + FloatToStr(rec.RecordId)) ?? new DataTable();
            bool Has(string column) => xtemp.Columns.Contains(column);
            object? XtempValue(string column) => xtemp.Rows.Count == 0 ? null : xtemp.Rows[0][column];
            bool isPrimary = TableName.ToLowerInvariant() == PrimaryTableName.ToLowerInvariant();

            if (rec.RecordId != 0)
            {
                Log.Debug("Modifying Record {RecordId} To store data from Frame {FrameNo}, Row {RowNo} Parent Row {ParentRowNo}",
                    FloatToStr(rec.RecordId), rec.FrameNo, rec.RowNo, rec.ParentRowNo);
                mod.Edit(table, TableName + "id=" + FloatToStr(rec.RecordId));
                if (_first && Has("Approval"))
                {
                    mod.Submit("approval", ApprovalNo.ToString(CultureInfo.InvariantCulture), 'n');
                }

                NewRecId = rec.RecordId;
                if (isPrimary)
                {
                    NewTrans = false;
                }
            }
            else
            {
                int k = GetFieldIndex(TableName + "id", rec.RowNo);
                NewRecId = k == -1 ? 0 : double.Parse(FieldList[k].Value, CultureInfo.InvariantCulture);
                Log.Debug("Adding new record to store data from Frame {FrameNo}, Row {RowNo} Parent Row {ParentRowNo}",
                    rec.FrameNo, rec.RowNo, rec.ParentRowNo);
                await AddRowAsync(mod, xtemp);
                if (isPrimary)
                {
                    NewTrans = true;
                }
            }

            if (!Settings.EvalCopy && NewTrans && isPrimary && LicenseNoOfTrans != null)
            {
                string s = LicenseNoOfTrans(TransType, CompanyName + PrimaryTableName, TableName + "id");
                if (s != string.Empty)
                {
                    throw new StoreDataException(s);
                }
            }

            if (isPrimary)
            {
                PrimaryTableId = NewRecId;
                RecId = NewRecId;
                LastSavedRecordId = NewRecId;
                if (StructDef.TreeTables != string.Empty)
                {
                    await UpdateTreeLinkAsync("add");
                }
            }

            if (MapName != string.Empty && Settings.PostAutoGen)
            {
                UpdateRecIdInAutoGenData(rec.RowNo);
            }

            RecordIdList.Add(Pad(rec.FrameNo.ToString(CultureInfo.InvariantCulture), 3) + Pad(rec.RowNo.ToString(CultureInfo.InvariantCulture), 5)
                + Pad(FloatToStr(NewRecId), Settings.MaxRecId) + rec.TableName);

            if (_first && ApprovalDefined)
            {
                if (ApprovalStatus.ToLowerInvariant() == "e")
                {
                    ApprovalStatus = "W";
                }

                mod.Submit("ApprovalStatus", ApprovalStatus, 'c');
                mod.Submit("maxapproved", MaxApproved.ToString(CultureInfo.InvariantCulture), 'n');
            }

            await SubmitAuditColumnsAsync(rec, mod, Has, XtempValue);

            if (DetailStruct && TableName.ToLowerInvariant() == DetailTableName.ToLowerInvariant())
            {
                if (Has("masterrecord")) mod.Submit("masterrecord", FloatToStr(MasterRecord), 'n');
                if (Has("secondaryrecord")) mod.Submit("secondaryrecord", FloatToStr(SecondaryRecord), 'n');
            }

            if (Has("app_desc") && !HasWorkflow)
            {
                mod.Submit("app_desc", "1", 'c');
                mod.Submit("app_level", "1", 'c');
            }

            if (rec.ParentRowNo != 0)
            {
                StoreParentRecordId(i, mod);
            }

            int kp = GetFieldIndex("parentrecordid", rec.RowNo);
            if (SubFrames.Any(frame => frame == rec.FrameNo.ToString(CultureInfo.InvariantCulture)) && kp != -1 && FieldList[kp].Value != string.Empty)
            {
                mod.Submit("parentrecordid", FieldList[kp].Value, 'n');
            }

            if (Has("parentrow"))
            {
                mod.Submit("parentrow", rec.ParentRowNo.ToString(CultureInfo.InvariantCulture), 'n');
            }

            int ks = GetFieldIndex("Siteno", rec.RowNo);
            string site = ks != -1 ? FieldList[ks].Value : SiteNo.ToString(CultureInfo.InvariantCulture);
            if (Has("SiteNo"))
            {
                mod.Submit("siteno", site, 'n');
                SSiteNo = site;
            }
        }

        /// <summary>CreatedBy, CreatedOn, UserName and ModifiedOn of a saved row.</summary>
        private async Task SubmitAuditColumnsAsync(FieldRec rec, ModTable mod, Func<string, bool> has, Func<string, object?> xtempValue)
        {
            if (has("CreatedBy"))
            {
                if (NewTrans)
                {
                    int k = GetFieldIndex("createdby", rec.RowNo);
                    CreatedBy = k != -1 && FieldList[k].Value != string.Empty ? FieldList[k].Value : UserName;
                    mod.Submit("createdby", CreatedBy, 'c');
                }
                else
                {
                    CreatedBy = AsString(xtempValue("CreatedBy"));
                }
            }

            if (has("CreatedOn"))
            {
                if (NewTrans)
                {
                    int k = GetFieldIndex("CreatedOn", rec.RowNo);
                    if (k != -1 && FieldList[k].Value != string.Empty)
                    {
                        string value = FieldList[k].Value;
                        mod.Submit("CreatedOn", TimeZoneDiff != 0 ? DateTimeToStr(ParseDate(value).AddDays(TimeZoneDiff)) : value, 'd');
                        CreatedOn = value;
                    }
                    else
                    {
                        string s = DateTimeToStr((await GetServerDateTimeAsync()).AddDays(TimeZoneDiff));
                        mod.Submit("createdon", s, 'd');
                        CreatedOn = s;
                    }
                }
                else
                {
                    CreatedOn = AsString(xtempValue("CreatedOn"));
                }
            }

            int ku = GetFieldIndex("UserName", rec.RowNo);
            string user = ku != -1 ? FieldList[ku].Value : UserName;
            if (has("UserName"))
            {
                mod.Submit("username", user, 'c');
                SUserName = user;
            }

            if (has("ModifiedOn"))
            {
                string s;
                if (ModifiedOn != string.Empty)
                {
                    s = TimeZoneDiff != 0 ? DateTimeToStr(ParseDate(ModifiedOn).Date.AddDays(TimeZoneDiff)) : ModifiedOn;
                }
                else
                {
                    int k = GetFieldIndex("ModifiedOn", rec.RowNo);
                    s = k != -1
                        ? (TimeZoneDiff != 0 ? DateTimeToStr(ParseDate(FieldList[k].Value).AddDays(TimeZoneDiff)) : FieldList[k].Value)
                        : DateTimeToStr((await GetServerDateTimeAsync()).AddDays(TimeZoneDiff));
                }

                mod.Submit("modifiedon", s, 'd');
                SModifiedOn = s;
            }
        }

        private DateTime ParseDate(string value) => StrToDateTime(value, Settings.ShortDateFormat, Settings.DateSeparator);

        /// <summary>
        /// AddRow: appends a new row. Integer and float columns start at 0, the record id is
        /// generated when the form did not give one, and the primary id, map and cancel
        /// columns are set.
        /// </summary>
        private async Task AddRowAsync(ModTable mod, DataTable xtemp)
        {
            mod.Append(CompanyName + TableName);
            bool skipZero = await DbTypeAsync() == "postgre" && Settings.Driver == "ado";
            foreach (DataColumn column in xtemp.Columns)
            {
                // ftInteger and ftFloat columns.
                Type type = column.DataType;
                if ((type == typeof(int) || type == typeof(short) || type == typeof(double) || type == typeof(float)) && !skipZero)
                {
                    mod.Submit(column.ColumnName, "0", 'n');
                }
            }

            if (NewRecId == 0)
            {
                NewRecId = double.Parse(await GenIdAsync(), CultureInfo.InvariantCulture);
            }

            mod.Submit(TableName + "id", FloatToStr(NewRecId), 'n');
            if (_first && xtemp.Columns.Contains("Approval"))
            {
                mod.Submit("Approval", ApprovalNo.ToString(CultureInfo.InvariantCulture), 'n');
            }

            if (TableName.ToLowerInvariant() != PrimaryTableName.ToLowerInvariant())
            {
                mod.Submit(PrimaryTableName + "id", FloatToStr(PrimaryTableId), 'n');
            }

            if (xtemp.Columns.Contains("mapname"))
            {
                mod.Submit("mapname", MapName, 'c');
                mod.Submit("sourceid", FloatToStr(SourceId), 'n');
            }

            if (xtemp.Columns.Contains("cancel"))
            {
                mod.Submit("cancel", "F", 'c');
            }
        }

        /// <summary>StoreParentRecordId: a popup row stores the record id of its parent row.</summary>
        private void StoreParentRecordId(int i, ModTable mod)
        {
            FieldRec rec = FieldList[i];
            int k = SubFrames.FindIndex(frame => frame == rec.FrameNo.ToString(CultureInfo.InvariantCulture));
            if (k == -1)
            {
                return;
            }

            int parentFrame = int.Parse(SubFramesParent[k], CultureInfo.InvariantCulture);
            double r = GetParentDocId(parentFrame, rec.ParentRowNo);
            if (r == 0)
            {
                throw new StoreDataException("ParentRecordId improper");
            }

            mod.Submit("parentrecordid", FloatToStr(r), 'n');
        }

        // ---- Deleted rows, end of save ------------------------------------------------------

        /// <summary>RemoveDeletedRows: deletes the saved records of deleted rows (one delete per record id).</summary>
        private async Task RemoveDeletedRowsAsync(ModTable mod)
        {
            RecId = 0;
            TableName = string.Empty;
            foreach (FieldRec rec in FieldList)
            {
                if (rec.RowNo != -1)
                {
                    continue;
                }

                if (RecId != rec.RecordId && rec.RecordId != 0 && rec.TableName != string.Empty)
                {
                    if (TableName.ToLowerInvariant() != rec.TableName.ToLowerInvariant())
                    {
                        TableName = rec.TableName;
                    }

                    Log.Debug("Deleting from {TableName}, Record {RecordId}, Frame No {FrameNo}", TableName, FloatToStr(rec.RecordId), rec.FrameNo);
                    await mod.DeleteRecordAsync(CompanyName + TableName, TableName + "id=" + FloatToStr(rec.RecordId));
                    RecId = rec.RecordId;
                }

                // The Pascal renumbered rows here only when RowNo > 0, which a deleted row never is.
            }

            RecId = 0;
            TableName = string.Empty;
        }

        /// <summary>
        /// EndSave: after a successful save the values become the old values, deleted records
        /// are dropped, and every record takes the saved record id of its row. A new
        /// transaction resets its ids for the next entry.
        /// </summary>
        public void EndSave()
        {
            NoAutoGenStr = string.Empty;
            StatusIdFieldList.Clear();
            StatusFlagFieldList.Clear();
            StatusIdValueList.Clear();
            ModifiedOn = string.Empty;
            if (NewTrans)
            {
                PrimaryTableId = 0;
                LastSavedRecordId = 0;
                RecId = 0;
            }

            int i = 0;
            while (i < FieldList.Count)
            {
                FieldRec rec = FieldList[i];
                rec.OldValue = rec.Value;
                rec.OldIdValue = rec.IdValue;
                if (rec.RowNo == -1)
                {
                    FieldList.RemoveAt(i);
                }
                else
                {
                    rec.RecordId = GetParentDocId(rec.FrameNo, rec.RowNo);
                    i++;
                }
            }

            AfterSort();
        }

        /// <summary>UpdateNonGridRecordId: non-grid records without a record id take the one of their row.</summary>
        public void UpdateNonGridRecordId()
        {
            foreach (FieldRec rec in FieldList)
            {
                // The Pascal read AsGrid of a record with no form field and failed; such records are skipped.
                if (rec.Fld != null && !rec.Fld.AsGrid && rec.RecordId == 0)
                {
                    rec.RecordId = GetParentDocId(rec.FrameNo, rec.RowNo);
                }
            }
        }

        /// <summary>CloseCursors: the Pascal freed its cursors; the port opens none between calls.</summary>
        public void CloseCursors()
        {
            _modTable = null;
        }

        /// <summary>StoreChildTrans: saves the child transaction of a map from a source record.</summary>
        public async Task StoreChildTransAsync(string mapName, double sourceId, double srcPrimaryId)
        {
            MapName = mapName;
            SourceId = sourceId;
            PublicSourceId = sourceId;
            SourcePrimaryId = srcPrimaryId;
            await StoreTransAsync();
            MapName = string.Empty;
            SourceId = 0;
            SourcePrimaryId = 0;
            MapParentRecordId = 0;
            PublicSourceId = 0;
        }

        // ---- Tree links ---------------------------------------------------------------------

        /// <summary>UpdateTreelink: adds or deletes the tree links of the saved record, one per tree table.</summary>
        public async Task UpdateTreeLinkAsync(string cmd)
        {
            for (int i = 1; ; i++)
            {
                string table = GetNthString(StructDef.TreeTables, i);
                if (table == string.Empty)
                {
                    break;
                }

                string parentField = GetNthString(StructDef.TreeParents, i);
                if (parentField == string.Empty)
                {
                    break;
                }

                int k = GetFieldIndex(parentField, 1);
                if (k > -1)
                {
                    double id = FieldList[k].RecordId;
                    if (cmd == "add")
                    {
                        await AddTreeLinkAsync(table, LastSavedRecordId, id);
                    }
                    else
                    {
                        await DelTreeLinkAsync(table, PrimaryTableId);
                    }
                }
            }
        }

        /// <summary>AddTreeLink: the record becomes a child of every ancestor of its parent.</summary>
        public async Task AddTreeLinkAsync(string linkTable, double recId, double parentId)
        {
            List<DataRow> parents = await QueryAsync("select * from " + linkTable + " where child=" + FloatToStr(parentId));
            foreach (DataRow parent in parents)
            {
                var link = new XdsRecord();
                link.Submit("parent", AsString(parent["parent"]), 'n');
                link.Submit("child", FloatToStr(recId), 'n');
                await PostAsync(linkTable, link);
            }
        }

        public Task DelTreeLinkAsync(string linkTable, double recId) =>
            ExecAsync("delete from " + linkTable + " where child=" + FloatToStr(recId));

        // ---- Images -------------------------------------------------------------------------

        /// <summary>
        /// SaveImages: stores the uploaded image files named by an image field (dcN_image) in
        /// the field's image table. Skipped when images are kept as files (AxpImagePath).
        /// </summary>
        private async Task SaveImagesAsync(int i)
        {
            FieldRec rec = FieldList[i];
            string tmpAxpPath = string.Empty;
            if (StructDef.HasImgPath)
            {
                string pathField = "dc" + rec.FrameNo.ToString(CultureInfo.InvariantCulture).Trim() + "_imagepath";
                if (StructDef.GetField(pathField) != null && GetFieldValue(pathField, 1) == string.Empty)
                {
                    tmpAxpPath = AxpImagePath;
                    AxpImagePath = string.Empty;
                }
            }

            try
            {
                if (ImgPath == string.Empty || rec.Value.Trim() == string.Empty || AxpImagePath != string.Empty)
                {
                    return;
                }

                string tblName = CompanyName + TransType + rec.FieldName;
                string imgList = GetString(rec.Value);
                for (int k = 1; ; k++)
                {
                    string fname = GetNthString(imgList, k);
                    if (fname == string.Empty)
                    {
                        break;
                    }

                    if (File.Exists(ImgPath + fname))
                    {
                        if (SaveImageHook == null)
                        {
                            throw new NotSupportedException("Saving image files needs axprovider.SaveImage, which is not ported.");
                        }

                        await SaveImageHook(ImgPath, fname, tblName, LastSavedRecordId);
                    }
                }
            }
            finally
            {
                // The Pascal skipped this restore when it exited early, leaving AxpImagePath empty.
                if (tmpAxpPath != string.Empty)
                {
                    AxpImagePath = tmpAxpPath;
                }
            }
        }

        /// <summary>
        /// DeleteImages: deletes the image-table rows of images that were removed from an image
        /// field, then the images of deleted rows.
        /// </summary>
        private async Task DeleteImagesAsync()
        {
            if (AxpImagePath != string.Empty || StructDef.HasImgPath)
            {
                return;
            }

            var names = new DelphiStringList();
            names.Items.AddRange(StructDef.ImgFldList);
            for (int i = 0; i < names.Count; i++)
            {
                StructField? fld = StructDef.GetField(names.Name(i));
                if (names.ValueFromIndex(i) == "i" || fld == null)
                {
                    continue;
                }

                var imgList = new List<string>();
                var oImgList = new List<string>();
                int rc = GetRowCount(fld.FrameNo);
                for (int r = 1; r <= rc; r++)
                {
                    AddNames(oImgList, GetOldValue(fld.FieldName, r));
                    AddNames(imgList, GetFieldValue(fld.FieldName, r));
                }

                foreach (string name in imgList)
                {
                    int r = oImgList.FindIndex(old => string.Equals(old, name, StringComparison.OrdinalIgnoreCase));
                    if (r >= 0)
                    {
                        oImgList.RemoveAt(r);
                    }
                }

                string tblName = CompanyName + TransType + names.Name(i);
                foreach (string old in oImgList)
                {
                    await ExecAsync("delete from " + tblName + " where recordid = " + FloatToStr(LastSavedRecordId) + " and filename = " + Q(old));
                }
            }

            await RemoveImagesForDeletedRowsAsync();
        }

        private static void AddNames(List<string> list, string files)
        {
            for (int j = 1; ; j++)
            {
                string fname = GetNthString(files, j);
                if (fname == string.Empty)
                {
                    return;
                }

                list.Add(fname);
            }
        }

        /// <summary>
        /// RemoveImagesForDeletedRows: deletes the images of deleted rows. As in the Pascal the
        /// image table name has no schema prefix here.
        /// </summary>
        private async Task RemoveImagesForDeletedRowsAsync()
        {
            foreach (FieldRec rec in FieldList)
            {
                if (rec.RowNo != -1 || rec.OldRow == 0)
                {
                    continue;
                }

                string imgFldName = "dc" + rec.FrameNo.ToString(CultureInfo.InvariantCulture) + "_image";
                if (rec.FieldName.ToLowerInvariant() != imgFldName)
                {
                    continue;
                }

                for (int j = 1; ; j++)
                {
                    string fname = GetNthString(rec.OldValue, j);
                    if (fname == string.Empty)
                    {
                        break;
                    }

                    await ExecAsync("delete from " + TransType + imgFldName + " where recordid = " + FloatToStr(LastSavedRecordId) + " and filename = " + Q(fname));
                }
            }
        }

        /// <summary>DeleteAllImages: deletes every image-table row of the saved record.</summary>
        public async Task DeleteAllImagesAsync()
        {
            if (AxpImagePath != string.Empty || StructDef.HasImgPath)
            {
                return;
            }

            var names = new DelphiStringList();
            names.Items.AddRange(StructDef.ImgFldList);
            for (int i = 0; i < names.Count; i++)
            {
                await ExecAsync("delete from " + CompanyName + TransType + names.Name(i) + " where recordid = " + FloatToStr(LastSavedRecordId));
            }
        }

        /// <summary>
        /// GetString: the file names of an image value. A value with '@' references
        /// ('@table,recid(names)') is parsed as in the Pascal, which returns the text after the
        /// last reference's closing bracket and one more character.
        /// </summary>
        public static string GetString(string imageNames)
        {
            string x = imageNames;
            int count = CountNumberOfAt(x);
            if (count == 0)
            {
                return imageNames.Trim();
            }

            int cb = 0;
            while (count > 0)
            {
                int comma = Pos(",", x);
                double.Parse(Copy(x, comma + 1, Pos("(", x) - comma - 1), CultureInfo.InvariantCulture);
                cb = Pos(")", x);
                int at = Pos("@", x);
                x = Copy(x, at, x.Length - at + 1);
                count--;
            }

            return Copy(x, cb + 2, x.Length - cb).Trim();
        }

        /// <summary>
        /// CountNumberOfAt: counts '@'. The Pascal loop ran over positions 0 to length-1 of a
        /// 1-based string, so the last character is never counted (position 0 is not text).
        /// </summary>
        public static int CountNumberOfAt(string fieldValue)
        {
            int a = 0;
            for (int i = 0; i < fieldValue.Length - 1; i++)
            {
                if (fieldValue[i] == '@')
                {
                    a++;
                }
            }

            return a;
        }

        /// <summary>Delphi Pos: the 1-based position of the first match, 0 when there is none.</summary>
        private static int Pos(string sub, string s) => s.IndexOf(sub, StringComparison.Ordinal) + 1;

        // ---- PEG state and hooks ------------------------------------------------------------

        /// <summary>
        /// IsProcessOnHold: Axp_ProcessHold '1' holds the PEG process and '2' releases it; any
        /// other value keeps DoNotInitPeg. Outside StoreTrans the value comes from the parser.
        /// </summary>
        public bool IsProcessOnHold()
        {
            string hold;
            if (!_callFromStoreTrans && SDEvaluateExpr != null)
            {
                hold = SDEvaluateExpr("Axp_ProcessHold").Trim();
                if (hold == "Axp_ProcessHold")
                {
                    hold = string.Empty;
                }
            }
            else
            {
                hold = GetFieldValue("Axp_ProcessHold", 1).Trim();
            }

            return hold switch
            {
                "1" => true,
                "2" => false,
                _ => DoNotInitPeg,
            };
        }

        private async Task<bool> HasPegActiveTasksAsync()
        {
            if (HasPegActiveTasksHook == null)
            {
                Log.Debug("Storedata/HasPegActiveTasks/ AxPEG is not assigned.");
                return false;
            }

            return await HasPegActiveTasksHook(this);
        }

        private async Task SaveAmendAsync()
        {
            if (SaveAmendHook == null)
            {
                Log.Debug("Storedata/SaveAmend/ AxPEG is not assigned.");
                return;
            }

            await SaveAmendHook(this);
        }

        private async Task CheckAxProcessDefAsync()
        {
            if (CheckAxProcessDefHook == null)
            {
                Log.Debug("Storedata/CheckAxProcessDef/ AxPEG is not assigned.");
                return;
            }

            await CheckAxProcessDefHook(this);
        }

        private async Task CallPegApproveUsingTaskIdAsync(string taskId)
        {
            if (CallPegApproveUsingTaskIdHook == null)
            {
                Log.Debug("Storedata/CallPEGApproveUsingTaskId/ AxPEG is not assigned.");
                return;
            }

            await CallPegApproveUsingTaskIdHook(this, taskId);
        }

        // ---- Outbound and site sync (outbound group) ----------------------------------------

        /// <summary>TSend: the operation a site packet sends.</summary>
        public enum SendOperation { NewTran, DelTran, CancelTran }

        private Task SendToSitesAsync(SendOperation op) =>
            throw new NotImplementedException("SendToSites is ported with the outbound and site sync group of uStoredata.");

        private Task InsertInOutboundTableAsync(string transType, double recordId) =>
            throw new NotImplementedException("InsertinOutboundTable is ported with the outbound and site sync group of uStoredata.");

        // ---- Server time --------------------------------------------------------------------

        /// <summary>dbm.getserverdatetime: the database server's current time.</summary>
        private async Task<DateTime> GetServerDateTimeAsync()
        {
            string sql = await DbTypeAsync() switch
            {
                "oracle" => "select sysdate from dual",
                "ms sql" => "select getdate()",
                _ => "select now()",
            };
            List<DataRow> rows = await QueryAsync(sql);
            return rows.Count == 0 ? DateTime.Now : AsDateTime(rows[0][0]);
        }

        // ---- ModTable -----------------------------------------------------------------------

        /// <summary>
        /// modtable: one row being written. Edit(table, where) or Append(table) starts it,
        /// Submit sets columns, Post writes an UPDATE or INSERT after the BeforePost check.
        /// </summary>
        private sealed class ModTable
        {
            private readonly StoreData _owner;
            private XdsRecord _record = new();
            private string _table = string.Empty;
            private string _where = string.Empty;

            public ModTable(StoreData owner) => _owner = owner;

            public bool Editing { get; private set; }
            public bool Inserting { get; private set; }

            public void Edit(string table, string where)
            {
                Reset(table);
                _where = where;
                Editing = true;
            }

            public void Append(string table)
            {
                Reset(table);
                Inserting = true;
            }

            public void Submit(string column, string value, char type)
            {
                Log.Debug("{Column} = {Value}", column, value);
                _record.Submit(column, value, type);
            }

            public async Task PostAsync(Func<ModTable, Task> beforePost)
            {
                await beforePost(this);
                string sql = Editing ? _record.UpdateSql(_table, _where) : _record.InsertSql(_table);
                Editing = false;
                Inserting = false;
                await _owner.ExecAsync(sql);
            }

            public Task<int> DeleteRecordAsync(string table, string where) =>
                _owner.ExecAsync("DELETE FROM " + table + " WHERE " + where);

            private void Reset(string table)
            {
                _record = new XdsRecord();
                _table = table;
                _where = string.Empty;
                Editing = false;
                Inserting = false;
            }
        }
    }
}
