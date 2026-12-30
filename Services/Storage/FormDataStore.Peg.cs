using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Xml;
using AxPeg.Services.Interfaces;
using AxPeg.Services.Peg;
using AxPeg.Services.Peg.Actions;
using Serilog;
using static AxPeg.Services.Peg.PegLegacy;

namespace AxPeg.Services.Storage
{
    /// <summary>
    /// The PEG calls of TStoreData: InitPEG and the routines that hand the saved or loaded
    /// transaction to AxPEG (CheckAxProcessDef, IsPegTaskInitiated, CancelPEGActiveTasks,
    /// CallPEGApproveUsingTaskId, CanCancelTransaction, HasPegActiveTasks, SaveAmend,
    /// FetchAmendForLoadData, PushSaveDataToQueue). The Pascal TAxPEG object is the injected
    /// IAxPegEngine plus a PegContext this store data creates in InitPEG and keeps for its
    /// lifetime, as the Pascal kept its AxPEG instance.
    /// </summary>
    public sealed partial class FormDataStore
    {
        private PegContext? _pegContext;

        /// <summary>The PEG engine (TAxPEG). Null means AxPEG is not assigned: each call is logged and skipped.</summary>
        public IAxPegEngine? AxPeg { get; set; }

        /// <summary>The AxPEG state of this store data (TAxPEG instance fields); null until InitPEG succeeds.</summary>
        public PegContext? PegContext => _pegContext;

        /// <summary>SDRegVarToParser(name, type, value): registers a variable in the form's parser.</summary>
        public Action<string, string, string>? SDRegVarToParser { get; set; }

        /// <summary>Parser.GetVarValue(name): reads a variable of the form's parser.</summary>
        public Func<string, string>? ParserGetVarValue { get; set; }

        /// <summary>Parser.Varlist + Parser.VarTypeStr: the form parser's variables and their type characters.</summary>
        public Func<IReadOnlyList<KeyValuePair<string, string>>>? ParserVarList { get; set; }

        /// <summary>delrowsnode: the client's &lt;delrows&gt; node of the save, handed to AxPEG.SaveAmend.</summary>
        public System.Xml.Linq.XElement? DelRowsNode { get; set; }

        /// <summary>Object_ASBDataObj: the form runtime of the save, handed to the PEG actions.</summary>
        public IPegFormSession? ObjectAsbDataObj { get; set; }

        /// <summary>IsPegEdit: the form may be edited while PEG is active.</summary>
        public bool IsPegEdit { get; set; }

        /// <summary>bDoNotInitPEGorAmendment: skips CheckAxProcessDef (set by the PEG actions host).</summary>
        public bool DoNotInitPegOrAmendment { get; set; }

        /// <summary>gf.sAxPegStatus: the PEG and amendment status for the client, set by AxPEG.</summary>
        public string AxPegStatus { get; set; } = string.Empty;

        private bool PegAssigned => AxPeg != null && _pegContext != null;

        /// <summary>RegisterFieldList: registers each row-1 value in the parser as '&lt;datatype&gt;&lt;fieldname&gt;'.</summary>
        public void RegisterFieldList()
        {
            Log.Debug("RegisterFieldList starts...");
            if (SDRegVarToParser == null)
            {
                return;
            }

            foreach (FieldRec rec in FieldList)
            {
                if (rec.RowNo > 1)
                {
                    continue;
                }

                SDRegVarToParser(rec.DataType + rec.FieldName, rec.DataType, rec.Value);
            }
        }

