using System;
using System.Collections.Generic;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using ARMCommon.Helpers;
using ARMCommon.Interface;
using AxExtend.Interface;
using AxPeg.Services.Peg.Actions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;

namespace AxPeg.Services.FormRuntime
{
    /// <summary>
    /// Builds the ARM <see cref="Utils"/> that the ARM form libraries (AxStructDef, AxParser,
    /// AxValidate) run on. ARM normally fills Utils from an ARM session in Redis; a PEG request
    /// carries the Axpert session instead, so the application, user and globalvars come from the
    /// request, and the database is the connection AxPeg already opened through IAxExtend. The
    /// form definition, parser SQL and validation SQL therefore run on the same connection and
    /// transaction as the rest of the action, as the Pascal runtime did.
    /// One instance per request (scoped).
    /// </summary>
    public sealed class ArmAxpertRuntime
    {
        private readonly IConfiguration _config;
        private readonly IAxExtend _axExtend;
        private Utils? _utils;
        private string _utilsAppName = string.Empty;

        public ArmAxpertRuntime(IConfiguration config, IAxExtend axExtend, IARMLogTraceService trace)
        {
            _config = config;
            _axExtend = axExtend;
            Trace = trace;
        }

        /// <summary>The request's ARM trace log (scoped), shared with the controller and AxPegRepository.</summary>
        public IARMLogTraceService Trace { get; }

        /// <summary>
        /// The ARM Utils for the request's application. The connection must already be open
        /// (the actions open it for the request's axpapp before they load a form).
        /// </summary>
        public async Task<Utils> GetUtilsAsync(PegActionsContext ctx)
        {
            if (_utils != null && string.Equals(_utilsAppName, ctx.AppName, StringComparison.OrdinalIgnoreCase))
            {
                RefreshSession(_utils, ctx);
                return _utils;
            }

            IDbHelper db = await _axExtend.GetDB()
                ?? throw new InvalidOperationException("The database connection must be opened before the form runtime is used.");

            var utils = new Utils(_config, await _axExtend.GetRedis(), await _axExtend.GetAppSettings(), Trace)
            {
                _appName = ctx.AppName,
                _dbHelper = db,
            };

            Dictionary<string, string>? dbConfig = await utils.GetDBConfigurations(ctx.AppName);
            utils._dbType = dbConfig != null && dbConfig.TryGetValue("DBType", out string? dbType) && !string.IsNullOrEmpty(dbType)
                ? dbType
                : db.GetDBType();
            utils._dbVars = utils.GetDBVarsList(utils._dbType);

            RefreshSession(utils, ctx);
            _utils = utils;
            _utilsAppName = ctx.AppName;
            return utils;
        }

        /// <summary>
        /// The user of a form session (gf.username): the context's user name, or the session user
        /// when it is blank, as in the child context AxSend runs on.
        /// </summary>
        public static string FormUser(PegActionsContext ctx) =>
            string.IsNullOrWhiteSpace(ctx.UserName) ? ctx.SessionUserName : ctx.UserName;

        /// <summary>
        /// The session values ARM reads from its Redis session: application, user and language,
        /// plus the request's globalvars and uservars (the Axpert session's parser globals).
        /// </summary>
        private static void RefreshSession(Utils utils, PegActionsContext ctx)
        {
            utils._sessionVars[Constants.SESSION_DATA.APPNAME.ToString()] = ctx.AppName;
            utils._sessionVars[Constants.SESSION_DATA.USERNAME.ToString()] = FormUser(ctx);
            if (!utils._sessionVars.ContainsKey(Constants.SESSION_DATA.LANGUAGE.ToString()))
            {
                utils._sessionVars[Constants.SESSION_DATA.LANGUAGE.ToString()] = "ENGLISH";
            }

            CopyVars(ctx.Request, "globalvars", utils._globalVars);
            CopyVars(ctx.Request, "uservars", utils._globalVars);
            utils._globalVars["username"] = FormUser(ctx);
        }

        private static void CopyVars(JsonObject request, string section, Dictionary<string, string> target)
        {
            if (!request.TryGetPropertyValue(section, out JsonNode? node) || node == null)
            {
                return;
            }

            if (node is JsonObject vars)
            {
                foreach (KeyValuePair<string, JsonNode?> pair in vars)
                {
                    target[pair.Key] = pair.Value is JsonValue value ? value.ToString() : pair.Value?.ToJsonString() ?? string.Empty;
                }

                return;
            }

            // ARM (ARMPEG.GetSessionDataForPEG) sends the section as an XML string:
            // "<globalvars><name>value</name>...</globalvars>".
            string text = node is JsonValue textValue ? textValue.ToString() : string.Empty;
            if (!text.TrimStart().StartsWith("<", StringComparison.Ordinal))
            {
                return;
            }

            try
            {
                foreach (System.Xml.Linq.XElement element in System.Xml.Linq.XElement.Parse(text).Elements())
                {
                    target[element.Name.LocalName] = element.Value;
                }
            }
            catch (System.Xml.XmlException ex)
            {
                Serilog.Log.Warning(ex, "The request's {Section} is not valid XML; it is ignored.", section);
            }
        }
    }
}
