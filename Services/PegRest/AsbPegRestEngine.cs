using System;
using System.Collections.Generic;
using System.Data;
using System.Diagnostics;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using AxPeg.Lib.Interfaces;
using AxPeg.Repositories.Interfaces;
using AxPeg.Services.Interfaces;
using AxPeg.Services.Peg;
using AxPeg.Services.Peg.Actions;
using Serilog;
using static AxPeg.Services.Peg.PegLegacy;

namespace AxPeg.Services.PegRest
{
    /// <summary>
    /// Behavioral-parity port of TASBPegObj (PegModulesPascal/uASBPegRestObj.pas), the PEG REST
    /// web service. Its public calls take the request JSON, validate it (answering errors as
    /// JSON), open the project connection, run the action and close the connection. The routines
    /// TASBPegObj shares unchanged with TAxPEGActions run on <see cref="AxPegActionsEngine"/>
    /// with the same <see cref="PegActionsContext"/>; this class holds the routines that differ
    /// or that only the REST object has. Method names follow the Pascal routines.
    /// </summary>
    public sealed partial class AsbPegRestEngine : PegSqlBase
    {
        private readonly AxPegActionsEngine _actions;
        private readonly IAsbSession _session;
        private readonly IRedisCacheService _redis;
        private readonly IStompPublisher _stomp;
        private readonly IPegFormRuntime _forms;
        private readonly IPegAmendRuntime _amend;
        private readonly IAxPegEngine _peg;

        public AsbPegRestEngine(IAxPegRepository db, IAxRuntime runtime, AxPegActionsEngine actions,
            IAsbSession session, IRedisCacheService redis, IStompPublisher stomp,
            IPegFormRuntime forms, IPegAmendRuntime amend, IAxPegEngine peg)
            : base(db, runtime)
        {
            _actions = actions;
            _session = session;
            _redis = redis;
            _stomp = stomp;
            _forms = forms;
            _amend = amend;
            _peg = peg;
        }

        // ---- Create ------------------------------------------------------------------

        /// <summary>TASBPegObj.Create: the field defaults of a new REST object.</summary>
        public static PegRestContext Create()
        {
            var rctx = new PegRestContext();
            PegActionsContext ctx = rctx.Actions;
            ctx.Trace = string.Empty;
            ctx.ServiceName = string.Empty;
            ctx.AxTaskPriorTask = string.Empty;
            ctx.AxTaskPriorIndex = "0";
            ctx.AxTaskPriorUserName = string.Empty;
            ctx.AxTaskInitiator = string.Empty;
            ctx.AxReturnToUserName = string.Empty;
            ctx.HasTstructData = false;
            ctx.IsTaskSkipped = false;
            ctx.GlobKeyValue = string.Empty;
            ctx.PEGTaskEventDateTime = string.Empty;
            ctx.GlobTaskId = string.Empty;
            ctx.IsPEGV2 = true;
            ctx.AsbRestCopy = true;
            ctx.CurTaskIsSubTask = false;
            ctx.AxSubTasksParentTask = string.Empty;
            ctx.AxGroupWithPriorIndex = string.Empty;
            ctx.AxRecordId = "0";
            ctx.IsParentTask = false;
            ctx.IsFinalApproval = false;
            ctx.AddPublishRMQObjToList = true;
            ctx.IsAmendmentProcess = false;
            ctx.PEGAprvNfwdNextTaskName = string.Empty;
            return rctx;
        }

        // ---- Project connection ---------------------------------------------------------

        /// <summary>
        /// ConnectToProject: converts the request to the Axpert transaction XML (kept for the
        /// form runtime) and opens the connection of the application. The Pascal's nested
        /// ConvertToXMLDoc is the same conversion as ConvertJSONToXMLDoc.
        /// </summary>
        public async Task ConnectToProjectAsync(PegRestContext rctx, string db)
        {
            PegActionsContext ctx = rctx.Actions;
            rctx.ServiceStart = DateTime.Now;
            rctx.InputXml = AxPegActionsEngine.ConvertJSONToXMLDoc(ctx.Request, ctx.ServiceName == "Saving data");
            WriteLog(ctx.ServiceName + " input xml: " + rctx.InputXml);
            if (!await _db.OpenConnectionAsync(db))
            {
                throw new InvalidOperationException("Unable to connect to " + db);
            }

            rctx.Connected = true;
            ctx.AppName = db;
            if (ctx.ServiceName != "Upload file" && ctx.ServiceName != "Add video")
            {
                Log.Debug("{Xml}", rctx.InputXml.ToString());
            }
        }