        /// <summary>
        /// InitPEG: creates the AxPEG state on first use (and registers the field values in the
        /// parser), then sets its transaction and record id. Errors are logged, and AxPEG then
        /// stays unassigned.
        /// </summary>
        public async Task InitPegAsync()
        {
            try
            {
                Log.Debug("Storedata/ InitPEG starts...");
                if (AxPeg == null)
                {
                    return;
                }

                if (_pegContext == null)
                {
                    var ctx = new PegContext
                    {
                        UserName = UserName,
                        AppName = Settings.ConnectionName,
                        PrimaryTable = PrimaryTableName,
                        IsPegAttached = StructDef.IsPegAttached,
                        IsAmendmentEnabled = StructDef.IsAmendmentEnabled,
                        Fields = StructDef.Flds.Select(f => new PegFormField(f.FieldName, f.FrameNo, f.Hidden)).ToList(),
                        GetFieldValue = GetFieldValue,
                        EvaluateExpression = SDEvaluateExpr,
                        RegisterVariable = SDRegVarToParser,
                        GetParserVarValue = ParserGetVarValue,
                        GetParserVarList = ParserVarList,
                        HostFormSession = ObjectAsbDataObj,
                        SessionId = Settings.SessionId,
                        ShortDateFormat = Settings.ShortDateFormat,
                        DbType = await DbTypeAsync(),
                    };
                    _pegContext = ctx;
                    RegisterFieldList();
                }

                _pegContext.TransType = TransType;
                _pegContext.LastSavedRecordId = LastSavedRecordId;
                Log.Debug("Storedata/ InitPEG ends.");
            }
            catch (Exception e)
            {
                Log.Debug("Storedata/ Error in InitPEG {Message}", e.Message);
            }
        }

        /// <summary>
        /// CheckAxProcessDef: starts or advances the PEG process of the saved transaction, unless
        /// the save came from a PEG action (DoNotInitPeg or DoNotInitPegOrAmendment).
        /// </summary>
        public async Task CheckAxProcessDefAsync()
        {
            if (DoNotInitPeg || DoNotInitPegOrAmendment)
            {
                return;
            }

            await InitPegAsync();
            if (!PegAssigned)
            {
                Log.Debug("Storedata/CheckAxProcessDef/ AxPEG is not assigned.");
                return;
            }

            await AxPeg!.CheckAxProcessDefAsync(_pegContext!);
        }

        /// <summary>
        /// The PEG steps of StoreTrans for a record that is already saved and loaded here (AxPut
        /// saved it): the same rules decide whether the process may start, then CheckAxProcessDef
        /// runs. Unlike the Pascal, a record that already has a process is not started again: the
        /// engine looks for open tasks only and the make task closes at once, so a repeated call
        /// would add the process a second time.
        /// </summary>
        public async Task<PegStartStatus> StartPegForSavedRecordAsync(bool newRecord)
        {
            await ReadPegFlagsAsync();
            if (!StructDef.IsPegAttached)
            {
                return PegStartStatus.NotApplicable;
            }

            // An edit of a form with amendments is SaveAmend's, which this start does not do.
            if (!newRecord && StructDef.IsAmendmentEnabled)
            {
                return PegStartStatus.NotApplicable;
            }

            bool resumes = !newRecord && await HasPegActiveTasksAsync();
            bool mayStart = newRecord || resumes;
            DoNotInitPeg = !mayStart;
            _callFromStoreTrans = true;
            DoNotInitPeg = IsProcessOnHold();
            _callFromStoreTrans = false;
            if (DoNotInitPeg)
            {
                return mayStart ? PegStartStatus.OnHold : PegStartStatus.NotApplicable;
            }

            if (!resumes && await PegTaskCountAsync() > 0)
            {
                return PegStartStatus.AlreadyStarted;
            }

            await CheckAxProcessDefAsync();
            if (!PegAssigned)
            {
                // InitPEG only logs its errors.
                throw new InvalidOperationException("The PEG engine could not be initialised for the saved record.");
            }

            if (resumes)
            {
                return PegStartStatus.Resumed;
            }

            return await PegTaskCountAsync() > 0 ? PegStartStatus.Started : PegStartStatus.NotApplicable;
        }

        /// <summary>
        /// isPegAttached and IsAmendmentEnabled from the active process definitions. The peg and
        /// amendment attributes of the form definition are not kept in step with them: forms with a
        /// working process often still say peg="false".
        /// </summary>
        private async Task ReadPegFlagsAsync()
        {
            string active = $"lower(p.transid) = {Q(TransType.ToLowerInvariant())} and lower(p.active) = 't'";
            StructDef.IsPegAttached = await _db.GetDataRowCountAsync("axprocessdefv2 p", "*",
                active + " and lower(p.tasktype) = 'make'", string.Empty) > 0;
            StructDef.IsAmendmentEnabled = await _db.GetDataRowCountAsync(
                "axprocessdefv2 p join axpdef_peg_processmaster m on m.caption = p.processname", "*",
                active + " and lower(m.amendment) = 't'", string.Empty) > 0;
        }

