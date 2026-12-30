using System.Collections.Generic;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace AxPeg.Dtos.Request
{
    // The PEG action routes take the ARM AxPut shape: ARMSessionId at the top level, next to the
    // action object ({"ARMSessionId": "...", "axapprove": {...}}). axpapp, username, password,
    // seed and s come from the ARM session, and status is set by the route, so none is listed.
    // Field names are the legacy request keys the engine reads.

    /// <summary>The fields of a workflow action ({"axapprove": {...}} and the other task actions).</summary>
    public sealed class PegActionFields
    {
        [JsonPropertyName("trace")] public string? Trace { get; set; }
        [JsonPropertyName("transid")] public string? TransId { get; set; }
        [JsonPropertyName("taskid")] public string? TaskId { get; set; }
        [JsonPropertyName("taskname")] public string? TaskName { get; set; }
        [JsonPropertyName("processname")] public string? ProcessName { get; set; }
        [JsonPropertyName("keyfield")] public string? KeyField { get; set; }
        [JsonPropertyName("keyvalue")] public string? KeyValue { get; set; }
        [JsonPropertyName("recordid")] public string? RecordId { get; set; }
        [JsonPropertyName("statusreason")] public string? StatusReason { get; set; }
        [JsonPropertyName("statustext")] public string? StatusText { get; set; }
        [JsonPropertyName("nextleveltask")] public string? NextLevelTask { get; set; }
        [JsonPropertyName("ispeg")] public string? IsPeg { get; set; }
        [JsonPropertyName("isamendment")] public string? IsAmendment { get; set; }
        [JsonPropertyName("returnto")] public string? ReturnTo { get; set; }
        [JsonPropertyName("returnleveltask")] public string? ReturnLevelTask { get; set; }
        [JsonPropertyName("sendtouser")] public string? SendToUser { get; set; }
        [JsonPropertyName("sendtoactor")] public string? SendToActor { get; set; }
        [JsonPropertyName("comments")] public string? Comments { get; set; }
        [JsonPropertyName("bulkapprove")] public string? BulkApprove { get; set; }
        [JsonPropertyName("userdata")] public JsonObject? UserData { get; set; }

        /// <summary>Any other key the caller sends is passed to the engine unchanged.</summary>
        [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; set; }
    }

    /// <summary>The fields of GetMetaData ({"getmetadata": {...}}).</summary>
    public sealed class PegMetaDataFields
    {
        [JsonPropertyName("trace")] public string? Trace { get; set; }
        [JsonPropertyName("processname")] public string? ProcessName { get; set; }
        [JsonPropertyName("taskname")] public string? TaskName { get; set; }

        [JsonExtensionData] public Dictionary<string, JsonElement>? Extra { get; set; }
    }

    /// <summary>
    /// The top-level keys every PEG route takes, as ARM's AxPut: the ARM session and Trace
    /// (true answers a "trace" URL to an HTML log of the request's SQL, as ARM's APIs do).
    /// </summary>
    public abstract class PegArmRequest
    {
        [JsonPropertyName("ARMSessionId")] public string? ARMSessionId { get; set; }
        [JsonPropertyName("Trace")] public bool Trace { get; set; }
    }

    public sealed class GetMetaDataRequest : PegArmRequest
    {
        [JsonPropertyName("getmetadata")] public PegMetaDataFields? GetMetaData { get; set; }
    }

    /// <summary>The fields of AxPegInitiate ({"axpeginitiate": {...}}): the record ARM's AxPut saved.</summary>
    public sealed class PegInitiateFields
    {
        [JsonPropertyName("transid")] public string? TransId { get; set; }
        [JsonPropertyName("recordid")] public string? RecordId { get; set; }

        /// <summary>create or edit: what the save did.</summary>
        [JsonPropertyName("action")] public string? Action { get; set; }
    }

    public sealed class AxPegInitiateRequest : PegArmRequest
    {
        [JsonPropertyName("axpeginitiate")] public PegInitiateFields? AxPegInitiate { get; set; }
    }

    /// <summary>The fields of AxPegSaveAmend ({"axpegsaveamend": {...}}): an edit AxPut wants held for approval.</summary>
    public sealed class PegSaveAmendFields
    {
        [JsonPropertyName("transid")] public string? TransId { get; set; }
        [JsonPropertyName("recordid")] public string? RecordId { get; set; }

        /// <summary>AxPut's SubmitData: dc, row, field. Each row carries axrow_action and axp_recid.</summary>
        [JsonPropertyName("submitdata")] public Dictionary<string, Dictionary<string, Dictionary<string, string?>>>? SubmitData { get; set; }
    }

    public sealed class AxPegSaveAmendRequest : PegArmRequest
    {
        [JsonPropertyName("axpegsaveamend")] public PegSaveAmendFields? AxPegSaveAmend { get; set; }
    }

    /// <summary>The fields of AxPegLoadStatus ({"axpegloadstatus": {...}}): the record AxGet loaded.</summary>
    public sealed class PegLoadStatusFields
    {
        [JsonPropertyName("transid")] public string? TransId { get; set; }
        [JsonPropertyName("recordid")] public string? RecordId { get; set; }
    }

    public sealed class AxPegLoadStatusRequest : PegArmRequest
    {
        [JsonPropertyName("axpegloadstatus")] public PegLoadStatusFields? AxPegLoadStatus { get; set; }
    }

    public sealed class AxApproveRequest : PegArmRequest
    {
        [JsonPropertyName("axapprove")] public PegActionFields? AxApprove { get; set; }
    }

    public sealed class AxRejectRequest : PegArmRequest
    {
        [JsonPropertyName("axreject")] public PegActionFields? AxReject { get; set; }
    }

    public sealed class AxCheckRequest : PegArmRequest
    {
        [JsonPropertyName("axcheck")] public PegActionFields? AxCheck { get; set; }
    }

    public sealed class AxForwardRequest : PegArmRequest
    {
        [JsonPropertyName("axforward")] public PegActionFields? AxForward { get; set; }
    }

    public sealed class AxReturnRequest : PegArmRequest
    {
        [JsonPropertyName("axreturn")] public PegActionFields? AxReturn { get; set; }
    }

    public sealed class AxSendRequest : PegArmRequest
    {
        [JsonPropertyName("axsend")] public PegActionFields? AxSend { get; set; }
    }

    public sealed class AxWithdrawRequest : PegArmRequest
    {
        [JsonPropertyName("axwithdraw")] public PegActionFields? AxWithdraw { get; set; }
    }

    public sealed class AxSkipRequest : PegArmRequest
    {
        [JsonPropertyName("axskip")] public PegActionFields? AxSkip { get; set; }
    }

    public sealed class AxRecallRequest : PegArmRequest
    {
        [JsonPropertyName("axrecall")] public PegActionFields? AxRecall { get; set; }
    }
}
