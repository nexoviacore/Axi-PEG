using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;

namespace AxPeg.Services.Peg.Actions
{
    /// <summary>
    /// Request-local state for one TAxPEGActions call (ADR 0004). Replaces the TAxPEGActions
    /// instance fields and the Axpert objects it was handed: the request TJSONObject
    /// (JsonObject), TStructDef (Sdef), the form runtime (ASBDataObj / dbCall) and gf.UserName.
    /// </summary>
    public sealed class PegActionsContext
    {
        // ---- Host-supplied inputs ---------------------------------------------------

        /// <summary>gf.UserName: the user of the Axpert session that runs the action.</summary>
        public string SessionUserName { get; set; } = string.Empty;

        /// <summary>TransType (public field set by the caller).</summary>
        public string TransType { get; set; } = string.Empty;

        /// <summary>bIsAmendment / bIsPEGAttached, set by TAxPEG before it calls the actions.</summary>
        public bool IsAmendment { get; set; }
        public bool IsPEGAttached { get; set; }

        /// <summary>bautoapproval: the action is an automatic approval.</summary>
        public bool AutoApproval { get; set; }

        public bool IsPEGRemindEscalateV2 { get; set; }
        public bool IsPEGApprovalOnSave { get; set; }

        /// <summary>dbm.connection.ConnectionName: the Axpert application (axpapp) of the session.</summary>
        public string AppName { get; set; } = string.Empty;

        /// <summary>dbm.gf.DoDebug.Active: the session traces (sets trace/seed in generated requests).</summary>
        public bool DebugActive { get; set; }

        /// <summary>gf.ShortDateFormat / LongTimeFormat in Delphi syntax.</summary>
        public string ShortDateFormat { get; set; } = "dd/mm/yyyy";
        public string LongTimeFormat { get; set; } = "hh:nn:ss";

        /// <summary>
        /// The ASBDataObj passed in as Object_ASBDataObj, when the call came from a form save.
        /// Null starts a fresh form runtime (the Init "ImportData" branch).
        /// </summary>
        public IPegFormSession? HostFormSession { get; set; }

        // ---- Request ----------------------------------------------------------------

        /// <summary>JsonObject: the request payload, e.g. {"axapprove": {...}}.</summary>
        public JsonObject Request { get; set; } = new();

        /// <summary>servicename.</summary>
        public string ServiceName { get; set; } = string.Empty;

        /// <summary>axUserName: the user named in the request.</summary>
        public string UserName { get; set; } = string.Empty;

        /// <summary>axPassword: read from the request by AxForward, AxReturn and AxRecall only.</summary>
        public string Password { get; set; } = string.Empty;

        /// <summary>tfile (trace flag).</summary>
        public string Trace { get; set; } = string.Empty;

        // ---- Axpert objects ---------------------------------------------------------

        /// <summary>dbCall: the form runtime of the transaction being saved; null until SaveForm opens it.</summary>
        public IPegFormSession? Form { get; set; }

        /// <summary>Sdef: the form definition of the task's transaction.</summary>
        public PegStructInfo? Struct { get; set; }

        /// <summary>tcstr: structure access ('' until checked; 'd' when unchecked).</summary>
        public string AccessString { get; set; } = string.Empty;

        // ---- Workflow state (instance fields) ---------------------------------------

        public string GlobKeyValue { get; set; } = string.Empty;
        public string GlobTaskId { get; set; } = string.Empty;
        public string PEGNextTasks { get; set; } = string.Empty;
        public bool HasTstructData { get; set; }
        public bool IsTaskSkipped { get; set; }

        /// <summary>bIsPEGV2: always true in the Pascal constructor, so the V1 paths are unreachable.</summary>
        public bool IsPEGV2 { get; set; } = true;

        /// <summary>
        /// The request is served by TASBPegObj (uASBPegRestObj), whose copies of the task routines
        /// are an older fork of TAxPEGActions: axrecall is not a return, task inserts have no
        /// usebusinessdatelogic and no assignto 7, the grouped-index lookups filter by transid,
        /// returns fall back to any transid, the axpeg_ status of a withdrawal is 6, and orphan
        /// auto approval runs on a new actions object. Set by AsbPegRestEngine.Create.
        /// </summary>
        public bool AsbRestCopy { get; set; }

        public bool CurTaskIsSubTask { get; set; }
        public bool IsParentTask { get; set; }
        public bool IsFinalApproval { get; set; }

        /// <summary>bAddPublishRMQObjtoList: queue notifications until PushMessagesToRMQ (set per action).</summary>
        public bool AddPublishRMQObjToList { get; set; }

        public bool IsAmendmentProcess { get; set; }
        public bool AxSend { get; set; }
        public bool IsTaskNotification { get; set; }
        public List<PegNotification> PendingNotifications { get; } = new();

        /// <summary>The template mails of the request; child contexts share it.</summary>
        public PegMailOutbox MailOutbox { get; init; } = new();

        /// <summary>
        /// PushMessagesToRMQ keeps the queued notifications: set by a caller that commits after
        /// the action and publishes them itself (the TAxPEGActions copies committed first).
        /// </summary>
        public bool HoldQueuedNotifications { get; set; }

        public string AxTaskPriorIndex { get; set; } = "0";
        public string AxTaskPriorTask { get; set; } = string.Empty;
        public string AxTaskPriorUserName { get; set; } = string.Empty;
        public string AxTaskInitiator { get; set; } = string.Empty;
        public string AxTaskToUser { get; set; } = string.Empty;
        public string AxReturnToUserName { get; set; } = string.Empty;
        public string AxSubTasksParentTask { get; set; } = string.Empty;
        public string AxGroupWithPriorIndex { get; set; } = string.Empty;
        public string PEGTaskEventDateTime { get; set; } = string.Empty;
        public string AxSendToActor { get; set; } = string.Empty;
        public string AxSendToComments { get; set; } = string.Empty;
        public string AxRecordId { get; set; } = string.Empty;
        public string AxBulkStatusReason { get; set; } = string.Empty;
        public string AxBulkStatusText { get; set; } = string.Empty;
        public string GlobStatusReason { get; set; } = string.Empty;
        public string GlobStatusText { get; set; } = string.Empty;

        /// <summary>sPEG_aprvNfwd_NextTaskName (approve and forward to a named next task).</summary>
        public string PEGAprvNfwdNextTaskName { get; set; } = string.Empty;

        /// <summary>sPEG_ReturnLvl_TaskName (AxReturn to a named level).</summary>
        public string PEGReturnLvlTaskName { get; set; } = string.Empty;

        /// <summary>gf.MailFrom / MailUserId / MailPassword, set by GetUserMailID for the mail sender.</summary>
        public string MailFrom { get; set; } = string.Empty;
        public string MailUserId { get; set; } = string.Empty;
        public string MailPassword { get; set; } = string.Empty;

        /// <summary>Sdef.GetField(name) is assigned.</summary>
        public bool StructHasField(string fieldName) =>
            Struct != null && Struct.Fields.Any(field => string.Equals(field.FieldName, fieldName, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The parts of TStructDef the actions read.</summary>
    public sealed record PegStructInfo(string TransId, string PrimaryTable, IReadOnlyList<PegFormField> Fields)
    {
        public bool IsAmendmentEnabled { get; set; }
        public bool IsPegAttached { get; set; }
    }
}
