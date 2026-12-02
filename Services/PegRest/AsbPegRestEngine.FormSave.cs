using System;
using System.Globalization;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using System.Xml.Linq;
using AxPeg.Services.Peg.Actions;
using Serilog;
using static AxPeg.Services.Peg.PegLegacy;

namespace AxPeg.Services.PegRest
{
    /// <summary>
    /// The save and amendment routines whose TASBPegObj copies differ from TAxPEGActions:
    /// SaveForm, CallValidateAndSave, AcceptAmend and CallPEGApproveUsingTaskId. The identical
    /// ones (GetSaveFormPayLoad, HasTstructData, UpdatedRecIDinJSON, ConvertJSONToXMLDoc,
    /// DiscardAmend, IsAmendmentProcess ...) run on <see cref="AxPegActionsEngine"/>.
    /// </summary>
    public sealed partial class AsbPegRestEngine
    {
        private const string SavingDataServiceName = "Saving data";

        /// <summary>
        /// TASBPegObj.SaveForm. Unlike the TAxPEGActions copy it checks the user's access to the
        /// form (ASBDataObj.CheckForAccess, '' meaning 'd'), always opens a new form session
        /// (CreateAndSetDbCall + CreateMapObjects), always resolves the record from the request's
        /// keyfield / keyvalue / processname (there is no AxSend branch) and keeps the transaction
        /// XML on the context (ASBCommonObj.XMLDoc). The data is submitted only when the user may save.
        /// </summary>
        public async Task<string> SaveFormAsync(PegRestContext rctx, JsonObject payload, string transId, string serviceCall)
        {
            PegActionsContext ctx = rctx.Actions;
            string actualServiceName = ctx.ServiceName;
            ctx.ServiceName = SavingDataServiceName;
            try
            {
                string access = await _forms.CheckForAccessAsync(transId);
                ctx.AccessString = access == string.Empty ? "d" : access;

                IPegFormSession form = await _forms.CreateSessionAsync(transId);
                ctx.HostFormSession = form;
                ctx.Form = form;

                Log.Debug("SaveForm :  Transid {TransId}", transId);
                Log.Debug("SaveForm :  Finding recordid... ");
                string keyField = GetJsonValue(ctx.Request, serviceCall, "keyfield");
                string keyValue = GetJsonValue(ctx.Request, serviceCall, "keyvalue");
                string processName = GetJsonValue(ctx.Request, serviceCall, "processname");
                ctx.GlobKeyValue = keyValue;
                form.RegisterVar(keyField, 'c', keyValue);

                string recId = ctx.IsAmendmentProcess ? ctx.AxRecordId : await _actions.GetRecIDAsync(processName, transId, keyValue);
                if (recId.Trim() == string.Empty)
                {
                    recId = "0";
                }

                Log.Debug("SaveForm : recordid {RecId}", recId);
                if (ctx.HasTstructData)
                {
                    payload = AxPegActionsEngine.UpdatedRecIDinJSON(payload, transId, recId) ?? payload;
                }

                if (recId != "0")
                {
                    Log.Debug("SaveForm :  Loading Data  {RecId}", recId);
                    await form.LoadDataAsync(double.Parse(recId, NumberStyles.Float, CultureInfo.InvariantCulture));
                }

                XDocument xml = AxPegActionsEngine.ConvertJSONToXMLDoc(payload, ctx.ServiceName == SavingDataServiceName);
                rctx.InputXml = xml;

                string result;
                if (ctx.AccessString == "e" || ctx.AccessString == "d")
                {
                    Log.Debug("Submitting data to dbcall");
                    bool saveFormData = ctx.HasTstructData && !ctx.IsAmendmentProcess;
                    await form.SubmitAsync(xml, saveFormData);
                    result = saveFormData
                        ? await CallValidateAndSaveAsync(rctx)
                        : "{\"result\":{\"msg\":\"Form data not found, so the given values registered into parser and SD.\"}}";
                }
                else
                {
                    result = "{\"error\":{\"msg\":\"Access denied for saving this transaction\",\"save\":\"failure\"}}";
                }

                Log.Debug("Result : {Result}", result);
                return result;
            }
            finally
            {
                ctx.ServiceName = actualServiceName;
            }
        }

