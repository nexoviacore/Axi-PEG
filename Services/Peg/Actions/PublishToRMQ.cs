using System;
using System.Globalization;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using System.Xml.Linq;
using ARMCommon.Interface;
using Serilog;

namespace AxPeg.Services.Peg.Actions
{
    /// <summary>
    /// TPublishToRMQ (uPublishToRMQ.pas) over ARM's ARMPushToQueue API: the message is posted to
    /// the app's AxRMQAPIURL as ARMQueueData, and ARM puts it on RabbitMQ.
    /// </summary>
    /// <remarks>
    /// uPublishToRMQ.pas is not in the provided sources. The queue envelope
    /// ({url, method, payload} in queuedata) is the one ARM's PEG notification consumers read;
    /// the axnotify payload of PublishMessage is modelled on ARM's PEG reminder / escalation
    /// services (scriptname axpeg_notification, a notifications array of task identifiers) and
    /// is not verified against the legacy service. Delivery stays as it was: one attempt, errors
    /// logged, the action is not failed and nothing is retried (ADR 0011).
    /// </remarks>
    public sealed class PublishToRMQ : IPegActionsMessaging, IPegNotificationPublisher
    {
        /// <summary>The queue ARMPEGNotificationWorkerService consumes (AppConfig:QueueName).</summary>
        public const string NotifyQueueName = "axpeg_notification";

        private readonly IHttpClientFactory _httpClientFactory;
        private readonly IAppSettingsService _appSettings;

        public PublishToRMQ(IHttpClientFactory httpClientFactory, IAppSettingsService appSettings)
        {
            _httpClientFactory = httpClientFactory;
            _appSettings = appSettings;
        }

        /// <summary>PublishMessage for a TAxPEGActions notification.</summary>
        public Task PublishMessageAsync(PegActionsContext context, PegNotification notification) =>
            PublishMessageAsync(context.AppName, context.UserName, context.Trace,
                notification.RecordId.Length > 0 ? notification.RecordId : context.AxRecordId, notification);

        /// <summary>PublishMessage for a TAxPEG notification.</summary>
        public Task PublishMessageAsync(PegContext context, PegNotification notification) =>
            PublishMessageAsync(context.AppName, context.UserName, "false",
                context.LastSavedRecordId.ToString(CultureInfo.InvariantCulture), notification);

        /// <summary>
        /// TAxPEG.PushSaveDataToQueue → TPublishToRMQ.PushMessageToRMQ(sAPIPayload, '0'): the save
        /// payload goes to the form's queue, for the consumer to post to AxRapidSaveURL.
        /// </summary>
        public Task PushSaveDataAsync(PegContext context, string queueName, string apiPayload, string rmqApiUrl, string scriptsApiUrl) =>
            PushMessageToRMQAsync(rmqApiUrl, queueName, scriptsApiUrl, apiPayload, 0, "save data");

        /// <summary>TXSMTP.SendMail: uXSMTP.pas is not available, so mail is still not sent.</summary>
        public Task<string> SendMailAsync(PegActionsContext context, XElement mail)
        {
            Log.Warning("PEG mail notification not sent: uXSMTP.pas is not available to migrate.");
            return Task.FromResult(string.Empty);
        }

        private async Task PublishMessageAsync(string appName, string userName, string trace, string recordId, PegNotification n)
        {
            var resources = _appSettings.GetInternalResources(appName);
            string rmqApiUrl = resources?.AxRMQAPIURL ?? string.Empty;
            string axNotifyUrl = AxNotifyUrl(resources?.AxScriptsAPIURL);
            if (axNotifyUrl.Length == 0)
            {
                Log.Warning("PEG notification for task {TaskId} not published: AxScriptsAPIURL is not set for {App}.", n.TaskId, appName);
                return;
            }

            var payload = new JsonObject
            {
                ["axnotify"] = new JsonObject
                {
                    ["axpapp"] = appName,
                    ["scriptname"] = NotifyQueueName,
                    ["trace"] = string.IsNullOrEmpty(trace) ? "false" : trace,
                    ["stype"] = "tstructs",
                    ["username"] = userName,
                    ["notifications"] = new JsonArray(new JsonObject
                    {
                        ["sname"] = n.TransId,
                        ["recordid"] = recordId,
                        ["taskid"] = n.TaskId,
                        ["processname"] = n.ProcessName,
                        ["taskname"] = n.TaskName,
                        ["keyfield"] = n.KeyField,
                        ["keyvalue"] = n.KeyValue,
                        ["istasknotification"] = Flag(n.IsTaskNotification),
                        ["notify"] = Flag(n.Notification),
                        ["remind"] = Flag(n.Remind),
                        ["escalate"] = Flag(n.Escalate),
                        ["usebusinessdatelogic"] = Flag(n.UseBusinessDateLogic),
                        ["ispegv2"] = Flag(n.IsPEGV2),
                    }),
                },
            };

            await PushMessageToRMQAsync(rmqApiUrl, NotifyQueueName, axNotifyUrl, payload.ToJsonString(), 0, n.TaskName);
        }

        /// <summary>
        /// PushMessageToRMQ: ARMQueueData {queuename, queuedata = {url, method, payload}} posted to
        /// ARMPushToQueue, which answers 200 when the message is queued.
        /// </summary>
        private async Task PushMessageToRMQAsync(string rmqApiUrl, string queueName, string targetUrl, string payload, int delayMs, string taskName)
        {
            if (string.IsNullOrWhiteSpace(rmqApiUrl) || string.IsNullOrWhiteSpace(queueName))
            {
                Log.Warning("PushMessageToRMQ skipped for {TaskName}: AxRMQAPIURL or queue name is empty.", taskName);
                return;
            }

            var queueData = new JsonObject { ["url"] = targetUrl, ["method"] = "POST", ["payload"] = payload };
            var body = new JsonObject
            {
                ["queuename"] = queueName,
                ["queuedata"] = queueData.ToJsonString(),
                ["trace"] = false,
                ["timespandelay"] = delayMs,
            };

            try
            {
                using HttpClient client = _httpClientFactory.CreateClient();
                using var content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
                using HttpResponseMessage response = await client.PostAsync(rmqApiUrl, content);
                string result = await response.Content.ReadAsStringAsync();
                if (response.IsSuccessStatusCode)
                    Log.Debug("PushMessageToRMQ {Queue} for {TaskName}: {Result}", queueName, taskName, result);
                else
                    Log.Warning("PushMessageToRMQ {Queue} for {TaskName} failed: {Status} {Result}", queueName, taskName, (int)response.StatusCode, result);
            }
            catch (Exception e)
            {
                Log.Warning("PushMessageToRMQ {Queue} for {TaskName} failed: {Message}", queueName, taskName, e.Message);
            }
        }

        /// <summary>The axnotify route beside the configured scriptsapi route (TASBScriptRest/axnotify).</summary>
        internal static string AxNotifyUrl(string? scriptsApiUrl)
        {
            if (string.IsNullOrWhiteSpace(scriptsApiUrl))
                return string.Empty;
            string url = scriptsApiUrl.TrimEnd('/');
            int slash = url.LastIndexOf('/');
            return slash < 0 ? string.Empty : url[..(slash + 1)] + "axnotify";
        }

        private static string Flag(bool value) => value ? "true" : "false";
    }
}
