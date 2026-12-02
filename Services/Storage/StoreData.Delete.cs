using System;
using System.Collections.Generic;
using System.Globalization;
using System.Threading.Tasks;
using Serilog;
using static AxPeg.Services.Peg.PegLegacy;

namespace AxPeg.Services.Storage
{
    /// <summary>
    /// Delete and cancel routines of TStoreData: DeleteTrans, CanDeleteTrans, IsTransRecord,
    /// CancelTrans, CanCancelTransaction and IsTransChanged.
    /// </summary>
    public sealed partial class StoreData
    {
        /// <summary>
        /// AxPEG.IsPegActiveTaskExists after InitPEG (PEG hooks group): true when the transaction
        /// has active PEG tasks. Null means AxPEG is not assigned: the Pascal then logged it and
        /// allowed the cancel.
        /// </summary>
        public Func<StoreData, Task<bool>>? IsPegActiveTaskExistsHook { get; set; }

        /// <summary>
        /// CanDeleteTrans: '' when the delete control field allows the delete; otherwise the
        /// message to show (the field's value, or a message when the field is missing).
        /// </summary>
        public string CanDeleteTrans()
        {
            if (DeleteControl == string.Empty)
            {
                return string.Empty;
            }

            int kf = GetFieldIndex(DeleteControl, 1);
            if (kf == -1)
            {
                return "Invalid value in delete control field";
            }

            return FieldList[kf].Value.ToLowerInvariant() != "t" ? FieldList[kf].Value : string.Empty;
        }