        /// <summary>
        /// TASBPegObj.CallValidateAndSave: validates and saves in a transaction of its own (no
        /// InTransaction check, no rollback on failure, as in the Pascal). On the final approval of
        /// an amendment the save runs as AcceptAmend's (PEG initiated); otherwise PEG is not
        /// initiated. Errors are raised.
        /// </summary>
        public Task<string> CallValidateAndSaveAsync(PegRestContext rctx, bool splitResult = false)
        {
            PegActionsContext ctx = rctx.Actions;
            IPegFormSession form = ctx.Form ?? throw new InvalidOperationException("CallValidateAndSave: the form runtime (dbCall) is not assigned.");
            return form.ValidateAndSaveInOwnTransactionAsync(ctx.IsAmendmentProcess && ctx.IsFinalApproval, splitResult);
        }

        /// <summary>
        /// TASBPegObj.AcceptAmend: as TAxPEGActions.AcceptAmend, but the form definition's
        /// isPegAttached and IsAmendmentEnabled are first copied to the session's store data, and
        /// the save is <see cref="CallValidateAndSaveAsync"/>. Errors are logged and raised.
        /// </summary>
        public async Task AcceptAmendAsync(PegRestContext rctx)
        {
            PegActionsContext ctx = rctx.Actions;
            try
            {
                IPegFormSession form = ctx.Form ?? throw new InvalidOperationException("AcceptAmend: the form runtime (dbCall) is not assigned.");
                await _amend.AcceptAmendAsync(ctx.Struct, form, () => CallValidateAndSaveAsync(rctx), copyStructFlags: true);
            }
            catch (Exception e)
            {
                Log.Debug("Error in AcceptAmend {Message}", e.Message);
                throw;
            }
        }

        /// <summary>DiscardAmend: identical in both units.</summary>
        public Task DiscardAmendAsync(PegRestContext rctx) => _actions.DiscardAmendAsync(rctx.Actions);

        /// <summary>
        /// TASBPegObj.CallPEGApproveUsingTaskId: approves the task with a new TAxPEGActions for the
        /// form's transid. On auto approval the form runtime is recreated (the levels may be of
        /// different transids) and the final-approval flag is copied back. Errors are only logged.
        /// </summary>
        public async Task CallPegApproveUsingTaskIdAsync(PegRestContext rctx, string taskId)
        {
            PegActionsContext ctx = rctx.Actions;
            Log.Debug("CallPEGApproveUsingTaskId starts...");
            try
            {
                PegStructInfo sdef = ctx.Struct ?? throw new InvalidOperationException("CallPEGApproveUsingTaskId: the form definition (Sdef) is not assigned.");
                var actions = new PegActionsContext
                {
                    SessionUserName = ctx.SessionUserName,
                    AppName = ctx.AppName,
                    TransType = sdef.TransId,
                    HostFormSession = ctx.AutoApproval ? null : ctx.HostFormSession,
                    ShortDateFormat = ctx.ShortDateFormat,
                    LongTimeFormat = ctx.LongTimeFormat,
                    IsAmendment = sdef.IsAmendmentEnabled,
                    IsPEGAttached = sdef.IsPegAttached,
                    AutoApproval = ctx.AutoApproval,
                };

                await _actions.CallPEGApproveUsingTaskIdAsync(actions, taskId);
                if (ctx.AutoApproval)
                {
                    ctx.IsFinalApproval = actions.IsFinalApproval;
                }
            }
            catch (Exception e)
            {
                Log.Debug("Error in CallPEGApproveUsingTaskId {Message}", e.Message);
            }

            Log.Debug("CallPEGApproveUsingTaskId ends.");
        }
    }
}