        /// <summary>The PEG part of the end of LoadTrans, with the flags from the active processes. Raises errors the engine only logged.</summary>
        public async Task LoadPegStatusAsync()
        {
            await ReadPegFlagsAsync();
            await AfterLoadAsync();
            if (_pegContext?.StartError != null)
            {
                throw new InvalidOperationException("The approval status could not be read: " + _pegContext.StartError.Message, _pegContext.StartError);
            }
        }

        /// <summary>The PEG tasks written for the saved record (the make task carries its record id).</summary>
        private Task<int> PegTaskCountAsync() =>
            _db.GetDataRowCountAsync("AxActiveTasks", "*",
                $"lower(transid) = {Q(TransType.ToLowerInvariant())} and recordid = {FloatToStr(LastSavedRecordId)}", string.Empty);

        /// <summary>IsPegTaskInitiated: the loaded transaction has a PEG task, so it is read-only (false while on hold).</summary>
        public async Task<bool> IsPegTaskInitiatedAsync()
        {
            if (IsProcessOnHold())
            {
                return false;
            }

            await InitPegAsync();
            if (!PegAssigned)
            {
                Log.Debug("Storedata/IsPegTaskInitiated/ AxPEG is not assigned.");
                return false;
            }

            _pegContext!.IsPegEdit = IsPegEdit;
            PushSessionState();
            bool result = await AxPeg!.IsPegTaskInitiatedAsync(_pegContext);
            PullSessionState();
            return result;
        }

        /// <summary>CancelPEGActiveTasks: marks the record's open PEG tasks as cancelled.</summary>
        public async Task CancelPegActiveTasksAsync(string cancelRemarks, string cancelledBy, string cancelledOn)
        {
            await InitPegAsync();
            if (!PegAssigned)
            {
                Log.Debug("Storedata/CancelPEGActiveTasks/ AxPEG is not assigned.");
                return;
            }

            _pegContext!.CancelRemarks = cancelRemarks;
            _pegContext.CancelledBy = cancelledBy;
            _pegContext.CancelledOn = cancelledOn;
            await AxPeg!.CancelPEGActiveTasksAsync(_pegContext);
        }

        /// <summary>
        /// CallPEGApproveUsingTaskId: approves a PEG task by id after the save. A held process is
        /// not approved. DoNotInitPeg is left set either way.
        /// </summary>
        public async Task CallPegApproveUsingTaskIdAsync(string taskId)
        {
            DoNotInitPeg = false;
            if (IsProcessOnHold())
            {
                DoNotInitPeg = true;
                return;
            }

            DoNotInitPeg = true;
            await InitPegAsync();
            if (!PegAssigned)
            {
                Log.Debug("Storedata/CallPEGApproveUsingTaskId/ AxPEG is not assigned.");
                return;
            }

            _pegContext!.IsPEGApprovalOnSave = DoPegApprovalOnSave;
            await AxPeg!.CallPEGApproveUsingTaskIdAsync(_pegContext, taskId);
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

            await InitPegAsync();
            if (!PegAssigned)
            {
                Log.Debug("Storedata/CanCancelTransaction/ AxPEG is not assigned.");
                return true;
            }

            return !await AxPeg!.IsPegActiveTaskExistsAsync(_pegContext!);
        }

        /// <summary>HasPegActiveTasks: a returned or recalled task is open for the user, or the process was withdrawn.</summary>
        public async Task<bool> HasPegActiveTasksAsync()
        {
            await InitPegAsync();
            if (!PegAssigned)
            {
                Log.Debug("Storedata/HasPegActiveTasks/ AxPEG is not assigned.");
                return false;
            }

            return await AxPeg!.HasPegActiveTasksAsync(_pegContext!);
        }

