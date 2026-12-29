using System;
using System.Collections.Generic;
using System.Linq;

namespace AxPeg.Services.Peg
{
    /// <summary>
    /// A form field as the Pascal TStructDef exposed it to TAxPEG (structdef.flds).
    /// </summary>
    public sealed record PegFormField(string FieldName, int FrameNo, bool Hidden);

    /// <summary>
    /// Request-local state for one PEG evaluation (ADR 0004).
    /// Replaces the TAxPEG instance fields plus the Axpert runtime objects the Pascal
    /// received from its host: TStructDef (form definition), the TEval parser,
    /// the GetFieldValue/SDEvaluateExpr/SDRegVarToParser callbacks and gf.UserName.
    /// </summary>
    public sealed class PegContext
    {
        // ---- Host-supplied inputs (Pascal public fields / structdef) ----

        /// <summary>Current form transid (TAxPEG.TransType).</summary>
        public string TransType { get; set; } = string.Empty;

        /// <summary>Logged-in user (structdef.axprovider.dbm.gf.UserName).</summary>
        public string UserName { get; set; } = string.Empty;

        /// <summary>The Axpert application of the session (dbm.connection.ConnectionName).</summary>
        public string AppName { get; set; } = string.Empty;

        /// <summary>
        /// The form runtime of the save that started the evaluation (Object_ASBDataObj), handed
        /// to TAxPEGActions; null when the host has none.
        /// </summary>
        public Actions.IPegFormSession? HostFormSession { get; set; }

        /// <summary>Primary table of the current form (structdef.PrimaryTable).</summary>
        public string PrimaryTable { get; set; } = string.Empty;

        /// <summary>Record id of the record just saved (TAxPEG.LastSavedRecordId).</summary>
        public double LastSavedRecordId { get; set; }

        public bool IsPegAttached { get; set; }
        public bool IsAmendmentEnabled { get; set; }
        public bool IsPEGApprovalOnSave { get; set; }

        /// <summary>Form fields in definition order (structdef.flds).</summary>
        public IReadOnlyList<PegFormField> Fields { get; set; } = Array.Empty<PegFormField>();

        /// <summary>GetFieldValue(FieldName, RowNo). Null behaves like an unassigned callback.</summary>
        public Func<string, int, string>? GetFieldValue { get; set; }

        /// <summary>SDEvaluateExpr / Parser.Evaluate. Null makes EvalExpr return '' as the Pascal did.</summary>
        public Func<string, string>? EvaluateExpression { get; set; }

        /// <summary>SDRegVarToParser / Parser.RegisterVar(name, type, value).</summary>
        public Action<string, string, string>? RegisterVariable { get; set; }

        /// <summary>Parser.GetVarValue(name).</summary>
        public Func<string, string>? GetParserVarValue { get; set; }

        /// <summary>
        /// Parser.Varlist with Parser.VarTypeStr: every parser variable with its type character,
        /// in registration order. TAxAmend.StoreParserList saves them with the amendment.
        /// </summary>
        public Func<IReadOnlyList<KeyValuePair<string, string>>>? GetParserVarList { get; set; }

        /// <summary>
        /// FormDataStoreObject: the store data of the save, handed to TAxAmend.SaveAmend (its field
        /// list and record id list are what the amendment stores). Null means not assigned.
        /// </summary>
        public Storage.FormDataStore? FormDataStoreObject { get; set; }

        /// <summary>delrowsnode: the client's &lt;delrows&gt; node of the save (rows the user deleted).</summary>
        public System.Xml.Linq.XElement? DelRowsNode { get; set; }

        /// <summary>gf.sessionid: the Axpert session of the user, written to AxAmend.usersession.</summary>
        public string SessionId { get; set; } = string.Empty;

        /// <summary>Axpert gf.ShortDateFormat.ShortDateFormat, in Delphi syntax.</summary>
        public string ShortDateFormat { get; set; } = "dd/mm/yyyy";

