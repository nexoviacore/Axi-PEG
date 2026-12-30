using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using AxPeg.Services.Interfaces;
using AxPeg.Dtos.Request;
using AxPeg.Dtos.Response;
using AxPeg.Services.PegRest;
using ARMCommon.Interface;
using ARMCommon.Model;

namespace AxPeg.Controllers
{
    [ApiController]
    [Authorize]
    [Route("api/v1/[controller]")]
    public class SBPegRestController : ControllerBase
    {
        private readonly IAxPegEngine _peg;
        private readonly AsbPegRestEngine _rest;
        private readonly IAsbSession _session;
        private readonly IARMLogTraceService _trace;

        public SBPegRestController(IAxPegEngine peg, AsbPegRestEngine rest, IAsbSession session, IARMLogTraceService trace)
        {
            _peg = peg;
            _rest = rest;
            _session = session;
            _trace = trace;
        }

        [HttpPost("CanInitiate")]
        public async Task<IActionResult> CanInitiate([FromBody] InitiateRequest request)
        {
            StartTrace(request.Trace, "CanInitiate", request);
            (string? appName, IActionResult? sessionError) = await SessionAppAsync(request.ARMSessionId, request.Trace, "CanInitiate");
            if (sessionError != null)
            {
                return sessionError;
            }

            bool canInitiate = await _peg.CanInitiateAsync(appName!, request.ProcessName, request.TaskName, request.IndexNo, request.KeyValue);
            ServiceResponse<bool> response = canInitiate
                ? ServiceResponse<bool>.Ok(true, "Can initiate PEG task.")
                : ServiceResponse<bool>.Fail("PEG task cannot be initiated (Active record already exists).");
            response.Trace = await TraceUrlAsync(request.Trace, "CanInitiate", response);
            return canInitiate ? Ok(response) : BadRequest(response);
        }

        [HttpGet("IsV2Process")]
        public async Task<IActionResult> IsV2Process([FromQuery(Name = "ARMSessionId")] string? armSessionId, [FromQuery] string processName,
            [FromQuery(Name = "Trace")] bool trace = false)
        {
            StartTrace(trace, "IsV2Process", new { processName });
            (string? appName, IActionResult? sessionError) = await SessionAppAsync(armSessionId, trace, "IsV2Process");
            if (sessionError != null)
            {
                return sessionError;
            }

            bool isV2 = await _peg.IsPEGV2ProcessAsync(appName!, processName);
            ServiceResponse<bool> response = ServiceResponse<bool>.Ok(isV2, $"Checked process version. V2: {isV2}");
            response.Trace = await TraceUrlAsync(trace, "IsV2Process", response);
            return Ok(response);
        }

        // ---- TASBPegObj (uASBPegRestObj.pas) ------------------------------------------------
        // Each route takes the ARM AxPut shape: {"ARMSessionId": "...", "Trace": true|false,
        // "<servicecall>": {...fields}} with the AxAuth bearer token. axpapp, username and password
        // come from the ARM session and status is the route's (ARM ARMPEG.cs values), so the caller
        // sends none of them. The Pascal request ({"<servicecall>":{...}}) is rebuilt and the
        // engine's JSON answered as is, with no ServiceResponse wrapper (errors in the body, HTTP
        // 200), except the AxPut session errors (HTTP 400). Trace adds "trace" (a URL), as ARM does.

        [HttpPost("GetMetaData")]
        public Task<IActionResult> GetMetaData([FromBody] GetMetaDataRequest request) =>
            Answer(request, "getmetadata", request.GetMetaData, null, _rest.GetMetaDataAsync);

        [HttpPost("AxApprove")]
        public Task<IActionResult> AxApprove([FromBody] AxApproveRequest request) =>
            Answer(request, "axapprove", request.AxApprove, "approved", _rest.AxApproveAsync);

        [HttpPost("AxReject")]
        public Task<IActionResult> AxReject([FromBody] AxRejectRequest request) =>
            Answer(request, "axreject", request.AxReject, "rejected", _rest.AxRejectAsync);