        /// <summary>IsTransRecord: a record of this table (case-insensitive) has this record id.</summary>
        public bool IsTransRecord(string tableName, double recordId)
        {
            foreach (FieldRec rec in FieldList)
            {
                if (rec.RecordId == recordId && string.Equals(rec.TableName, tableName, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>
        /// DeleteTrans: deletes the transaction's rows from every table of the form, by
        /// '&lt;primary table&gt;id = PrimaryTableId' (the recordId argument is not used, as in the
        /// Pascal). Images and tree links follow, then the map definitions and site sync.
        /// TableName is left at the last table deleted from.
        /// </summary>
        public async Task DeleteTransAsync(double recordId)
        {
            NewTrans = false;
            Log.Debug(">>Deleting transaction {TransType} Record {RecordId}", TransType, FloatToStr(PrimaryTableId));
            if (DataValidate)
            {
                if (Approval > ApprovalNo)
                {
                    throw new StoreDataException("EntryDoc has been approved by higher authority. Cannot delete");
                }

                if (DeleteControl != string.Empty)
                {
                    Log.Debug("Validating Delete Control {DeleteControl}", DeleteControl);
                    int kf = GetFieldIndex(DeleteControl, 1);
                    if (kf == -1)
                    {
                        throw new StoreDataException("Invalid control field");
                    }

                    string value = FieldList[kf].Value.ToLowerInvariant();
                    if (value == "f")
                    {
                        throw new StoreDataException("Deleting this document is not allowed.");
                    }

                    if (value != "t")
                    {
                        throw new StoreDataException(FieldList[kf].Value);
                    }
                }

                ValidateNotExported();
            }

            var mod = new ModTable(this);
            string delTabs = string.Empty;
            TableName = string.Empty;
            for (int i = StructDef.Flds.Count - 1; i >= 0; i--)
            {
                StructField fld = StructDef.Flds[i];
                if (fld.TableName == string.Empty || TableName == CompanyName + fld.TableName)
                {
                    continue;
                }

                TableName = CompanyName + fld.TableName;
                if (delTabs.Contains("," + TableName.ToLowerInvariant() + ",", StringComparison.Ordinal))
                {
                    continue;
                }

                await mod.DeleteRecordAsync(TableIdent(TableName), Ident(PrimaryTableName + "id") + "=" + FloatToStr(PrimaryTableId));
                delTabs += "," + TableName.ToLowerInvariant() + ",";
            }

            await DeleteImagesAsync();
            if (StructDef.TreeTables != string.Empty)
            {
                await UpdateTreeLinkAsync("del");
            }

            if (MDMap != null && !Cancelled)
            {
                MDMap.Bind(GetFieldData, GetRowCount, false);
                await MDMap.SubmitAsync(TransType, true);
            }

            Deleted = true;
            if (HasSendToSite)
            {
                await SendToSitesAsync(SendOperation.DelTran);
            }
        }

        /// <summary>
        /// CancelTrans: marks the transaction cancelled in every table of the form. A table is
        /// skipped when it does not have the cancel columns (the probe query fails) or its update
        /// fails; the cancel fails only when no table was cancelled. The probe runs on the
        /// caller's transaction, so on Postgres a failed probe aborts it, as in the Pascal.
        /// </summary>
        public async Task CancelTransAsync(string rem)
        {
            if (StructDef.IsPegAttached && !await CanCancelTransactionAsync())
            {
                Log.Debug(">>This transaction is attached to PEG and has active tasks. To cancel the transaction, the initiator must withdraw the process.");
                throw new StoreDataException("Cancelling this transaction is not allowed." +
                    "This transaction is attached to PEG and has active tasks. To cancel the transaction, the initiator must withdraw the process.");
            }

            Log.Debug(">>Writing to database tables {TransType} record {RecordId}", TransType, FloatToStr(PrimaryTableId));
            NewTrans = false;
            if (DataValidate)
            {
                if (DeleteControl != string.Empty)
                {
                    int kf = GetFieldIndex(DeleteControl, 1);
                    if (kf == -1)
                    {
                        throw new StoreDataException("Invalid control field");
                    }

                    if (FieldList[kf].Value.ToLowerInvariant() != "t")
                    {
                        throw new StoreDataException("Cancelling this document is not allowed.");
                    }
                }

                ValidateNotExported();
            }

            string delTabs = string.Empty;
            string emsg = string.Empty;
            TableName = string.Empty;
            for (int i = StructDef.Flds.Count - 1; i > -1; i--)
            {
                StructField fld = StructDef.Flds[i];
                if (fld.TableName == string.Empty || TableName == fld.TableName)
                {
                    continue;
                }

                TableName = fld.TableName;
                if (delTabs.Contains("," + TableName.ToLowerInvariant() + ",", StringComparison.Ordinal))
                {
                    continue;
                }

                try
                {
                    await QueryAsync("select cancel,cancelremarks,username,modifiedon from " + TableIdent(CompanyName + TableName)
                        + " where " + Ident(TableName + "id") + "=0");
                    Log.Debug("Cancelling in {TableName}", TableName);
                    var mod = new ModTable(this);
                    mod.Edit(TableIdent(CompanyName + TableName), Ident(TableName + "id") + "=" + FloatToStr(PrimaryTableId));
                    mod.Submit("cancel", "T", 'c');
                    mod.Submit("cancelremarks", rem, 'c');

                    int k = GetFieldIndex("UserName", 1);
                    string s = k != -1 ? FieldList[k].Value : UserName;
                    mod.Submit("username", s, 'c');
                    SUserName = s;

                    k = GetFieldIndex("ModifiedOn", 1);
                    s = k != -1 ? FieldList[k].Value : DateTimeToStr(await GetServerDateTimeAsync());
                    if (ModifiedOn != string.Empty)
                    {
                        // strtodate: the date part only, then the time zone shift in days.
                        s = TimeZoneDiff != 0 ? DateTimeToStr(ParseDate(ModifiedOn).Date.AddDays(TimeZoneDiff)) : ModifiedOn;
                    }

                    mod.Submit("modifiedon", s, 'd');
                    SModifiedOn = s;

                    await mod.PostAsync(_ => Task.CompletedTask);
                    delTabs += "," + TableName.ToLowerInvariant() + ",";
                }
                catch (Exception e)
                {
                    Log.Error(e, "\\uStoreData\\CancelTrans - {Message}", e.Message);
                    emsg = e.Message;
                }
            }

            if (TrackChanges)
            {
                await SaveCancelRemarksToHistotyTableAsync(true, rem);
            }

            if (delTabs == string.Empty)
            {
                throw new StoreDataException("Error in cancellation. " + "\r" + emsg);
            }

            if (MDMap != null)
            {
                MDMap.Bind(GetFieldData, GetRowCount, false);
                await MDMap.SubmitAsync(TransType, true);
            }

            if (HasSendToSite)
            {
                await SendToSitesAsync(SendOperation.CancelTran);
            }

            CancelledTrans = true;
            CancelRemarks = rem;
        }

        /// <summary>
        /// CanCancelTransaction: a held process (Axp_ProcessHold) can always be cancelled;
        /// otherwise the cancel is allowed only when AxPEG finds no active task.
        /// </summary>
        public async Task<bool> CanCancelTransactionAsync()
        {
            if (IsProcessOnHold())
            {
                return true;
            }

            if (IsPegActiveTaskExistsHook == null)
            {
                Log.Debug("Storedata/CanCancelTransaction/ AxPEG is not assigned.");
                return true;
            }

            return !await IsPegActiveTaskExistsHook(this);
        }

        /// <summary>The export check shared by DeleteTrans and CancelTrans (axp_parentcontrol = 2).</summary>
        private void ValidateNotExported()
        {
            int kf = GetFieldIndex("axp_parentcontrol", 1);
            if (kf > -1)
            {
                ParentControl = int.Parse(FieldList[kf].Value, CultureInfo.InvariantCulture);
            }

            if (PrimaryTableId > 0 && ParentControl == 2 && !ChildTrans)
            {
                throw new StoreDataException("Transaction has been exported. Cannot Delete/Cancel.");
            }
        }

        /// <summary>
        /// IsTransChanged: compares each table field's value with GetFieldValue of its name and
        /// row, which returns the first record of that name and row. Only records that share a
        /// name and row (deleted rows, all at row -1) can differ. Numbers are compared after
        /// removing commas; an empty number keeps the value of the previous numeric field, as the
        /// Pascal's reused locals did (they start at 0 here).
        /// </summary>
        public bool IsTransChanged()
        {
            double vf = 0;
            double ovf = 0;
            foreach (FieldRec rec in FieldList)
            {
                if (rec.TableName == string.Empty)
                {
                    continue;
                }

                string v = GetFieldValue(rec.FieldName, rec.RowNo);
                string ov = rec.Value;
                if (rec.DataType.ToLowerInvariant() == "n")
                {
                    if (v != string.Empty) vf = StrToFloat(RemoveCommas(v));
                    if (ov != string.Empty) ovf = StrToFloat(RemoveCommas(ov));
                    if (vf != ovf)
                    {
                        return true;
                    }
                }
                else if (v != ov)
                {
                    return true;
                }
            }

            return false;
        }

        /// <summary>StrToFloat: raises on text that is not a number (EConvertError), including ''.</summary>
        private static double StrToFloat(string value) =>
            double.Parse(value, NumberStyles.Float, CultureInfo.InvariantCulture);
    }
}