        /// <summary>
        /// SaveAmend: stores the edit as an amendment and starts its approval. As the Pascal set
        /// AxPEG.StoreDataObject, ParserObject and delrowsnode, the context gets this store data,
        /// its parser access and the deleted-rows node before the call.
        /// </summary>
        public async Task SaveAmendAsync()
        {
            await InitPegAsync();
            if (!PegAssigned)
            {
                Log.Debug("Storedata/SaveAmend/ AxPEG is not assigned.");
                return;
            }

            _pegContext!.FormDataStoreObject = this;
            _pegContext.GetParserVarValue = ParserGetVarValue;
            _pegContext.GetParserVarList = ParserVarList;
            _pegContext.DelRowsNode = DelRowsNode;
            await AxPeg!.SaveAmendAsync(_pegContext);
        }

        /// <summary>
        /// Whether an edit of the loaded record may be held as an amendment; raises the reason when
        /// not. Run before the new values are submitted, so the saved key finds the record's tasks.
        /// The record's own rule is Axpert's (FetchAmendForLoadData opens it read-only).
        /// </summary>
        /// <returns>The key field of the amendment process.</returns>
        public async Task<string> CheckEditCanBeHeldAsync()
        {
            await ReadPegFlagsAsync();
            if (!StructDef.IsAmendmentEnabled)
            {
                throw new FormDataStoreException("This form has no active amendment process.");
            }

            string normalMakes = $"lower(p.transid) = {Q(TransType.ToLowerInvariant())} and lower(p.active) = 't' and lower(p.tasktype) = 'make'"
                + " and (m.amendment is null or lower(m.amendment) <> 't')";
            if (await _db.GetDataRowCountAsync("axprocessdefv2 p left join axpdef_peg_processmaster m on m.caption = p.processname", "*",
                normalMakes, string.Empty) > 0)
            {
                throw new FormDataStoreException("This form has both an approval and an amendment process; its edits cannot be held here.");
            }

            if (Cancelled || CancelledTrans)
            {
                throw new FormDataStoreException("This record is cancelled and cannot be edited.");
            }

            await InitPegAsync();
            if (!PegAssigned)
            {
                // InitPEG only logs its errors.
                throw new InvalidOperationException("The PEG engine could not be initialised for the record.");
            }

            System.Data.DataTable keys = await _db.ExecuteQueryAsync(
                "select p.keyfield from axprocessdefv2 p join axpdef_peg_processmaster m on m.caption = p.processname"
                + $" where lower(p.transid) = {Q(TransType.ToLowerInvariant())} and lower(p.active) = 't' and lower(m.amendment) = 't' and p.keyfield is not null order by p.indexno");
            string keyField = keys.Rows.Count > 0 ? Convert.ToString(keys.Rows[0][0])?.Trim() ?? string.Empty : string.Empty;
            if (keyField == string.Empty || GetFieldValue(keyField, 1) == string.Empty)
            {
                throw new FormDataStoreException("The amendment process has no key value for this record.");
            }

            await FetchAmendForLoadDataAsync();
            if (_pegContext!.AxPegReadOnlyTrans)
            {
                throw new FormDataStoreException(
                    "This record cannot be edited: an amendment of it is waiting for approval, or you acted on its last amendment.");
            }

            return keyField;
        }

        /// <summary>
        /// Holds the submitted values as an amendment (SaveAmend) and never saves them: StoreTrans
        /// is not used, as it would write the record if its amendment condition were not met.
        /// Raised when SaveAmend started no approval, or the edit would be lost.
        /// </summary>
        public async Task HoldEditAsync(string keyField)
        {
            // SaveAmend stores its values in a '~' and line separated text, and the approval applies them as stored.
            FieldRec? unsafeValue = FieldList.FirstOrDefault(r => HasAmendSeparator(r.Value) || HasAmendSeparator(r.OldValue));
            if (unsafeValue != null)
            {
                throw new FormDataStoreException(
                    $"{(string.IsNullOrEmpty(unsafeValue.Fld?.Caption) ? unsafeValue.FieldName : unsafeValue.Fld.Caption)}: a change that needs approval cannot contain ~, $$, double quotes, tabs or line breaks.");
            }

            string approvals = $"lower(transid) = {Q(TransType.ToLowerInvariant())} and lower(keyvalue) = {Q(GetFieldValue(keyField, 1).ToLowerInvariant())}"
                + " and lower(tasktype) <> 'make'";
            int before = await _db.GetDataRowCountAsync("AxActiveTasks", "*", approvals, string.Empty);
            await SaveAmendAsync();
            AxDataAmended = true;
            if (_pegContext?.StartError == null && await _db.GetDataRowCountAsync("AxActiveTasks", "*", approvals, string.Empty) <= before)
            {
                throw new FormDataStoreException("No approval task was created for this change, so it was not saved.");
            }
        }