        [HttpPost("AxCheck")]
        public Task<IActionResult> AxCheck([FromBody] AxCheckRequest request) =>
            Answer(request, "axcheck", request.AxCheck, "checked", _rest.AxCheckAsync);

        [HttpPost("AxForward")]
        public Task<IActionResult> AxForward([FromBody] AxForwardRequest request) =>
            Answer(request, "axforward", request.AxForward, "forwarded", _rest.AxForwardAsync);

        [HttpPost("AxReturn")]
        public Task<IActionResult> AxReturn([FromBody] AxReturnRequest request) =>
            Answer(request, "axreturn", request.AxReturn, "returned", _rest.AxReturnAsync);

        [HttpPost("AxSend")]
        public Task<IActionResult> AxSend([FromBody] AxSendRequest request) =>
            Answer(request, "axsend", request.AxSend, "checked", _rest.AxSendAsync);

        [HttpPost("AxWithdraw")]
        public Task<IActionResult> AxWithdraw([FromBody] AxWithdrawRequest request) =>
            Answer(request, "axwithdraw", request.AxWithdraw, "withdrawn", _rest.AxWithdrawAsync);

        [HttpPost("AxSkip")]
        public Task<IActionResult> AxSkip([FromBody] AxSkipRequest request) =>
            Answer(request, "axskip", request.AxSkip, "skipped", _rest.AxSkipAsync);

        [HttpPost("AxRecall")]
        public Task<IActionResult> AxRecall([FromBody] AxRecallRequest request) =>
            Answer(request, "axrecall", request.AxRecall, "recalled", _rest.AxRecallAsync);

        /// <summary>Starts PEG for a record another service saved (ARM's AxPut); not a TASBPegObj call.</summary>
        [HttpPost("AxPegInitiate")]
        public Task<IActionResult> AxPegInitiate([FromBody] AxPegInitiateRequest request) =>
            Answer(request, "axpeginitiate", request.AxPegInitiate, null, _rest.AxPegInitiateAsync);

        /// <summary>Holds an edit of an amendment form for approval, for ARM's AxPut; not a TASBPegObj call.</summary>
        [HttpPost("AxPegSaveAmend")]
        public Task<IActionResult> AxPegSaveAmend([FromBody] AxPegSaveAmendRequest request) =>
            Answer(request, "axpegsaveamend", request.AxPegSaveAmend, null, _rest.AxPegSaveAmendAsync);

        /// <summary>The axpeg and axamend objects of Axpert's LoadData, for ARM's AxGet; not a TASBPegObj call.</summary>
        [HttpPost("AxPegLoadStatus")]
        public Task<IActionResult> AxPegLoadStatus([FromBody] AxPegLoadStatusRequest request) =>
            Answer(request, "axpegloadstatus", request.AxPegLoadStatus, null, _rest.AxPegLoadStatusAsync);

        /// <summary>Delphi's TJSONObject.ToString does not escape non-ASCII text or HTML characters.</summary>
        private static readonly JsonSerializerOptions LegacyJson = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

        /// <summary>The action fields as legacy request keys; unset fields are left out, as an absent key.</summary>
        private static readonly JsonSerializerOptions SectionJson = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

        /// <summary>
        /// Rebuilds the legacy request and answers the engine's JSON as text. A nil TJSONObject
        /// (an answer the Pascal could not parse) is written as null.
        /// </summary>
        private async Task<IActionResult> Answer(PegArmRequest armRequest, string serviceCall, object? fields, string? status,
            Func<JsonObject, Task<JsonObject?>> call)
        {
            string? armSessionId = armRequest.ARMSessionId;
            JsonObject section = fields == null ? new JsonObject() : JsonSerializer.SerializeToNode(fields, SectionJson)!.AsObject();
            // ARM's top-level Trace, or the legacy "trace": "true" inside the action object.
            bool trace = armRequest.Trace
                || (section["trace"] is JsonValue legacyTrace && string.Equals(legacyTrace.ToString(), "true", StringComparison.OrdinalIgnoreCase));
            if (status != null)
            {
                section["status"] = status;
            }

            // Only the caller's section is logged: the rebuilt request carries the session password.
            StartTrace(trace, serviceCall, section);

            // Session checks as ARM's AxPut (AxPutController / AxPutService): same messages, HTTP 400.
            if (string.IsNullOrEmpty(armSessionId))
            {
                return await MissingSessionAsync(trace, serviceCall);
            }

            (JsonObject? request, string error) = await _session.FromArmRequestAsync(armSessionId, section, serviceCall);
            if (request == null)
            {
                return await InvalidSessionAsync(error, trace, serviceCall);
            }

            JsonObject? result = await call(request);
            if (trace)
            {
                // As ARM's APIs: the trace URL rides in the answer ("trace"); a null answer gets an object for it.
                result ??= new JsonObject();
                result["trace"] = await TraceUrlAsync(true, serviceCall, result);
            }

            return Content(result?.ToJsonString(LegacyJson) ?? "null", "application/json");
        }

