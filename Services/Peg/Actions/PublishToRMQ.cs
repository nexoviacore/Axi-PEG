using System;
using System.Data;
using System.Globalization;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using System.Xml.Linq;
using ARMCommon.Interface;
using AxPeg.Repositories.Interfaces;
using Serilog;
using static AxPeg.Services.Peg.PegLegacy;

namespace AxPeg.Services.Peg.Actions
{
    /// <summary>
    /// TPublishToRMQ (uPublishToRMQ.pas) over ARM's ARMPushToQueue API: the message is posted to
    /// the app's AxRMQAPIURL as ARMQueueData, and ARM puts it on RabbitMQ.
    /// </summary>
    /// <remarks>
    /// uPublishToRMQ.pas is not in the provided sources. The queue envelope
    /// ({url, method, payload} in queuedata) is the one ARM's PEG notification consumers read.
    /// The scriptsapi payload, its target URL and the PostNotify lookup follow the legacy
    /// service's own trace logs (AxApprove and AxReject, June and July 2026); the return and
    /// reject columns and istasknotification follow the text of ASBPegRest.dll. As there, a task
    /// without a notification template publishes nothing. Delivery stays as it was: one attempt,
    /// errors logged, the action is not failed and nothing is retried (ADR 0011).
    /// </remarks>
    public sealed class PublishToRMQ : IPegActionsMessaging, IPegNotificationPublisher
    {
        /// <summary>The queue ARMPEGNotificationWorkerService consumes (AppConfig:QueueName).</summary>
        public const string NotifyQueueName = "axpeg_notification";

        private readonly IHttpClientFactory _httpClientFactory;
        private readonly IAppSettingsService _appSettings;
        private readonly IAxPegRepository _db;
        private readonly AxMessageHubMailer _mailer;

        public PublishToRMQ(IHttpClientFactory httpClientFactory, IAppSettingsService appSettings, IAxPegRepository db, AxMessageHubMailer mailer)
        {
            _httpClientFactory = httpClientFactory;
            _appSettings = appSettings;
            _db = db;
            _mailer = mailer;
        }

        /// <summary>PublishMessage for a TAxPEGActions notification.</summary>
        public Task PublishMessageAsync(PegActionsContext context, PegNotification notification) =>
            PublishMessageAsync(context.AppName, context.UserName,
                notification.RecordId.Length > 0 ? notification.RecordId : context.AxRecordId, notification);

        /// <summary>PublishMessage for a TAxPEG notification.</summary>
        public Task PublishMessageAsync(PegContext context, PegNotification notification) =>
            PublishMessageAsync(context.AppName, context.UserName,
                context.LastSavedRecordId.ToString(CultureInfo.InvariantCulture), notification);

        /// <summary>
        /// TAxPEG.PushSaveDataToQueue → TPublishToRMQ.PushMessageToRMQ(sAPIPayload, '0'): the save
        /// payload goes to the form's queue, for the consumer to post to AxRapidSaveURL.
        /// </summary>
        public Task PushSaveDataAsync(PegContext context, string queueName, string apiPayload, string rmqApiUrl, string scriptsApiUrl) =>
            PushMessageToRMQAsync(rmqApiUrl, queueName, scriptsApiUrl, apiPayload, 0, "save data");

        /// <summary>TXSMTP.SendMail, through AxMessageHub.</summary>
        public Task<string> SendMailAsync(PegActionsContext context, XElement mail) => _mailer.SendAsync(context.AppName, mail);

        public bool MailEnabled => _mailer.Enabled;

        private async Task PublishMessageAsync(string appName, string userName, string recordId, PegNotification n)
        {
            var resources = _appSettings.GetInternalResources(appName);
            string scriptsApiUrl = resources?.AxScriptsAPIURL ?? string.Empty;
            if (string.IsNullOrWhiteSpace(scriptsApiUrl))
            {
                Log.Warning("PEG notification for task {TaskId} not published: AxScriptsAPIURL is not set for {App}.", n.TaskId, appName);
                return;
            }

            string template = await NotificationTemplateAsync(n);
            if (template.Length == 0)
            {
                Log.Debug("PEG notification for task {TaskId} not published: no notification template for {TaskName}.", n.TaskId, n.TaskName);
                return;
            }

            string payload = NotificationPayload(appName, userName, recordId, template, n).ToJsonString();
            await PushMessageToRMQAsync(resources?.AxRMQAPIURL ?? string.Empty, NotifyQueueName, scriptsApiUrl, payload, 0, n.TaskName);
        }

        /// <summary>PrepareScriptsRequestPayload, with the template PrepareNotificationDetails adds.</summary>
        private static JsonObject NotificationPayload(string appName, string userName, string recordId, string template, PegNotification n) => new()
        {
            ["scriptsapi"] = new JsonObject
            {
                ["axpapp"] = appName,
                ["username"] = userName,
                ["apiname"] = "PEG Notification",
                ["scriptname"] = NotifyQueueName,
                ["stype"] = "tstructs",
                ["sname"] = n.TransId,
                ["recordid"] = recordId,
                ["trace"] = "True", // always, whatever the action's own trace
                ["notifytemplate"] = template,
                ["taskid"] = n.TaskId,
                ["processname"] = n.ProcessName,
                ["taskname"] = n.TaskName,
                ["keyfield"] = n.KeyField,
                ["keyvalue"] = n.KeyValue,
                ["istasknotification"] = n.IsTaskNotification ? "true" : "false",
            },
            ["varlist"] = new JsonObject { ["row"] = new JsonObject() },
        };

        /// <summary>
        /// PrepareNotificationDetails: the template named in the task's definition. A new task uses
        /// TaskNotification; an acted task uses the column of its action. '' when none is set or the
        /// lookup fails (logged, as in the Pascal), and then nothing is published.
        /// </summary>
        public async Task<string> NotificationTemplateAsync(PegNotification n)
        {
            string column = n.IsTaskNotification ? "TaskNotification" : n.ServiceName.ToLowerInvariant() switch
            {
                "axreturn" => "PostNotify_return",
                "axreject" => "PostNotify_reject",
                _ => "PostNotify",
            };
            string sql = $"select {column} from {(n.IsPEGV2 ? "axprocessdefv2" : "axprocessdef")} where lower(processname) = {QL(n.ProcessName)}"
                + $" and lower(TaskName) = {QL(n.TaskName)} and lower(Transid) = {QL(n.TransId)} and lower(Active) = 't'";
            try
            {
                Log.Debug("PEG SQL: {Sql}", sql);
                DataTable? table = await _db.ExecuteQueryAsync(sql);
                return table == null || table.Rows.Count == 0 ? string.Empty : Str(table.Rows[0], column).Trim();
            }
            catch (Exception e)
            {
                Log.Warning("Notification template lookup for task {TaskId} failed: {Message}", n.TaskId, e.Message);
                return string.Empty;
            }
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
    }
}
