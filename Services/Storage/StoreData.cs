using System;
using System.Collections.Generic;
using System.Data;
using System.Threading.Tasks;
using AxPeg.Lib.Interfaces;
using AxPeg.Repositories.Interfaces;
using AxPeg.Services.Peg;
using static AxPeg.Services.Peg.PegLegacy;

namespace AxPeg.Services.Storage
{
    /// <summary>
    /// Behavioral-parity port of TStoreData (PegModulesPascal/uStoredata 2.pas): the in-memory
    /// record store of one loaded form (one TDbCall), plus its load, save, delete and history
    /// routines. One instance belongs to one form session, as in the Pascal, so it is never
    /// shared between requests (ADR 0004). It runs on the caller's connection and transaction.
    ///
    /// Method names follow the Pascal routines so each can be compared with its source.
    /// </summary>
    public sealed partial class StoreData : PegSqlBase
    {
        public StoreData(IStoreDataRepository db, IAxRuntime runtime, StructDef structDef, string transId,
            StoreDataSettings? settings = null, IStoreDataMDMap? mdMap = null)
            : base(db, runtime)
        {
            StructDef = structDef;
            Settings = settings ?? new StoreDataSettings();
            MDMap = mdMap;
            CompanyName = structDef.SchemaName;

            // TransType := pTransid. The cursor and outbound part of SetTransType comes with the
            // save and outbound groups; LoadFields only copies definition settings.
            TransType = transId;
            LoadFields();
        }

        public StructDef StructDef { get; }
        public StoreDataSettings Settings { get; }

        /// <summary>MDMap: the map definitions of the transaction; null when it has none.</summary>
        public IStoreDataMDMap? MDMap { get; set; }

        // ---- Lists ------------------------------------------------------------------------

        /// <summary>FieldList: every field value of every row.</summary>
        public List<FieldRec> FieldList { get; } = new();

        /// <summary>RowList: grid row number maps.</summary>
        public List<RowRec> RowList { get; } = new();

        /// <summary>
        /// RecordIdList: fixed-width entries frame(3) + row(5) + record id(MaxRecId) + table name.
        /// </summary>
        public List<string> RecordIdList { get; } = new();

        /// <summary>SubFrames / SubFramesParent: popup (sub-grid) frames and their parent frames, as text.</summary>
        public List<string> SubFrames { get; } = new();
        public List<string> SubFramesParent { get; } = new();

        /// <summary>ins_del_rows: 'DCn=i3,d4,' inserted and deleted rows per frame (web service only).</summary>
        public DelphiStringList InsDelRows { get; } = new();

        /// <summary>subgrid_del_recid_list: 'DCn=recid,' deleted sub-grid record ids per frame.</summary>
        public DelphiStringList SubgridDelRecidList { get; } = new();

        // ---- State --------------------------------------------------------------------------

        public string TransType { get; private set; }
        /// <summary>
        /// CompanyName: the schema prefix of every table name. Setting it runs SetCompanyName,
        /// which appends '.' to a non-empty name.
        /// </summary>
        public string CompanyName
        {
            get => _companyName;
            set => SetCompanyName(value);
        }

        private string _companyName = string.Empty;

        /// <summary>SetCompanyName: 'schema' becomes 'schema.'; '' stays ''.</summary>
        public void SetCompanyName(string companyName) =>
            _companyName = companyName != string.Empty ? companyName + "." : companyName;
        public string PrimaryTableName { get; private set; } = string.Empty;

        public double LastSavedRecordId { get; set; }
        public double PrimaryTableId { get; set; }

        /// <summary>RecId (private field).</summary>
        public double RecId { get; set; }

        public int Approval { get; set; }
        public string ApprovalStatus { get; set; } = string.Empty;
        public int MaxApproved { get; set; }
        public string ChildDoc { get; set; } = "F";
        public bool Cancelled { get; set; }
        public bool CancelledTrans { get; set; }
        public string CancelRemarks { get; set; } = string.Empty;
        public bool Deleted { get; set; }
        public bool NewTrans { get; set; }

        /// <summary>webdata: values come from the web client (keeps WebValue / EncryptValue).</summary>
        public bool WebData { get; set; }

        public bool ClientNotify { get; set; }

        /// <summary>depCall: a dependent-field recalculation is running (no inserted-row tracking).</summary>
        public bool DepCall { get; set; }

        /// <summary>LastIdValue: the IdValue of the last GetFieldValue hit.</summary>
        public double LastIdValue { get; set; }

        /// <summary>tables: ',table1,table2,' (lowercase) from the definition.</summary>
        public string Tables { get; set; } = string.Empty;

        public string NoChange { get; set; } = string.Empty;
        public string DeleteControl { get; set; } = string.Empty;
        public int FieldOrder { get; set; }

        public bool IsCancelDefined { get; set; }
        public bool HasSendToSite { get; private set; }
        public bool IsCreatedOnDefined { get; private set; }
        public bool IsModifiedOnDefined { get; private set; }
        public bool IsUserNameDefined { get; private set; }
        public bool IsSiteNoDefined { get; private set; }
        public bool IsTransIdDefined { get; private set; }
        public bool IsMapNameDefined { get; private set; }

        public int SiteNo { get; private set; }
        public bool DataClosed { get; set; }

        // ---- Load state ---------------------------------------------------------------------

