using System;
using System.IO;
using System.Text;
using System.Threading.Tasks;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace AxPeg.Controllers
{
    /// <summary>
    /// Serves the trace files the routes write when a request sends Trace (the URL in the answer's
    /// "trace"), as AxAuth's TraceFileController does: anonymous, so the link opens in a browser.
    /// </summary>
    [ApiController]
    [AllowAnonymous]
    [Route("api/v1")]
    public class TraceFileController : ControllerBase
    {
        [HttpGet("GetTrace/{fileName}")]
        public async Task<IActionResult> GetTraceFile(string fileName)
        {
            // Intentional parity deviation (ADR 0007): ARM combines the name as given; only a bare
            // .html file name inside Logs is served here, so "..\" cannot read other files.
            if (string.IsNullOrWhiteSpace(fileName) || Path.GetFileName(fileName) != fileName
                || !fileName.EndsWith(".html", StringComparison.OrdinalIgnoreCase))
            {
                return BadRequest("A trace file name is required.");
            }

            string filePath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Logs", fileName);
            if (!System.IO.File.Exists(filePath))
            {
                return BadRequest($"File '{fileName}' not found.");
            }

            string content = await System.IO.File.ReadAllTextAsync(filePath);
            var html = new StringBuilder("<html><body>");
            html.Append(content.Replace("\n", "<br>").Replace("\r", ""));
            html.Append("</body></html>");
            return Content(html.ToString(), "text/html");
        }
    }
}
