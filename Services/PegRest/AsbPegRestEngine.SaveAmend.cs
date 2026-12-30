using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using AxPeg.Services.Peg;
using AxPeg.Services.Peg.Actions;
using Serilog;
using static AxPeg.Services.Peg.PegLegacy;

namespace AxPeg.Services.PegRest
{
    /// <summary>
    /// AxPegSaveAmend: holds an edit of a saved record for approval, for a service that saves
    /// records itself (ARM's AxPut). It has no TASBPegObj counterpart: in Axpert the save did
    /// this, at the start of TStoreData.StoreTrans (SaveAmend).
    /// </summary>
    public sealed partial class AsbPegRestEngine
    {
        /// <summary>
        /// Writes the edit to AxAmend and creates its approval tasks in one transaction, then
        /// publishes the queued notifications. The record is not changed; its final approval
        /// applies the edit. Answers pegstatus amended or failed.
        /// </summary>
        public async Task<JsonObject?> AxPegSaveAmendAsync(JsonObject request)
        {
            const string serviceCall = "axpegsaveamend";
            const string serviceName = "AxPegSaveAmend";
            PegRestContext rctx = Create();
            PegActionsContext ctx = rctx.Actions;
            JsonObject? result;
            bool inTransaction = false;
            try
            {
                ctx.ServiceName = serviceName;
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

                Dictionary<string, Dictionary<string, Dictionary<string, string>>> data = SubmitData(request[serviceCall]?["submitdata"]);
                if (data.Count == 0)
                {
                    return NotSpecified(ctx, "SubmitData");
                }

                await ConnectAndValidateAsync(rctx, request, axpapp);
                await _db.BeginTransactionAsync();
                inTransaction = true;

                IPegAmendSession form = await _forms.CreateSessionAsync(ctx, transId) as IPegAmendSession
                    ?? throw new NotSupportedException("The form runtime cannot hold amendments.");
                await form.HoldEditAsync(_peg, ctx.AppName, recordId, data);

                // As AxPegInitiate: a swallowed error or an aborted transaction must not be answered as held.
                if (form.PegContext?.StartError is Exception swallowed)
                {
                    throw new InvalidOperationException("The approval could not be started: " + swallowed.Message, swallowed);
                }

                await _db.EnsureTransactionUsableAsync();
                await _db.CommitTransactionAsync();
                inTransaction = false;

                Log.Debug("AxPegSaveAmend: {TransId} record {RecordId} held.", transId, recordId);
                if (form.PegContext != null)
                {
                    await _peg.PushMessagesToRMQAsync(form.PegContext);
                }

                result = new JsonObject
                {
                    ["status"] = "success",
                    ["msg"] = "Sent for approval. The record changes after the final approval.",
                    ["pegstatus"] = "amended",
                };
            }
            catch (Exception e)
            {
                Log.Error(e, "AxPegSaveAmend failed.");
                await RollbackAsync(inTransaction, serviceName);
                result = ErrorResult(rctx, e) ?? new JsonObject();
                result["pegstatus"] = "failed";
            }

            return await FinishAsync(rctx, result);
        }

        /// <summary>dc → row → field → value; a null value counts as empty.</summary>
        private static Dictionary<string, Dictionary<string, Dictionary<string, string>>> SubmitData(JsonNode? node)
        {
            static IEnumerable<KeyValuePair<string, JsonNode?>> Members(JsonNode? n) => n as JsonObject ?? new JsonObject();
            return Members(node).ToDictionary(dc => dc.Key,
                dc => Members(dc.Value).ToDictionary(row => row.Key,
                    row => Members(row.Value).ToDictionary(f => f.Key, f => f.Value?.ToString() ?? string.Empty, StringComparer.OrdinalIgnoreCase),
                    StringComparer.OrdinalIgnoreCase),
                StringComparer.OrdinalIgnoreCase);
        }
    }
}