        private static bool HasAmendSeparator(string? value) =>
            value != null && (value.IndexOfAny(new[] { '~', '"', '\t', '\r', '\n' }) >= 0 || value.Contains("$$", StringComparison.Ordinal));

        /// <summary>FetchAmendForLoadData: sets the read-only flag and PEG status of a transaction with an amendment.</summary>
        public async Task FetchAmendForLoadDataAsync()
        {
            Log.Debug("Storedata/Executing FetchAmendForLoadData...");
            await InitPegAsync();
            if (!PegAssigned)
            {
                Log.Debug("Storedata/FetchAmendForLoadData/ AxPEG is not assigned.");
                return;
            }

            _pegContext!.GetFieldValue = GetFieldValue;
            _pegContext.EvaluateExpression = SDEvaluateExpr;
            _pegContext.RegisterVariable = SDRegVarToParser;
            PushSessionState();
            await AxPeg!.FetchAmendForLoadDataAsync(_pegContext);
            PullSessionState();
        }

        /// <summary>
        /// PushSaveDataToQueue: when the form's a31 node sets savemode 'Database and API queue',
        /// the transaction is sent as a rapid-save payload to the API queue.
        /// </summary>
        public async Task PushSaveDataToQueueAsync()
        {
            await InitPegAsync();
            if (!PegAssigned)
            {
                Log.Debug("Storedata/PushSaveDataToQueue/ AxPEG is not assigned.");
                return;
            }

            string saveMode = string.Empty;
            string apiQueueName = string.Empty;
            try
            {
                (saveMode, apiQueueName, _) = ReadA31NodesFromXml(StructDef.Xml);
            }
            catch (Exception e)
            {
                Log.Debug("Storedata/PushSaveDataToQueue/ ReadA31NodesFromXML Error : {Message}", e.Message);
            }

            if (saveMode.ToLowerInvariant() != "database and api queue")
            {
                return;
            }

            string payload = ConvertSDtoRapidSaveInputJson();
            if (payload == string.Empty)
            {
                Log.Debug("Storedata/PushSaveDataToQueue/ queue message for save is empty.");
            }
            else
            {
                await AxPeg!.PushSaveDataToQueueAsync(_pegContext!, apiQueueName, payload);
            }
        }

        /// <summary>
        /// ReadA31NodesFromXML: the first root child with cat="tstruct" that has an a31 node gives
        /// savemode (attribute), apiqueuename and savequeuename (child text; '' when missing).
        /// A missing savemode attribute raised in the Pascal (Null variant to string).
        /// </summary>
        public static (string SaveMode, string ApiQueueName, string SaveQueueName) ReadA31NodesFromXml(string xml)
        {
            var doc = new XmlDocument { PreserveWhitespace = false, XmlResolver = null };
            doc.LoadXml(xml);
            XmlElement root = doc.DocumentElement ?? throw new XmlException("The form definition has no root node.");
            foreach (XmlElement parent in root.ChildNodes.OfType<XmlElement>())
            {
                if (!parent.HasAttribute("cat") || parent.GetAttribute("cat") != "tstruct")
                {
                    continue;
                }

                XmlElement? a31 = parent.ChildNodes.OfType<XmlElement>().FirstOrDefault(node => node.Name == "a31");
                if (a31 == null)
                {
                    continue;
                }

                if (!a31.HasAttribute("savemode"))
                {
                    throw new InvalidOperationException("Could not convert variant of type (Null) into type (String)");
                }

                string ChildText(string name) =>
                    a31.ChildNodes.OfType<XmlElement>().FirstOrDefault(node => node.Name == name)?.InnerText ?? string.Empty;

                return (a31.GetAttribute("savemode"), ChildText("apiqueuename"), ChildText("savequeuename"));
            }

            return (string.Empty, string.Empty, string.Empty);
        }