        /// <summary>
        /// CloseProject: closes the connection and returns the time taken as
        /// {"timetaken":[{"total":"ms"},{"dbtime":"ms"}]}. A close error is kept in CloseError.
        /// The database time (gf.dbtimetaken) is not measured here and is 0.
        /// </summary>
        public async Task<string> CloseProjectAsync(PegRestContext rctx)
        {
            if (!rctx.Connected)
            {
                return string.Empty;
            }

            try
            {
                await _db.CloseConnectionAsync();
            }
            catch (Exception e)
            {
                rctx.CloseError = e.Message;
            }

            rctx.Connected = false;
            long total = (long)(DateTime.Now - rctx.ServiceStart).TotalMilliseconds;
            return "{\"timetaken\":[{\"total\":\"" + total + "\"},{\"dbtime\":\"0\"}]}";
        }

        /// <summary>LoadXMLDataFromWS: LoadXMLData(xml).</summary>
        public static System.Xml.Linq.XDocument LoadXMLDataFromWS(string xml) => System.Xml.Linq.XDocument.Parse(xml);

        // ---- Responses ------------------------------------------------------------------

        /// <summary>
        /// CreateErrNode: '&lt;error&gt;msg&lt;/error&gt;' for an XML result, otherwise
        /// {"error":{"status":"Failed","msg":"..."}} with the error tags removed and backslashes
        /// and quotes escaped.
        /// Intentional parity deviation (ADR 0007, reliability): control characters (line breaks,
        /// tabs) are escaped too. The Pascal leaves them raw; .NET driver messages carry them
        /// (Npgsql: "...\n\nPOSITION: 8"), so the error text was invalid JSON and the route
        /// answered null instead of the error.
        /// </summary>
        public static string CreateErrNode(string errMsg, bool xmlResult)
        {
            if (xmlResult)
            {
                return "<error>" + errMsg + "</error>";
            }

            errMsg = errMsg.Replace("<error>", string.Empty).Replace("</error>", string.Empty)
                .Replace("\\", "\\\\").Replace("\"", "\\\"");
            return "{\"error\":{\"status\":\"Failed\",\"msg\":\"" + EscapeControlChars(errMsg) + "\"}}";
        }

        /// <summary>Escapes the characters below U+0020, which JSON strings may not hold raw.</summary>
        private static string EscapeControlChars(string text)
        {
            var sb = new StringBuilder(text.Length);
            foreach (char c in text)
            {
                switch (c)
                {
                    case '\n': sb.Append("\\n"); break;
                    case '\r': sb.Append("\\r"); break;
                    case '\t': sb.Append("\\t"); break;
                    default:
                        if (c < ' ')
                        {
                            sb.Append("\\u").Append(((int)c).ToString("x4"));
                        }
                        else
                        {
                            sb.Append(c);
                        }

                        break;
                }
            }

            return sb.ToString();
        }

        /// <summary>
        /// TJSONObject.ParseJSONValue(TEncoding.ASCII.GetBytes(text), 0) as TJSONObject: characters
        /// outside ASCII become '?', and text that is not a JSON object gives null.
        /// </summary>
        public static JsonObject? ParseAsciiJson(string text)
        {
            var ascii = new StringBuilder(text.Length);
            foreach (char c in text)
            {
                ascii.Append(c > 127 ? '?' : c);
            }

            return ParseJson(ascii.ToString());
        }

        /// <summary>TJSONObject.ParseJSONValue(text) as TJSONObject: null when it is not a JSON object.</summary>
        public static JsonObject? ParseJson(string text)
        {
            try
            {
                return JsonNode.Parse(text) as JsonObject;
            }
            catch (System.Text.Json.JsonException)
            {
                return null;
            }
        }

        /// <summary>The validation answers of the REST calls ('{"status":"failed","msg":...}').</summary>
        private static JsonObject? Failed(string message) =>
            ParseAsciiJson("{\"status\":\"failed\",\"msg\":\"" + message + "\"}");

        /// <summary>The missing-application answer, wrapped in "error".</summary>
        private static JsonObject? AppMissing(string serviceName) =>
            ParseAsciiJson("{\"error\":{\"status\":\"failed\",\"msg\":\"application(axpapp) not specified in the "
                + serviceName + " service request.\"}}");

