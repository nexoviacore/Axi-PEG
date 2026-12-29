using System;
using System.Globalization;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using AxPeg.Services.Peg;
using AxPeg.Services.Peg.Actions;
using Serilog;
using static AxPeg.Services.Peg.PegLegacy;

namespace AxPeg.Services.PegRest
{
    /// <summary>
    /// AxPegInitiate: starts the PEG process of a record another service has saved (ARM's AxPut).
    /// It has no TASBPegObj counterpart: in Axpert the save itself did this, at the end of
    /// TStoreData.StoreTrans (CheckAxProcessDef).
    /// </summary>
    public sealed partial class AsbPegRestEngine
    {
        /// <summary>
        /// Starts (action create) or resumes (action edit) the process of the record in a
        /// transaction, then publishes the queued notifications. Answers pegstatus: started,
        /// resumed, alreadystarted, notapplicable, onhold or failed.
        /// </summary>
        public async Task<JsonObject?> AxPegInitiateAsync(JsonObject request)
        {
            const string serviceCall = "axpeginitiate";
            const string serviceName = "AxPegInitiate";
            PegRestContext rctx = Create();
            PegActionsContext ctx = rctx.Actions;
            JsonObject? result;
            bool inTransaction = false;
            string J(string key) => GetJsonValue(request, serviceCall, key).Trim();
            try
            {
                ctx.ServiceName = serviceName;
                ctx.Request = request;
                JsonObject? failure = ValidateUser(rctx, request, serviceCall, out string axpapp);
                if (failure != null)
                {
                    return failure;
                }

                string transId = J("transid");
                if (transId == string.Empty)
                {
                    return NotSpecified(ctx, "Transid");
                }

                if (!long.TryParse(J("recordid"), NumberStyles.None, CultureInfo.InvariantCulture, out long recordId) || recordId <= 0)
                {
                    return NotSpecified(ctx, "RecordId");
                }

                string action = J("action").ToLowerInvariant();
                if (action != "create" && action != "edit")
                {
                    return NotSpecified(ctx, "Action (create or edit)");
                }

                await ConnectAndValidateAsync(rctx, request, axpapp);
                await _db.BeginTransactionAsync();
                inTransaction = true;

                IPegStartSession form = await _forms.CreateSessionAsync(ctx, transId) as IPegStartSession
                    ?? throw new NotSupportedException("The form runtime cannot start PEG.");
                PegStartStatus status = await form.StartPegAsync(_peg, ctx.AppName, recordId, action == "create");

                // The engine logs and swallows its errors, and PostgreSQL then answers COMMIT with a
                // silent rollback: raise either one, so a failed start is not answered as started.
                if (form.PegContext?.StartError is Exception swallowed)
                {
                    throw new InvalidOperationException("The PEG process could not be started: " + swallowed.Message, swallowed);
                }

                await _db.EnsureTransactionUsableAsync();
                await _db.CommitTransactionAsync();
                inTransaction = false;

                Log.Debug("AxPegInitiate: {TransId} record {RecordId} ({Action}): {Status}", transId, recordId, action, status);
                if (form.PegContext != null)
                {
                    await _peg.PushMessagesToRMQAsync(form.PegContext);
                }

                result = new JsonObject
                {
                    ["status"] = "success",
                    ["msg"] = StartMessage(status),
                    ["pegstatus"] = status.ToString().ToLowerInvariant(),
                };
            }
            catch (Exception e)
            {
                Log.Error(e, "AxPegInitiate failed.");
                await RollbackAsync(inTransaction, serviceName);
                result = ErrorResult(rctx, e) ?? new JsonObject();
                result["pegstatus"] = "failed";
            }

            return await FinishAsync(rctx, result);
        }

        private static string StartMessage(PegStartStatus status) => status switch
        {
            PegStartStatus.Started => "PEG process started.",
            PegStartStatus.Resumed => "PEG process resumed.",
            PegStartStatus.AlreadyStarted => "PEG process already started for this record.",
            PegStartStatus.OnHold => "PEG process is on hold.",
            _ => "No PEG process applies to this save.",
        };
    }
}
