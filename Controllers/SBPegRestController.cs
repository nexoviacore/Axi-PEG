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
using ARMCommon.Model;

namespace AxPeg.Controllers
{
    [ApiController]
    [Authorize]
    [Route("api/v1/[controller]")]
    public class SBPegRestController : ControllerBase
    {
        private readonly IAxPegService _pegService;
        private readonly AsbPegRestEngine _rest;
        private readonly IAsbSession _session;

        public SBPegRestController(IAxPegService pegService, AsbPegRestEngine rest, IAsbSession session)
        {
            _pegService = pegService;
            _rest = rest;
            _session = session;
        }

        [HttpPost("CanInitiate")]
        public async Task<IActionResult> CanInitiate([FromBody] InitiateRequest request)
        {
            (string? appName, IActionResult? sessionError) = await SessionAppAsync(request.ARMSessionId);
            if (sessionError != null)
            {
                return sessionError;
            }

            bool canInitiate = await _pegService.CanInitiatePEGAsync(appName!, request.ProcessName, request.TaskName, request.IndexNo, request.KeyValue);
            if (canInitiate)
            {
                return Ok(ServiceResponse<bool>.Ok(true, "Can initiate PEG task."));
            }
            return BadRequest(ServiceResponse<bool>.Fail("PEG task cannot be initiated (Active record already exists)."));
        }

        [HttpGet("IsV2Process")]
        public async Task<IActionResult> IsV2Process([FromQuery(Name = "ARMSessionId")] string? armSessionId, [FromQuery] string processName)
        {
            (string? appName, IActionResult? sessionError) = await SessionAppAsync(armSessionId);
            if (sessionError != null)
            {
                return sessionError;
            }

            bool isV2 = await _pegService.IsPEGV2ProcessAsync(appName!, processName);
            return Ok(ServiceResponse<bool>.Ok(isV2, $"Checked process version. V2: {isV2}"));
        }

        // ---- TASBPegObj (uASBPegRestObj.pas) ------------------------------------------------
        // Each route takes the ARM AxPut shape: {"ARMSessionId": "...", "<servicecall>": {...fields}}
        // with the AxAuth bearer token. axpapp, username and password come from the ARM session and
        // status is the route's (ARM ARMPEG.cs values), so the caller sends none of them. The
        // Pascal request ({"<servicecall>":{...}}) is rebuilt and the engine's JSON answered as is,
        // with no ServiceResponse wrapper (errors in the body, HTTP 200), except the AxPut session
        // errors (HTTP 400).

        [HttpPost("GetMetaData")]
        public Task<IActionResult> GetMetaData([FromBody] GetMetaDataRequest request) =>
            Answer(request.ARMSessionId, "getmetadata", request.GetMetaData, null, _rest.GetMetaDataAsync);

        [HttpPost("AxApprove")]
        public Task<IActionResult> AxApprove([FromBody] AxApproveRequest request) =>
            Answer(request.ARMSessionId, "axapprove", request.AxApprove, "approved", _rest.AxApproveAsync);

        [HttpPost("AxReject")]
        public Task<IActionResult> AxReject([FromBody] AxRejectRequest request) =>
            Answer(request.ARMSessionId, "axreject", request.AxReject, "rejected", _rest.AxRejectAsync);

        [HttpPost("AxCheck")]
        public Task<IActionResult> AxCheck([FromBody] AxCheckRequest request) =>
            Answer(request.ARMSessionId, "axcheck", request.AxCheck, "checked", _rest.AxCheckAsync);

        [HttpPost("AxForward")]
        public Task<IActionResult> AxForward([FromBody] AxForwardRequest request) =>
            Answer(request.ARMSessionId, "axforward", request.AxForward, "forwarded", _rest.AxForwardAsync);

        [HttpPost("AxReturn")]
        public Task<IActionResult> AxReturn([FromBody] AxReturnRequest request) =>
            Answer(request.ARMSessionId, "axreturn", request.AxReturn, "returned", _rest.AxReturnAsync);