        /// <summary>
        /// ConvertSDtoRapidSaveInputJSON: the transaction as a rapid-save request
        /// ({"rapidsave":{..., "dataarray":{"data1":{"dc1":{"row1":{...}}, "mode", ...}}}}).
        /// FieldList is sorted for save first. A new 'dcN' object starts when the frame changes
        /// and a new 'rowN' object when the row changes, so a frame whose first row number equals
        /// the previous frame's last row adds its fields to that previous row object, as in the
        /// Pascal. mode, keyvalue and recordid follow the first dc. Errors give ''.
        /// </summary>
        public string ConvertSDtoRapidSaveInputJson()
        {
            try
            {
                Log.Debug("Storedata/ConvertSDtoRapidSaveInputJSON starts.");
                var data = new JsonNode()
                    .Add("axpapp", Settings.ConnectionName)
                    .Add("username", UserName)
                    .Add("trace", string.Empty)
                    .Add("transid", TransType)
                    .Add("keyfield", string.Empty)
                    .Add("primaryfield", string.Empty);
                var data1 = new JsonNode();

                DelphiList.QuickSort(FieldList, SortFieldListSave);
                AfterSort();

                bool first = true;
                int oldFrameNo = 0;
                int oldRowNo = 0;
                JsonNode? dc = null;
                JsonNode? row = null;
                foreach (FieldRec rec in FieldList)
                {
                    if (rec.FrameNo != oldFrameNo)
                    {
                        dc = new JsonNode();
                        data1.Add("dc" + rec.FrameNo, dc);
                        oldFrameNo = rec.FrameNo;
                    }

                    if (rec.RowNo != oldRowNo)
                    {
                        row = new JsonNode();
                        dc!.Add("row" + rec.RowNo, row);
                        oldRowNo = rec.RowNo;
                    }

                    row!.Add(rec.FieldName, rec.Value);
                    if (first)
                    {
                        data1.Add("mode", rec.RecordId == 0 ? "new" : "edit");
                        data1.Add("keyvalue", string.Empty);
                        data1.Add("recordid", rec.RecordId == 0 ? "0" : FloatToStr(rec.RecordId));
                        first = false;
                    }
                }

                data.Add("dataarray", new JsonNode().Add("data1", data1));
                string result = new JsonNode().Add("rapidsave", data).ToJson().ToString();
                Log.Debug("Storedata/ConvertSDtoRapidSaveInputJSON/ result : {Result}", result);
                return result;
            }
            catch (Exception e)
            {
                Log.Debug("Storedata/ConvertSDtoRapidSaveInputJSON/ Error : {Message}", e.Message);
                return string.Empty;
            }
        }

        /// <summary>gf.bAxPegReadOnlyTrans and gf.sAxPegStatus are session state AxPEG reads and sets.</summary>
        private void PushSessionState()
        {
            _pegContext!.AxPegReadOnlyTrans = AxPegReadOnlyTrans;
            _pegContext.AxPegStatus = AxPegStatus;
        }

        private void PullSessionState()
        {
            AxPegReadOnlyTrans = _pegContext!.AxPegReadOnlyTrans;
            AxPegStatus = _pegContext.AxPegStatus;
        }

        /// <summary>
        /// A TJSONObject that is filled after it was added to its parent (the Pascal added the dc
        /// and row objects first and their pairs later). Serialized through PegJsonObject.
        /// </summary>
        private sealed class JsonNode
        {
            private readonly List<(string Name, object Value)> _pairs = new();

            public JsonNode Add(string name, string value)
            {
                _pairs.Add((name, value));
                return this;
            }

            public JsonNode Add(string name, JsonNode value)
            {
                _pairs.Add((name, value));
                return this;
            }

            public PegJsonObject ToJson()
            {
                var json = new PegJsonObject();
                foreach ((string name, object value) in _pairs)
                {
                    if (value is JsonNode node)
                    {
                        json.Add(name, node.ToJson());
                    }
                    else
                    {
                        json.Add(name, (string)value);
                    }
                }

                return json;
            }
        }
    }
}