        /// <summary>WriteLog: the service log of the REST DLL.</summary>
        private static void WriteLog(string message) => Log.Debug("{Message}", message);

        /// <summary>
        /// The end of every REST call: close the project when it was opened, and answer a close
        /// error instead of the result.
        /// </summary>
        private async Task<JsonObject?> FinishAsync(PegRestContext rctx, JsonObject? result)
        {
            string output = string.Empty;
            if (rctx.Connected)
            {
                Log.Debug("{ServiceName} webservice completed", rctx.Actions.ServiceName);
                await CloseProjectAsync(rctx);
            }

            if (rctx.CloseError != string.Empty)
            {
                output = CreateErrNode(rctx.CloseError, false);
            }

            if (output != string.Empty)
            {
                result = ParseJson(output);
            }

            return result;
        }

        /// <summary>The except block of the REST calls: the error as CreateErrNode JSON.</summary>
        private static JsonObject? ErrorResult(PegRestContext rctx, Exception e)
        {
            Log.Debug("Exception in {ServiceName} : {Message}", rctx.Actions.ServiceName, e.Message);
            string json = CreateErrNode(e.Message, false);
            Log.Debug("Result : {Result}", json);
            return ParseAsciiJson(AxPegActionsEngine.RemoveSplitCharAndMakeValidJsonStr(json));
        }

        /// <summary>
        /// ASBCommonObj.licCheck := true; ValidateSessionForMob. An '{"error":...}' answer is
        /// raised with the text between '{"error":' and the last two characters.
        /// </summary>
        private async Task ValidateSessionAsync(PegRestContext rctx)
        {
            string x = await _session.ValidateSessionForMobAsync(rctx, true);
            if (Copy(x, 1, 9) == "{\"error\":")
            {
                throw new InvalidOperationException(Copy(x, 11, x.Length - 12));
            }

            // dbm.gf.username: the session the check opened is the request user's.
            rctx.Actions.SessionUserName = rctx.Actions.UserName;
        }

        // ---- GetMetaData -----------------------------------------------------------------

        /// <summary>
        /// GetMetaData: the DataFields of a process task
        /// ({"status":"success","msg":"MetaData fetched successfully.","metadata":"..."}).
        /// DataFields is placed in the JSON text unescaped, so a value with quotes gives a null result.
        /// </summary>
        public async Task<JsonObject?> GetMetaDataAsync(JsonObject request)
        {
            const string serviceCall = "getmetadata";
            PegRestContext rctx = Create();
            PegActionsContext ctx = rctx.Actions;
            JsonObject? result;
            string jsonResult = string.Empty;
            try
            {
                ctx.ServiceName = "GetMetaData";
                WriteLog("JSON input received: " + request.ToJsonString());
                ctx.Request = request;
                string axpapp = GetJsonValue(request, serviceCall, "axpapp").Trim();
                if (axpapp == string.Empty)
                {
                    return AppMissing(ctx.ServiceName);
                }

                ctx.UserName = GetJsonValue(request, serviceCall, "username").Trim();
                if (ctx.UserName == string.Empty)
                {
                    return Failed("Username not specified in the " + ctx.ServiceName + " service request.");
                }

                ctx.Password = GetJsonValue(request, serviceCall, "password").Trim();
                if (ctx.Password == string.Empty)
                {
                    return Failed("Password not specified in the " + ctx.ServiceName + " service request.");
                }

                string processName = GetJsonValue(request, serviceCall, "processname").Trim();
                if (processName == string.Empty)
                {
                    return Failed("ProcessName not specified in the " + ctx.ServiceName + " service request.");
                }

                string taskName = GetJsonValue(request, serviceCall, "taskname").Trim();
                if (taskName == string.Empty)
                {
                    return Failed("TaskName not specified in the " + ctx.ServiceName + " service request.");
                }

                rctx.Seed = GetJsonValue(request, serviceCall, "seed").Trim();
                ctx.Trace = "true";
                rctx.OpenConnect = true;
                WriteLog("Connecting the DB: " + axpapp);
                await ConnectToProjectAsync(rctx, axpapp);
                WriteLog("Connected the DB");
                Log.Debug("Executing {ServiceName} webservice", ctx.ServiceName);
                await ValidateSessionAsync(rctx);

                string dataFields = string.Empty;
                List<DataRow> rows = await QueryAsync("select DataFields from AxProcessDef where lower(ProcessName)="
                    + QL(processName) + " and lower(TaskName) = " + QL(taskName));
                if (rows.Count > 0)
                {
                    dataFields = Str(rows[0], "DataFields");
                }

                jsonResult = "{\"status\":\"success\",\"msg\":\"MetaData fetched successfully.\",\"metadata\":\"" + dataFields + "\"}";
                result = ParseAsciiJson(AxPegActionsEngine.RemoveSplitCharAndMakeValidJsonStr(jsonResult));
            }
            catch (Exception e)
            {
                result = ErrorResult(rctx, e);
            }

            return await FinishAsync(rctx, result);
        }

