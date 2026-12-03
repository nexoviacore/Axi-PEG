using System;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using ARMCommon.Interface;
using AxExtend.Interface;
using AxPeg.Services.Peg;
using AxPeg.Services.Peg.Actions;
using Serilog;

namespace AxPeg.Services.PegRest
{
    /// <summary>
    /// TASBCommonObj (uASBCommonObj) as far as the PEG REST calls use it: ValidateSessionForMob.
    /// The Pascal unit is not in the sources, so this is rebuilt from the session Axpert keeps in
    /// Redis, not ported line by line. At login Axpert writes the hash
    /// "&lt;schema&gt;-axloggedUser" (ARMCommon Constants.AXLOGGEDUSER), one field per user, holding
    /// "&lt;user&gt;♦&lt;Axpert session id&gt;♣&lt;flags&gt;"; logging out removes the field. The request is
    /// valid when its "s" is the session id Axpert holds for its user. Intentional parity
    /// deviations (recorded in conversion-matrix.md): licCheck is not evaluated, a request
    /// without "s" is refused (user/password/seed logins are not checked), and the error text is ours.
    /// </summary>
    public sealed class AsbCommonObj : IAsbSession
    {
        /// <summary>ARMCommon Constants.AXLOGGEDUSER: the suffix of Axpert's logged-in-user hash.</summary>
        private const string LoggedUserKey = "axloggedUser";

        private const char SessionStart = '♦'; // ♦
        private const char SessionEnd = '♣';   // ♣

        internal const string InvalidSessionMessage = "Session authentication failed. Please login again.";

        private readonly IAxExtend _axExtend;
        private readonly IAppSettingsHelper _appSettings;

        public AsbCommonObj(IAxExtend axExtend, IAppSettingsHelper appSettings)
        {
            _axExtend = axExtend;
            _appSettings = appSettings;
        }

        /// <summary>
        /// ASBCommonObj.licCheck := licCheck; ValidateSessionForMob: '' when the request's session
        /// is the user's live Axpert session, otherwise '{"error":"&lt;message&gt;"}'.
        /// </summary>
        public async Task<string> ValidateSessionForMobAsync(PegRestContext context, bool licCheck)
        {
            PegActionsContext ctx = context.Actions;
            JsonObject? call = ServiceCallSection(ctx.Request);
            string userName = ctx.UserName != string.Empty ? ctx.UserName : PegLegacy.JsonText(call?["username"]).Trim();
            string sessionId = PegLegacy.JsonText(call?["s"]).Trim();
            string appName = ctx.AppName != string.Empty ? ctx.AppName : PegLegacy.JsonText(call?["axpapp"]).Trim();

            if (sessionId == string.Empty)
            {
                Log.Debug("ValidateSessionForMob: no session id (s) in the {ServiceName} request", ctx.ServiceName);
                return Error(InvalidSessionMessage);
            }

            string schema = _appSettings.GetDBConfigurations(appName)["DBUser"];
            string key = schema + "-" + LoggedUserKey;

            string? entry;
            if (!await _axExtend.OpenRedisConnectionAsync(appName))
            {
                return Error("Unable to connect to Redis to validate the session.");
            }

            try
            {
                entry = await (await _axExtend.GetRedis()).HashGetAsync(key, userName);
            }
            finally
            {
                await _axExtend.CloseRedisConnectionAsync();
            }

            string? loggedSessionId = LoggedSessionId(entry);
            if (loggedSessionId == null || !string.Equals(loggedSessionId, sessionId, StringComparison.Ordinal))
            {
                Log.Debug("ValidateSessionForMob: {UserName} has no live Axpert session matching the request ({State})",
                    userName, loggedSessionId == null ? "not logged in" : "different session");
                return Error(InvalidSessionMessage);
            }

            Log.Debug("ValidateSessionForMob: session valid for {UserName} (licCheck {LicCheck} not evaluated)", userName, licCheck);
            return string.Empty;
        }

        /// <summary>
        /// The Axpert session id in an axloggedUser value. The value is a .NET BinaryFormatter
        /// string record; the text between ♦ and ♣ is read straight from the bytes, so the
        /// unsafe BinaryFormatter (ARMCommon HashGetBinaryAsync) is not needed.
        /// </summary>
        internal static string? LoggedSessionId(string? entry)
        {
            if (string.IsNullOrEmpty(entry))
            {
                return null;
            }

            int start = entry.IndexOf(SessionStart);
            int end = start < 0 ? -1 : entry.IndexOf(SessionEnd, start + 1);
            if (start < 0 || end < 0)
            {
                return null;
            }

            string id = entry.Substring(start + 1, end - start - 1);
            return id == string.Empty ? null : id;
        }

        /// <summary>The service-call section of the request ({"axapprove": {...}}): the object that names the user.</summary>
        private static JsonObject? ServiceCallSection(JsonObject request)
        {
            foreach (var pair in request)
            {
                if (pair.Value is JsonObject section && section.ContainsKey("username"))
                {
                    return section;
                }
            }

            return null;
        }

        private static string Error(string message) => "{\"error\":\"" + message + "\"}";
    }
}
