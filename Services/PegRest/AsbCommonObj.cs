using System;
using System.Collections.Generic;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using AxExtend.Interface;
using AxPeg.Services.Peg;
using AxPeg.Services.Peg.Actions;
using Serilog;
using static ARMCommon.Helpers.Constants;

namespace AxPeg.Services.PegRest
{
    /// <summary>
    /// TASBCommonObj (uASBCommonObj) as far as the PEG REST calls use it: ValidateSessionForMob.
    /// The Pascal unit is not in the sources, so this uses ARM's own session check, exactly as
    /// ARM's AxPut does: Utils.ValidateSession(ARMSessionId) (through IAxExtend), then the
    /// session values AxAuth stored at login (APPNAME, USERNAME, PASSWORD, GLOBALVARS, USERVARS).
    /// The bearer token is checked by the same JWT setup as ARM (Program.cs, [Authorize]).
    /// Intentional parity deviations (recorded in conversion-matrix.md): the request names the
    /// ARMSessionId instead of axpapp / username / password / seed / s (those come from the
    /// session), licCheck is not evaluated, and auth failures answer as AxPut does.
    /// </summary>
    public sealed class AsbCommonObj : IAsbSession
    {
        internal const string InvalidSessionMessage = "SessionId is not valid";
        /// <summary>The section key that carries the ARMSessionId to <see cref="ValidateSessionForMobAsync"/>.</summary>
        internal const string ArmSessionKey = "armsessionid";

        private readonly IAxExtend _axExtend;

        public AsbCommonObj(IAxExtend axExtend)
        {
            _axExtend = axExtend;
        }

        /// <summary>
        /// Builds the legacy request {"&lt;serviceCall&gt;":{...}} the engine reads from the action
        /// fields (keys lowercased) plus axpapp, username and password from the ARM session, and the
        /// session's globalvars and uservars at the top level for the form runtime. Returns the
        /// error text instead when the ARMSessionId is not a valid ARM session.
        /// </summary>
        public async Task<(JsonObject? Request, string Error)> FromArmRequestAsync(string armSessionId, JsonObject fields, string serviceCall)
        {
            var section = new JsonObject();
            foreach (KeyValuePair<string, JsonNode?> pair in fields)
            {
                section[pair.Key.ToLowerInvariant()] = pair.Value?.DeepClone();
            }

            Dictionary<string, object>? vars = await ValidSessionVarsAsync(armSessionId);
            if (vars == null)
            {
                return (null, InvalidSessionMessage);
            }

            section["axpapp"] = Var(vars, SESSION_DATA.APPNAME);
            section["username"] = Var(vars, SESSION_DATA.USERNAME);
            section["password"] = Var(vars, SESSION_DATA.PASSWORD);
            section[ArmSessionKey] = armSessionId;

            var request = new JsonObject { [serviceCall] = section };
            AddVars(request, "globalvars", Var(vars, SESSION_DATA.GLOBALVARS));
            AddVars(request, "uservars", Var(vars, SESSION_DATA.USERVARS));
            return (request, string.Empty);
        }

        /// <inheritdoc />
        public async Task<string?> SessionAppNameAsync(string armSessionId)
        {
            Dictionary<string, object>? vars = await ValidSessionVarsAsync(armSessionId);
            return vars == null ? null : Var(vars, SESSION_DATA.APPNAME);
        }

        /// <summary>
        /// ASBCommonObj.licCheck := licCheck; ValidateSessionForMob: '' while the request's
        /// ARMSessionId is a live ARM session (ARM Utils.ValidateSession), otherwise
        /// '{"error":"&lt;message&gt;"}'.
        /// </summary>
        public async Task<string> ValidateSessionForMobAsync(PegRestContext context, bool licCheck)
        {
            PegActionsContext ctx = context.Actions;
            string armSessionId = string.Empty;
            foreach (var pair in ctx.Request)
            {
                if (pair.Value is JsonObject section && section.ContainsKey(ArmSessionKey))
                {
                    armSessionId = PegLegacy.JsonText(section[ArmSessionKey]).Trim();
                    break;
                }
            }

            if (armSessionId == string.Empty || await ValidSessionVarsAsync(armSessionId) == null)
            {
                Log.Debug("ValidateSessionForMob: no live ARM session for the {ServiceName} request", ctx.ServiceName);
                return Error(InvalidSessionMessage);
            }

            Log.Debug("ValidateSessionForMob: session valid for {UserName} (licCheck {LicCheck} not evaluated)", ctx.UserName, licCheck);
            return string.Empty;
        }

        /// <summary>
        /// ARM AxPut: _common.ValidateSession(ARMSessionId), then _common._sessionVars (null when not valid).
        /// </summary>
        private async Task<Dictionary<string, object>?> ValidSessionVarsAsync(string armSessionId)
        {
            try
            {
                return await _axExtend.ValidateSession(armSessionId) ? await _axExtend.GetSessionData(armSessionId) : null;
            }
            finally
            {
                await _axExtend.CloseRedisConnectionAsync();
            }
        }

        private static string Var(Dictionary<string, object> vars, SESSION_DATA name) =>
            vars.TryGetValue(name.ToString(), out object? value) ? value?.ToString() ?? string.Empty : string.Empty;

        /// <summary>The session's GLOBALVARS / USERVARS JSON as the request section ArmAxpertRuntime reads.</summary>
        private static void AddVars(JsonObject request, string section, string json)
        {
            if (json == string.Empty)
            {
                return;
            }

            try
            {
                if (JsonNode.Parse(json) is JsonObject vars)
                {
                    request[section] = vars;
                }
            }
            catch (System.Text.Json.JsonException)
            {
                Log.Debug("The ARM session's {Section} is not a JSON object; it is ignored.", section);
            }
        }

        private static string Error(string message) => "{\"error\":\"" + message + "\"}";
    }
}
