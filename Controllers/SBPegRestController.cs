using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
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
            bool canInitiate = await _pegService.CanInitiatePEGAsync(request.AppName, request.ProcessName, request.TaskName, request.IndexNo, request.KeyValue);
            if (canInitiate)
            {
                return Ok(ServiceResponse<bool>.Ok(true, "Can initiate PEG task."));
            }
            return BadRequest(ServiceResponse<bool>.Fail("PEG task cannot be initiated (Active record already exists)."));
        }

        [HttpGet("IsV2Process")]
        public async Task<IActionResult> IsV2Process([FromQuery] string appName, [FromQuery] string processName)
        {
            bool isV2 = await _pegService.IsPEGV2ProcessAsync(appName, processName);
            return Ok(ServiceResponse<bool>.Ok(isV2, $"Checked process version. V2: {isV2}"));
        }

        // ---- TASBPegObj (uASBPegRestObj.pas) ------------------------------------------------
        // Each route takes an ARM-style body ({"ARMSessionId":"...", ...fields}, as AxPut)
        // with the AxAuth bearer token, rebuilds the Pascal request ({"<servicecall>":{...}}) from
        // the ARM session, and answers the engine's JSON as is, with no ServiceResponse wrapper. Errors are answered in the body
        // (CreateErrNode), so the status is 200, as in the legacy REST service.

        [HttpPost("GetMetaData")]
        public Task<IActionResult> GetMetaData([FromBody] JsonObject request) => Answer(request, "getmetadata", _rest.GetMetaDataAsync);

        [HttpPost("AxApprove")]
        public Task<IActionResult> AxApprove([FromBody] JsonObject request) => Answer(request, "axapprove", _rest.AxApproveAsync);

        [HttpPost("AxReject")]
        public Task<IActionResult> AxReject([FromBody] JsonObject request) => Answer(request, "axreject", _rest.AxRejectAsync);

        [HttpPost("AxCheck")]
        public Task<IActionResult> AxCheck([FromBody] JsonObject request) => Answer(request, "axcheck", _rest.AxCheckAsync);

        [HttpPost("AxForward")]
        public Task<IActionResult> AxForward([FromBody] JsonObject request) => Answer(request, "axforward", _rest.AxForwardAsync);

        [HttpPost("AxReturn")]
        public Task<IActionResult> AxReturn([FromBody] JsonObject request) => Answer(request, "axreturn", _rest.AxReturnAsync);

        [HttpPost("AxSend")]
        public Task<IActionResult> AxSend([FromBody] JsonObject request) => Answer(request, "axsend", _rest.AxSendAsync);

        [HttpPost("AxWithdraw")]
        public Task<IActionResult> AxWithdraw([FromBody] JsonObject request) => Answer(request, "axwithdraw", _rest.AxWithdrawAsync);

        [HttpPost("AxSkip")]
        public Task<IActionResult> AxSkip([FromBody] JsonObject request) => Answer(request, "axskip", _rest.AxSkipAsync);

        [HttpPost("AxRecall")]
        public Task<IActionResult> AxRecall([FromBody] JsonObject request) => Answer(request, "axrecall", _rest.AxRecallAsync);

        /// <summary>Delphi's TJSONObject.ToString does not escape non-ASCII text or HTML characters.</summary>
        private static readonly JsonSerializerOptions LegacyJson = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

        /// <summary>
        /// The engine's answer as JSON text. A nil TJSONObject (an answer the Pascal could not
        /// parse) is written as null.
        /// </summary>
        private async Task<IActionResult> Answer(JsonObject body, string serviceCall, Func<JsonObject, Task<JsonObject?>> call)
        {
            // Session checks as ARM's AxPut (AxPutController / AxPutService): same messages, HTTP 400.
            var bodyKeys = new Dictionary<string, JsonNode?>(body, StringComparer.OrdinalIgnoreCase);
            if (!bodyKeys.TryGetValue("ARMSessionId", out JsonNode? id) || string.IsNullOrEmpty(id?.ToString()))
            {
                var missing = new ARMResult();
                missing.result.Add("status", false);
                missing.result.Add("messagetype", "Custom");
                missing.result.Add("message", "Required fields : 'ARMSessionId' cannot be empty.");
                return ArmBadRequest(missing);
            }

            (JsonObject? request, string error) = await _session.FromArmRequestAsync(body, serviceCall);
            if (request == null)
            {
                var invalid = new ARMResult();
                invalid.result.Add("messagetype", "Custom");
                invalid.result.Add("message", error);
                return ArmBadRequest(invalid);
            }

            JsonObject? result = await call(request);
            return Content(result?.ToJsonString(LegacyJson) ?? "null", "application/json");
        }

        /// <summary>ARMResult keeps its values in a field, so it is written with Newtonsoft, as ARM does.</summary>
        private static ContentResult ArmBadRequest(ARMResult result) =>
            new() { StatusCode = 400, ContentType = "application/json", Content = Newtonsoft.Json.JsonConvert.SerializeObject(result) };
    }
}
