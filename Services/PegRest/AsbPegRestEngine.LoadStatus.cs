using System;
using System.Globalization;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using AxPeg.Services.Peg.Actions;
using Serilog;
using static AxPeg.Services.Peg.PegLegacy;

namespace AxPeg.Services.PegRest
{
    /// <summary>
    /// AxPegLoadStatus: the axamend and axpeg objects Axpert's LoadData returns with a record, for
    /// ARM's AxGet. It has no TASBPegObj counterpart. Read only.
    /// </summary>
    public sealed partial class AsbPegRestEngine
    {
        /// <summary>The parts of gf.sAxPegStatus after its amendment flag; finalapproval is in the PEG status only.</summary>
        private static readonly string[] StatusKeys =
            { "status", "enableactions", "data", "withdraw", "confirmmsg", "displaymsg", "comments", "recall", "finalapproval" };

        /// <summary>Answers pegstatus loaded with axamend and axpeg (each only when the record has one), or failed.</summary>
        public async Task<JsonObject?> AxPegLoadStatusAsync(JsonObject request)
        {
            const string serviceCall = "axpegloadstatus";
            PegRestContext rctx = Create();
            PegActionsContext ctx = rctx.Actions;
            JsonObject? result;
            try
            {
                ctx.ServiceName = "AxPegLoadStatus";
                ctx.Request = request;
                JsonObject? failure = ValidateUser(rctx, request, serviceCall, out string axpapp);
                if (failure != null)
                {
                    return failure;
                }

                string transId = GetJsonValue(request, serviceCall, "transid").Trim();
                if (transId == string.Empty)
                {
                    return NotSpecified(ctx, "Transid");
                }

                if (!long.TryParse(GetJsonValue(request, serviceCall, "recordid").Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out long recordId)
                    || recordId <= 0)
                {
                    return NotSpecified(ctx, "RecordId");
                }

                await ConnectAndValidateAsync(rctx, request, axpapp);
                IPegLoadStatusSession form = await _forms.CreateSessionAsync(ctx, transId) as IPegLoadStatusSession
                    ?? throw new NotSupportedException("The form runtime cannot read the approval status.");
                (string status, bool readOnly) = await form.LoadPegStatusAsync(_peg, ctx.AppName, recordId);

                result = new JsonObject { ["status"] = "success", ["pegstatus"] = "loaded" };
                foreach (string part in status.Split("$#*#$", StringSplitOptions.RemoveEmptyEntries))
                {
                    AddLoadStatus(result, part.Split("$##$"), readOnly);
                }
            }
            catch (Exception e)
            {
                Log.Error(e, "AxPegLoadStatus failed.");
                result = ErrorResult(rctx, e) ?? new JsonObject();
                result["pegstatus"] = "failed";
            }

            return await FinishAsync(rctx, result);
        }

        private static void AddLoadStatus(JsonObject result, string[] parts, bool readOnly)
        {
            bool isAmendment = parts[0] == "true";
            int count = isAmendment ? StatusKeys.Length - 1 : StatusKeys.Length;
            if (parts.Length != count + 1)
            {
                // The engine answers an empty status when it fails.
                throw new InvalidOperationException("The approval status could not be read.");
            }

            var item = new JsonObject { ["readonlytrans"] = readOnly ? "true" : "false" };
            for (int i = 0; i < count; i++)
            {
                item[StatusKeys[i]] = StatusKeys[i] == "data" ? JsonNode.Parse(parts[i + 1]) : parts[i + 1];
            }

            result[isAmendment ? "axamend" : "axpeg"] = new JsonArray(item);
        }
    }
}
