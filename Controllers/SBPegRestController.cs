using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using AxPeg.Services.Interfaces;
using AxPeg.Dtos.Request;
using AxPeg.Dtos.Response;
using AxPeg.Services.PegRest;

namespace AxPeg.Controllers
{
    [ApiController]
    [Route("api/v1/[controller]")]
    public class SBPegRestController : ControllerBase
    {
        private readonly IAxPegService _pegService;
        private readonly AsbPegRestEngine _rest;

        public SBPegRestController(IAxPegService pegService, AsbPegRestEngine rest)
        {
            _pegService = pegService;
            _rest = rest;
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
        // Each route takes the request JSON as the Pascal did ({"<servicecall>":{...}}) and answers
        // the engine's JSON as is, with no ServiceResponse wrapper. Errors are answered in the body
        // (CreateErrNode), so the status is 200, as in the legacy REST service.

        [HttpPost("GetMetaData")]
        public Task<IActionResult> GetMetaData([FromBody] JsonObject request) => Answer(_rest.GetMetaDataAsync(request));

        [HttpPost("AxApprove")]
        public Task<IActionResult> AxApprove([FromBody] JsonObject request) => Answer(_rest.AxApproveAsync(request));

        [HttpPost("AxReject")]
        public Task<IActionResult> AxReject([FromBody] JsonObject request) => Answer(_rest.AxRejectAsync(request));

        [HttpPost("AxCheck")]
        public Task<IActionResult> AxCheck([FromBody] JsonObject request) => Answer(_rest.AxCheckAsync(request));

        [HttpPost("AxForward")]
        public Task<IActionResult> AxForward([FromBody] JsonObject request) => Answer(_rest.AxForwardAsync(request));

        [HttpPost("AxReturn")]
        public Task<IActionResult> AxReturn([FromBody] JsonObject request) => Answer(_rest.AxReturnAsync(request));

        [HttpPost("AxSend")]
        public Task<IActionResult> AxSend([FromBody] JsonObject request) => Answer(_rest.AxSendAsync(request));

        [HttpPost("AxWithdraw")]
        public Task<IActionResult> AxWithdraw([FromBody] JsonObject request) => Answer(_rest.AxWithdrawAsync(request));

        [HttpPost("AxSkip")]
        public Task<IActionResult> AxSkip([FromBody] JsonObject request) => Answer(_rest.AxSkipAsync(request));

        [HttpPost("AxRecall")]
        public Task<IActionResult> AxRecall([FromBody] JsonObject request) => Answer(_rest.AxRecallAsync(request));

        /// <summary>Delphi's TJSONObject.ToString does not escape non-ASCII text or HTML characters.</summary>
        private static readonly JsonSerializerOptions LegacyJson = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

        /// <summary>
        /// The engine's answer as JSON text. A nil TJSONObject (an answer the Pascal could not
        /// parse) is written as null.
        /// </summary>
        private async Task<IActionResult> Answer(Task<JsonObject?> call)
        {
            JsonObject? result = await call;
            return Content(result?.ToJsonString(LegacyJson) ?? "null", "application/json");
        }
    }
}