        /// <summary>RowCountList: loaded row count per frame (index frame - 1).</summary>
        public List<int> RowCountList { get; } = new();

        public int ParentControl { get; set; }
        public string TableName { get; private set; } = string.Empty;
        public string FirstTableName { get; private set; } = string.Empty;
        public string MasterTableName { get; private set; } = string.Empty;
        public bool EntryDocLoaded { get; private set; }

        /// <summary>ChildTrans: loads and saves the child transaction of a map (by SourceId and mapname).</summary>
        public bool ChildTrans { get; set; }

        /// <summary>ApprovalDefined: the primary table has Approval, ApprovalStatus and MaxApproved.</summary>
        public bool ApprovalDefined { get; set; }

        /// <summary>ParentRowDefined: one character per popup frame, 't' when it stores ParentRow instead of ParentRecordId.</summary>
        public string ParentRowDefined { get; set; } = string.Empty;

        public string MapName { get; set; } = string.Empty;
        public double SourceId { get; set; }
        public double PublicSourceId { get; set; }
        public double MapParentRecordId { get; set; }

        public string CreatedOn { get; set; } = string.Empty;
        public string CreatedBy { get; set; } = string.Empty;
        public string SUserName { get; set; } = string.Empty;
        public string SSiteNo { get; set; } = string.Empty;
        public string SModifiedOn { get; set; } = string.Empty;

        public string AttachmentFiles { get; set; } = string.Empty;
        public bool GridDcAttach { get; set; }

        /// <summary>NoSaveFldDcs: frames with calculated or component fields (web load); null until one is found.</summary>
        public List<string>? NoSaveFldDcs { get; set; }

        public bool TrackChanges { get; set; }
        public List<string> TrackFieldsList { get; private set; } = new();

        /// <summary>gf.bAxPegReadOnlyTrans: set by the load of a PEG-attached form.</summary>
        public bool AxPegReadOnlyTrans { get; set; }

        /// <summary>
        /// AxPEG.FetchAmendForLoadData and AxPEG.IsPegTaskInitiated (InitPEG, PEG hooks group).
        /// Null means AxPEG is not assigned: the Pascal then logged it and went on.
        /// </summary>
        public Func<StoreData, Task>? FetchAmendForLoadDataHook { get; set; }
        public Func<StoreData, Task<bool>>? IsPegTaskInitiatedHook { get; set; }

        /// <summary>RefreshCurrencyFld: told when AxpCurrencyDec changes a field's decimals.</summary>
        public Action<StructField>? RefreshCurrencyFld { get; set; }

        // ---- Definition ---------------------------------------------------------------------

        /// <summary>LoadFields: NoChange, DeleteControl and the table list from the definition.</summary>
        private void LoadFields()
        {
            NoChange = StructDef.NoChange;
            DeleteControl = StructDef.DelControl;
            Tables = "," + StructDef.Tables.ToLowerInvariant() + ",";
        }

        /// <summary>SetSiteNo: a new site number reopens the data.</summary>
        public void SetSiteNo(int siteNo)
        {
            if (SiteNo == siteNo)
            {
                return;
            }

            SiteNo = siteNo;
            DataClosed = false;
        }

        /// <summary>SetParentFrames: records the popup frames and the frames they pop up from.</summary>
        public void SetParentFrames()
        {
            foreach (StructFrame frame in StructDef.Frames)
            {
                if (frame.Popup)
                {
                    SubFrames.Add(frame.FrameNo.ToString());
                    SubFramesParent.Add(frame.PopParent.ToString());
                }
            }
        }

        /// <summary>
        /// SetPrimaryTablename: sets the primary table and probes it for the optional audit
        /// columns (CreatedOn, ModifiedOn, UserName, SiteNo, transid, mapname). The probe is
        /// skipped for the mobile service, quick-load forms, and the WriteTStructDef service when
        /// the table does not exist yet.
        /// </summary>
        public async Task SetPrimaryTableNameAsync(string primaryTableName)
        {
            PrimaryTableName = primaryTableName;
            IsCancelDefined = true;
            HasSendToSite = StructDef.GetFieldIndex("sendtosite") > -1;
            if (Settings.MobileWSFlag || StructDef.QuickLoad)
            {
                return;
            }

            string table = CompanyName + primaryTableName;
            if (Settings.IsService && Settings.ServiceName == "WriteTStructDef" && !await TableFoundAsync(table))
            {
                return;
            }

            DataTable? probe = await _db.ExecuteQueryAsync($"select * from {TableIdent(table)} where {Ident(primaryTableName + "id")}=0");
            bool Has(string column) => probe != null && probe.Columns.Contains(column);
            IsCreatedOnDefined = Has("CreatedOn");
            IsModifiedOnDefined = Has("ModifiedOn");
            IsUserNameDefined = Has("UserName");
            IsSiteNoDefined = Has("SiteNo");
            IsTransIdDefined = Has("transid");
            IsMapNameDefined = Has("mapname");
        }

        /// <summary>
        /// A table name with an optional schema prefix ('schema.table'), each part checked as an
        /// identifier before it is concatenated into SQL.
        /// </summary>
        private static string TableIdent(string name)
        {
            foreach (string part in name.Split('.'))
            {
                Ident(part);
            }

            return name;
        }
    }
}