        /// <summary>Axpert gf.ShortDateFormat.LongTimeFormat, in Delphi syntax.</summary>
        public string LongTimeFormat { get; set; } = "hh:nn:ss";

        // Cancellation details (sCancelRemarks / sCancelledBy / sCancelledOn)
        public string CancelRemarks { get; set; } = string.Empty;
        public string CancelledBy { get; set; } = string.Empty;
        public string CancelledOn { get; set; } = string.Empty;

        // ---- Workflow state (TAxPEG private fields), defaults from TAxPEG.create ----

        public string PEGGlobalKeyValue { get; set; } = string.Empty;
        public string PEGTaskEventDateTime { get; set; } = string.Empty;
        public string CurMakeTasksParent { get; set; } = string.Empty;
        public string AxGroupWithPriorIndex { get; set; } = string.Empty;
        public string CurrentPEGInitiator { get; set; } = string.Empty;

        public bool IsCurrentPEGTask { get; set; }

        /// <summary>The Pascal constructor sets this to True and nothing sets it back to False.</summary>
        public bool IsPEGV2 { get; set; } = true;

        public bool IsFirstMake { get; set; } = true;
        public bool CurMakeIsSubTask { get; set; }
        public bool IsParentTask { get; set; }
        public bool AddPublishRMQObjToList { get; set; } = true;
        public bool IsAmendment { get; set; }
        public bool AutoApproval { get; set; }
        public bool IsTaskNotification { get; set; }

        /// <summary>PublishMsgObjList: queued RabbitMQ publish requests.</summary>
        public List<PegNotification> PendingNotifications { get; } = new();

        /// <summary>
        /// The first error the engine logged and swallowed, as the Pascal did, while starting a
        /// process. A host that owns the transaction reads it and rolls back instead of committing
        /// a half-started process.
        /// </summary>
        public Exception? StartError { get; private set; }

        /// <summary>Keeps the first swallowed error (see <see cref="StartError"/>).</summary>
        public void NoteStartError(Exception error) => StartError ??= error;

        /// <summary>IsPegEdit: the form allows editing while PEG is active (host input).</summary>
        public bool IsPegEdit { get; set; }

        /// <summary>bIsPEGAttached: copied from IsPegAttached for the TAxPEGActions calls and SaveAmend.</summary>
        public bool PEGAttachedForActions { get; set; }

        // Status flags set by GetProcessStatusNew (pegLastApproved, bPEGRejectedOrReturned ...).
        public bool PegLastApproved { get; set; }
        public bool PEGRejectedOrReturned { get; set; }
        public bool PEGWithdrawn { get; set; }
        public bool PEGRecalled { get; set; }

        /// <summary>
        /// gf.bAxPegReadOnlyTrans: Axpert session state, passed in and read back by the host.
        /// IsPegTaskInitiated and FetchAmendForLoadData set it.
        /// </summary>
        public bool AxPegReadOnlyTrans { get; set; }

        /// <summary>gf.sAxPegStatus: the amendment and PEG status string sent to the client.</summary>
        public string AxPegStatus { get; set; } = string.Empty;

        /// <summary>Normalised dbm.Connection.DbType ('oracle', 'postgre', 'ms sql', 'mysql').</summary>
        public string DbType { get; set; } = string.Empty;

        public bool HasField(string fieldName) =>
            Fields.Any(field => string.Equals(field.FieldName, fieldName, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The data a TPublishToRMQ object was created with in PublishMessageToRMQ.</summary>
    public sealed record PegNotification(
        string TaskId,
        string TransId,
        string ProcessName,
        string TaskName,
        string KeyField,
        string KeyValue,
        bool Remind,
        bool Escalate,
        bool Notification,
        bool UseBusinessDateLogic,
        bool IsTaskNotification,
        bool IsPEGV2,
        string RecordId = "", // the record the notification is about (the payload's recordid)
        string ServiceName = ""); // sServiceName: picks the post-notification template of the action
}