        // ---- Base form status ------------------------------------------------------------

        /// <summary>
        /// UpdateStatusInBaseForm: the Pascal exits at its first line ("not required since
        /// axpeg_transid introduced to update status"); the rest of its body never runs.
        /// </summary>
        public static void UpdateStatusInBaseForm(string keyField, string keyValue, string status, string userName)
        {
        }

        // ---- RabbitMQ over STOMP ---------------------------------------------------------

        /// <summary>BeforeSendFrame: logs the frame about to be sent.</summary>
        private static void BeforeSendFrame(string frame)
        {
            try
            {
                Log.Debug("BeforeSendFrame starts.");
                Log.Debug("Frame output {Frame}", frame);
                Log.Debug("BeforeSendFrame ends.");
            }
            catch (Exception e)
            {
                Log.Debug("Error in BeforeSendFrame {Message}", e.Message);
            }
        }

        /// <summary>
        /// ReadRMQServerConfig: 'host~port~user~password~queue' from the Redis key
        /// 'axpegrmqconfig'. A missing value is logged and leaves the server unset. The Pascal
        /// first required the session's Redis host and password; the Redis service holds that
        /// configuration here, and a Redis failure is logged the same way.
        /// </summary>
        public async Task ReadRMQServerConfigAsync(PegRestContext rctx)
        {
            Log.Debug("ReadRMQServerConfig starts.");
            string config;
            try
            {
                config = await _redis.StringGetAsync(rctx.Actions.AppName, "axpegrmqconfig") ?? string.Empty;
            }
            catch (Exception e)
            {
                Log.Debug("ASBPegRestObj/ReadRMQServerConfig/ Error : Invalid redis config found. {Message}", e.Message);
                return;
            }

            if (config == string.Empty)
            {
                Log.Debug("ASBPegRestObj/ReadRMQServerConfig/ Error : RMQ configuratiopn details not found.");
                return;
            }

            rctx.RmqHost = GetNthString(config, 1, "~");
            rctx.RmqPort = int.Parse(GetNthString(config, 2, "~"), System.Globalization.CultureInfo.InvariantCulture);
            rctx.RmqUserName = GetNthString(config, 3, "~");
            rctx.RmqPassword = GetNthString(config, 4, "~");
            rctx.RmqQueue = GetNthString(config, 5, "~");
            Log.Debug("ReadRMQServerConfig ends.");
        }

        /// <summary>ConnectRMQServer: the STOMP client takes the server read by ReadRMQServerConfig (kept in the context).</summary>
        public static void ConnectRMQServer(PegRestContext rctx)
        {
            Log.Debug("ConnectRMQServer starts.");
            Log.Debug("ConnectRMQServer ends.");
        }

        /// <summary>PublishMessage: connect, send (a send error is logged), disconnect.</summary>
        public Task PublishMessageAsync(PegRestContext rctx, string queueName, string message) =>
            _stomp.PublishAsync(rctx.RmqHost, rctx.RmqPort, rctx.RmqUserName, rctx.RmqPassword, queueName, message,
                BeforeSendFrame, e => Log.Debug("Error in Publish {Message}", e.Message));

        /// <summary>PushMessageToRMQ: reads the RMQ server from Redis and publishes the message to its queue.</summary>
        public async Task PushMessageToRMQAsync(PegRestContext rctx, string message)
        {
            Log.Debug("PushMessageToRMQ starts...");
            await ReadRMQServerConfigAsync(rctx);
            ConnectRMQServer(rctx);
            await PublishMessageAsync(rctx, rctx.RmqQueue, message);
            Log.Debug("PushMessageToRMQ ends.");
        }
    }
}
