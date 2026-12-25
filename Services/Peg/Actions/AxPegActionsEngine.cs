using System;
using System.Text.Json.Nodes;
using AxPeg.Lib.Interfaces;
using AxPeg.Repositories.Interfaces;
using Serilog;
using static AxPeg.Services.Peg.PegLegacy;

namespace AxPeg.Services.Peg.Actions
{
    /// <summary>
    /// Behavioral-parity port of TAxPEGActions (PegModulesPascal/uAxPEGActions 1.pas).
    /// Method names follow the Pascal routines so each can be compared with its source.
    /// Like the TAxPEG port, the engine runs on the caller's connection and transaction.
    /// All per-request state lives in <see cref="PegActionsContext"/> (ADR 0004).
    /// </summary>
    public sealed partial class AxPegActionsEngine : PegSqlBase
    {
        private readonly IPegFormRuntime _forms;
        private readonly IPegActionsMessaging _messaging;
        private readonly IPegAmendRuntime _amend;

        public AxPegActionsEngine(IAxPegRepository db, IAxRuntime runtime, IPegFormRuntime forms,
            IPegActionsMessaging messaging, IPegAmendRuntime amend)
            : base(db, runtime)
        {
            _forms = forms;
            _messaging = messaging;
            _amend = amend;
        }

        // ---- Request JSON ---------------------------------------------------------

        /// <summary>GetJsonValue(JsonObject, SERVICE_CALL, key, '', '', '') on the request.</summary>
        private static string J(PegActionsContext ctx, string serviceCall, string key) =>
            GetJsonValue(ctx.Request, serviceCall, key);

        /// <summary>The section key of the request: lowercase(servicename).</summary>
        private static string ServiceSection(PegActionsContext ctx) => ctx.ServiceName.ToLowerInvariant();

        // ---- Form runtime callbacks -----------------------------------------------

        /// <summary>
        /// The routines that dereference dbCall without an Assigned check raised an access
        /// violation when no form was loaded. The port raises a clear error instead.
        /// </summary>
        private static IPegFormSession RequireForm(PegActionsContext ctx, string routine) =>
            ctx.Form ?? throw new InvalidOperationException($"{routine}: the form runtime (dbCall) is not assigned.");

        /// <summary>Sdef dereferences without an Assigned check (see <see cref="RequireForm"/>).</summary>
        /// <summary>
        /// A new TAxPEGActions created for one call: TransType, the host's ASBDataObj and the
        /// session; every other field at its default.
        /// </summary>
        public static PegActionsContext ChildContext(PegActionsContext ctx, string transType, IPegFormSession? hostFormSession) => new()
        {
            SessionUserName = ctx.SessionUserName,
            AppName = ctx.AppName,
            TransType = transType,
            HostFormSession = hostFormSession,
            ShortDateFormat = ctx.ShortDateFormat,
            LongTimeFormat = ctx.LongTimeFormat,
            MailOutbox = ctx.MailOutbox,
        };

        private static PegStructInfo RequireStruct(PegActionsContext ctx, string routine) =>
            ctx.Struct ?? throw new InvalidOperationException($"{routine}: the form definition (Sdef) is not assigned.");

        /// <summary>
        /// ASBDataObj.dbCall.storedata.LastSavedRecordId when the host object has a form session,
        /// otherwise the record id taken from the request (sAxRecordId).
        /// </summary>
        private static string RecordIdText(PegActionsContext ctx) =>
            ctx.HostFormSession != null ? FloatToStr(ctx.HostFormSession.LastSavedRecordId) : ctx.AxRecordId;

        /// <summary>GetPEGTaskEventDateTime: one timestamp shared by every row written for an action.</summary>
        public string GetPEGTaskEventDateTime(PegActionsContext ctx)
        {
            if (ctx.PEGTaskEventDateTime == string.Empty)
            {
                ctx.PEGTaskEventDateTime = _runtime.GetDateTimeStampString();
            }

            return ctx.PEGTaskEventDateTime;
        }

        /// <summary>GetNowString: yyyymmddhhnnsszzz of the local clock.</summary>
        public static string GetNowString(DateTime now) => now.ToString("yyyyMMddHHmmssfff");

        /// <summary>GetPegStatusIndex: 'approved' 1, 'rejected' 2, anything else 0 (in progress).</summary>
        public static string GetPegStatusIndex(string status) => status.ToLowerInvariant() switch
        {
            "approved" => "1",
            "rejected" => "2",
            _ => "0",
        };

        /// <summary>
        /// GetValue: the parser value of a variable (or the result of an expression when
        /// <paramref name="evaluate"/>), falling back to the store data field value.
        /// '' when no form is loaded or the lookup fails.
        /// </summary>
        public string GetValue(PegActionsContext ctx, string fieldOrExpression, int rowNo = 1, bool evaluate = false)
        {
            string result = string.Empty;
            try
            {
                IPegFormSession? form = ctx.Form;
                if (form == null)
                {
                    Log.Debug("TAxPEGActions/dbcall is not assigned.");
                    return result;
                }

                if (evaluate)
                {
                    if (form.HasParser)
                    {
                        result = form.Evaluate(fieldOrExpression);
                    }
                }
                else
                {
                    if (form.HasParser)
                    {
                        result = form.GetVarValue(fieldOrExpression);
                    }

                    if (result == string.Empty)
                    {
                        result = form.GetFieldValue(fieldOrExpression, rowNo);
                    }
                }
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "TAxPEGActions/Error in GetValue");
            }

            return result;
        }

        /// <summary>
        /// FillDynamicParams: replaces ':name' with the parser variable or field value.
        /// The input is returned unchanged when no form is loaded.
        /// </summary>
        public string FillDynamicParams(PegActionsContext ctx, string inputStr)
        {
            IPegFormSession? form = ctx.Form;
            if (form == null)
            {
                return inputStr;
            }

            return PegLegacy.FillDynamicParams(inputStr, name =>
            {
                string value = form.HasParser ? form.GetVarValue(name) : string.Empty;
                return value != string.Empty ? value : form.GetFieldValue(name, 1);
            });
        }

        /// <summary>A deep copy of the request (TJSONObject.Clone).</summary>
        private static JsonObject CloneRequest(PegActionsContext ctx) =>
            (JsonObject)(JsonNode.Parse(ctx.Request.ToJsonString()) ?? new JsonObject());
    }
}
