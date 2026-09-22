using System.Threading.Tasks;
using Microsoft.AspNetCore.Mvc;
using AxPeg.Services.Interfaces;
using AxPeg.Dtos.Request;
using AxPeg.Dtos.Response;

namespace AxPeg.Controllers
{
    [ApiController]
    [Route("api/v1/[controller]")]
    public class SBPegRestController : ControllerBase
    {
        private readonly IAxPegService _pegService;
        private readonly IAxPegActionsService _actionsService;

        public SBPegRestController(IAxPegService pegService, IAxPegActionsService actionsService)
        {
            _pegService = pegService;
            _actionsService = actionsService;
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

        [HttpPost("Approve")]
        public async Task<IActionResult> Approve([FromBody] ActionRequest request)
        {
            bool success = await _actionsService.ApproveTaskAsync(request.AppName, request.TaskId, request.UserName, request.Comments);
            if (success)
            {
                return Ok(ServiceResponse<bool>.Ok(true, "Task approved successfully."));
            }
            return BadRequest(ServiceResponse<bool>.Fail("Failed to approve task."));
        }

        [HttpPost("Reject")]
        public async Task<IActionResult> Reject([FromBody] ActionRequest request)
        {
            bool success = await _actionsService.RejectTaskAsync(request.AppName, request.TaskId, request.UserName, request.Comments);
            if (success)
            {
                return Ok(ServiceResponse<bool>.Ok(true, "Task rejected successfully."));
            }
            return BadRequest(ServiceResponse<bool>.Fail("Failed to reject task."));
        }

        [HttpPost("Forward")]
        public async Task<IActionResult> Forward([FromBody] ActionRequest request)
        {
            bool success = await _actionsService.ForwardTaskAsync(request.AppName, request.TaskId, request.UserName, request.ForwardToUser, request.Comments);
            if (success)
            {
                return Ok(ServiceResponse<bool>.Ok(true, "Task forwarded successfully."));
            }
            return BadRequest(ServiceResponse<bool>.Fail("Failed to forward task."));
        }

        [HttpPost("Return")]
        public async Task<IActionResult> Return([FromBody] ActionRequest request)
        {
            bool success = await _actionsService.ReturnTaskAsync(request.AppName, request.TaskId, request.UserName, request.Comments);
            if (success)
            {
                return Ok(ServiceResponse<bool>.Ok(true, "Task returned successfully."));
            }
            return BadRequest(ServiceResponse<bool>.Fail("Failed to return task."));
        }

        [HttpPost("Skip")]
        public async Task<IActionResult> Skip([FromBody] SkipRequest request)
        {
            if (string.IsNullOrWhiteSpace(request.AppName) || string.IsNullOrWhiteSpace(request.ProcessName) ||
                string.IsNullOrWhiteSpace(request.TaskName) || string.IsNullOrWhiteSpace(request.TransId) ||
                string.IsNullOrWhiteSpace(request.CurrentIndex))
            {
                return BadRequest(ServiceResponse<bool>.Fail("AppName, ProcessName, TaskName, TransId, and CurrentIndex are required."));
            }

            await _actionsService.SkipAndUpdateAllOtherTasksWithSameIndexAsync(
                request.AppName, request.ProcessName, request.TaskName, request.TransId, request.CurrentIndex);
            return Ok(ServiceResponse<bool>.Ok(true, "Related tasks skipped successfully."));
        }

        [HttpPost("Check")]
        public async Task<IActionResult> Check([FromBody] CheckRequest request)
        {
            bool success = await _actionsService.CheckTaskAsync(request.AppName, request.TaskId, request.UserName, request.Comments, request.UserData);
            return success
                ? Ok(ServiceResponse<bool>.Ok(true, "Task checked successfully."))
                : BadRequest(ServiceResponse<bool>.Fail("Failed to check task."));
        }

        [HttpGet("IsV2Process")]
        public async Task<IActionResult> IsV2Process([FromQuery] string appName, [FromQuery] string processName)
        {
            bool isV2 = await _pegService.IsPEGV2ProcessAsync(appName, processName);
            return Ok(ServiceResponse<bool>.Ok(isV2, $"Checked process version. V2: {isV2}"));
        }

        [HttpPost("GetMetaData")]
        public async Task<IActionResult> GetMetaData([FromBody] MetadataRequest request)
        {
            if (string.IsNullOrWhiteSpace(request.AppName))
            {
                return BadRequest(new { error = new { status = "failed", msg = "application(axpapp) not specified in the GetMetaData service request." } });
            }
            if (string.IsNullOrWhiteSpace(request.UserName))
            {
                return BadRequest(new { status = "failed", msg = "Username not specified in the GetMetaData service request." });
            }
            if (string.IsNullOrWhiteSpace(request.Password))
            {
                return BadRequest(new { status = "failed", msg = "Password not specified in the GetMetaData service request." });
            }
            if (string.IsNullOrWhiteSpace(request.ProcessName))
            {
                return BadRequest(new { status = "failed", msg = "ProcessName not specified in the GetMetaData service request." });
            }
            if (string.IsNullOrWhiteSpace(request.TaskName))
            {
                return BadRequest(new { status = "failed", msg = "TaskName not specified in the GetMetaData service request." });
            }

            string metadata = await _pegService.GetMetadataAsync(request.AppName, request.ProcessName, request.TaskName);
            return Ok(new { status = "success", msg = "MetaData fetched successfully.", metadata });
        }
    }
}