        [HttpPost("AxSend")]
        public Task<IActionResult> AxSend([FromBody] AxSendRequest request) =>
            Answer(request.ARMSessionId, "axsend", request.AxSend, "checked", _rest.AxSendAsync);

        [HttpPost("AxWithdraw")]
        public Task<IActionResult> AxWithdraw([FromBody] AxWithdrawRequest request) =>
            Answer(request.ARMSessionId, "axwithdraw", request.AxWithdraw, "withdrawn", _rest.AxWithdrawAsync);

        [HttpPost("AxSkip")]
        public Task<IActionResult> AxSkip([FromBody] AxSkipRequest request) =>
            Answer(request.ARMSessionId, "axskip", request.AxSkip, "skipped", _rest.AxSkipAsync);

        [HttpPost("AxRecall")]
        public Task<IActionResult> AxRecall([FromBody] AxRecallRequest request) =>
            Answer(request.ARMSessionId, "axrecall", request.AxRecall, "recalled", _rest.AxRecallAsync);

        /// <summary>Delphi's TJSONObject.ToString does not escape non-ASCII text or HTML characters.</summary>
        private static readonly JsonSerializerOptions LegacyJson = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

        /// <summary>
        /// The engine's answer as JSON text. A nil TJSONObject (an answer the Pascal could not
        /// parse) is written as null.
        /// </summary>
        /// <summary>The action fields as legacy request keys; unset fields are left out, as an absent key.</summary>
        private static readonly JsonSerializerOptions SectionJson = new() { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull };

        private async Task<IActionResult> Answer(string? armSessionId, string serviceCall, object? fields, string? status,
            Func<JsonObject, Task<JsonObject?>> call)
        {
            // Session checks as ARM's AxPut (AxPutController / AxPutService): same messages, HTTP 400.
            if (string.IsNullOrEmpty(armSessionId))
            {
                return MissingSession();
            }

            JsonObject section = fields == null ? new JsonObject() : JsonSerializer.SerializeToNode(fields, SectionJson)!.AsObject();
            if (status != null)
            {
                section["status"] = status;
            }

            (JsonObject? request, string error) = await _session.FromArmRequestAsync(armSessionId, section, serviceCall);
            if (request == null)
            {
                return InvalidSession(error);
            }

            JsonObject? result = await call(request);
            return Content(result?.ToJsonString(LegacyJson) ?? "null", "application/json");
        }

        /// <summary>The application of the ARM session (APPNAME, as ARM's AxPut reads it), or AxPut's session error.</summary>
        private async Task<(string? AppName, IActionResult? Error)> SessionAppAsync(string? armSessionId)
        {
            if (string.IsNullOrEmpty(armSessionId))
            {
                return (null, MissingSession());
            }

            string? appName = await _session.SessionAppNameAsync(armSessionId);
            return appName == null ? (null, InvalidSession(AsbCommonObj.InvalidSessionMessage)) : (appName, null);
        }

        /// <summary>AxPutController's answer when ARMSessionId is empty (HTTP 400).</summary>
        private static ContentResult MissingSession()
        {
            var missing = new ARMResult();
            missing.result.Add("status", false);
            missing.result.Add("messagetype", "Custom");
            missing.result.Add("message", "Required fields : 'ARMSessionId' cannot be empty.");
            return ArmBadRequest(missing);
        }

        /// <summary>AxPutController's answer when the session is not valid (HTTP 400).</summary>
        private static ContentResult InvalidSession(string message)
        {
            var invalid = new ARMResult();
            invalid.result.Add("messagetype", "Custom");
            invalid.result.Add("message", message);
            return ArmBadRequest(invalid);
        }

        /// <summary>ARMResult keeps its values in a field, so it is written with Newtonsoft, as ARM does.</summary>
        private static ContentResult ArmBadRequest(ARMResult result) =>
            new() { StatusCode = 400, ContentType = "application/json", Content = Newtonsoft.Json.JsonConvert.SerializeObject(result) };
    }
}