        /// <summary>The application of the ARM session (APPNAME, as ARM's AxPut reads it), or AxPut's session error.</summary>
        private async Task<(string? AppName, IActionResult? Error)> SessionAppAsync(string? armSessionId, bool trace, string route)
        {
            if (string.IsNullOrEmpty(armSessionId))
            {
                return (null, await MissingSessionAsync(trace, route));
            }

            string? appName = await _session.SessionAppNameAsync(armSessionId);
            return appName == null ? (null, await InvalidSessionAsync(AsbCommonObj.InvalidSessionMessage, trace, route)) : (appName, null);
        }

        /// <summary>AxPutController's answer when ARMSessionId is empty (HTTP 400).</summary>
        private async Task<ContentResult> MissingSessionAsync(bool trace, string route)
        {
            var missing = new ARMResult();
            missing.result.Add("status", false);
            missing.result.Add("messagetype", "Custom");
            missing.result.Add("message", "Required fields : 'ARMSessionId' cannot be empty.");
            return await ArmBadRequestAsync(missing, trace, route);
        }

        /// <summary>AxPutController's answer when the session is not valid (HTTP 400).</summary>
        private async Task<ContentResult> InvalidSessionAsync(string message, bool trace, string route)
        {
            var invalid = new ARMResult();
            invalid.result.Add("messagetype", "Custom");
            invalid.result.Add("message", message);
            return await ArmBadRequestAsync(invalid, trace, route);
        }

        private async Task<ContentResult> ArmBadRequestAsync(ARMResult result, bool trace, string route)
        {
            if (trace)
            {
                _trace.LogError(result.result["message"]?.ToString() ?? string.Empty);
                result.result.Add("trace", await TraceUrlAsync(true, route, null));
            }

            return ArmBadRequest(result);
        }

        /// <summary>ARMResult keeps its values in a field, so it is written with Newtonsoft, as ARM does.</summary>
        private static ContentResult ArmBadRequest(ARMResult result) =>
            new() { StatusCode = 400, ContentType = "application/json", Content = Newtonsoft.Json.JsonConvert.SerializeObject(result) };

        /// <summary>Turns the request's trace log on (ARM's EnableTracing) and logs what the caller sent.</summary>
        private void StartTrace(bool trace, string route, object? input)
        {
            _trace.EnableTracing(trace);
            if (trace)
            {
                _trace.LogMessage($"[AxPeg {route}] Input", JsonSerializer.Serialize(input, LegacyJson));
            }
        }

        /// <summary>
        /// Writes the trace log to Logs/AxPeg-&lt;route&gt;_&lt;time&gt;_&lt;guid&gt;.html and answers its URL
        /// (ARM's GetTraceFile, served by TraceFileController), or null when the request did not ask for Trace.
        /// </summary>
        private async Task<string?> TraceUrlAsync(bool trace, string route, object? output)
        {
            if (!trace)
            {
                return null;
            }

            if (output != null)
            {
                _trace.LogMessage($"[AxPeg {route}] Output", JsonSerializer.Serialize(output, LegacyJson));
            }

            return await _trace.GetTraceFile($"AxPeg-{route}");
        }
    }
}
