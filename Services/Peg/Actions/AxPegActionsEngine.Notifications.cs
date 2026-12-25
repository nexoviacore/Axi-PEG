using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Xml.Linq;
using Serilog;
using static AxPeg.Services.Peg.PegLegacy;

namespace AxPeg.Services.Peg.Actions
{
    // Notifications of TAxPEGActions: RabbitMQ task messages and the e-mail notifications.
    public sealed partial class AxPegActionsEngine
    {
        private static readonly Regex EmailPattern = new(@"^[^@\s]+@[^@\s]+\.[^@\s]+$", RegexOptions.Compiled);

        // ---- RabbitMQ (TPublishToRMQ) ---------------------------------------------

        /// <summary>
        /// PublishMessageToRMQ: queues the notification until PushMessagesToRMQ, or publishes it
        /// at once when queueing is off. The Pascal handed dbCall.Parser to the message and
        /// dropped it (logged) when no form was loaded; the port does the same.
        /// </summary>
        public async Task PublishMessageToRMQAsync(PegActionsContext ctx, string taskId, string transId, string processName, string taskName,
            string keyField, string keyValue, bool remind, bool escalate, bool notification, bool useBusinessDateLogic)
        {
            try
            {
                RequireForm(ctx, "PublishMessageToRMQ");
                // Only an amendment request carries recordid; otherwise read it from the record's make task.
                string recordId = ctx.AxRecordId is "" or "0" ? await GetRecIDUsingTaskIdAsync(taskId) : ctx.AxRecordId;
                var message = new PegNotification(taskId, transId, processName, taskName, keyField, keyValue,
                    remind, escalate, notification, useBusinessDateLogic, ctx.IsTaskNotification, ctx.IsPEGV2, recordId, ctx.ServiceName);
                if (ctx.AddPublishRMQObjToList)
                {
                    ctx.PendingNotifications.Add(message);
                }
                else
                {
                    await _messaging.PublishMessageAsync(ctx, message);
                    await SendTemplateMailAsync(ctx, message);
                }
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "Error in PublishMessageToRMQ");
            }
        }

        /// <summary>PushMessagesToRMQ: publishes the notifications queued during the action.</summary>
        public async Task PushMessagesToRMQAsync(PegActionsContext ctx)
        {
            try
            {
                if (ctx.HoldQueuedNotifications)
                {
                    return;
                }

                if (!ctx.AddPublishRMQObjToList)
                {
                    Log.Debug("PushMessagesToRMQ/Messages processed already while adding tasks.");
                    return;
                }

                foreach (PegNotification message in ctx.PendingNotifications)
                {
                    Log.Debug("Processing message for task {TaskName}", message.TaskName);
                    await _messaging.PublishMessageAsync(ctx, message);
                    await SendTemplateMailAsync(ctx, message);
                }
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "Error in PushMessagesToRMQ");
            }
        }

        /// <summary>PushMessageToRMQ: an empty procedure in the Pascal.</summary>
        public static void PushMessageToRMQ(string message)
        {
        }

        /// <summary>PushNotificationNew: publishes the task notification for an acted task.</summary>
        public async Task PushNotificationNewAsync(PegActionsContext ctx, string taskId, string processName, string taskName,
            string transId, string keyField, string keyValue)
        {
            try
            {
                await PublishMessageToRMQAsync(ctx, taskId, transId, processName, taskName, keyField, keyValue, false, false, true, false);
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "ASBPegRestObj/PushNotification/ Error");
            }
        }

        // ---- E-mail notifications (V1 PreNotify / PostNotify) ----------------------

        /// <summary>
        /// PushNotification: sends the V1 pre/post notification of a task by e-mail, or hands it
        /// to PushMessageToRMQ (a no-op) when e-mail is not enabled. The Pascal calls are commented
        /// out in every action; the routine is kept (ADR 0012).
        /// </summary>
        public async Task PushNotificationAsync(PegActionsContext ctx, string processName, string taskName, string notifyType)
        {
            try
            {
                List<DataRow> rows = await QueryAsync(
                    $"select PreNotify,PostNotify from AxProcessDef where lower(ProcessName)={QL(processName)} and lower(TaskName) = {QL(taskName)}");
                string notifyName = string.Empty;
                if (rows.Count > 0)
                {
                    notifyName = notifyType.ToLowerInvariant() switch
                    {
                        "prenotify" => Str(rows[0], "PreNotify"),
                        "postnotify" => Str(rows[0], "PostNotify"),
                        _ => string.Empty,
                    };
                }

                if (notifyName == string.Empty)
                {
                    Log.Debug("{NotifyType} notification not exists for the task {TaskName}", notifyType.ToUpperInvariant(), taskName);
                    return;
                }

                string notifyDef = await GetNotifyDefAsync(ctx, notifyName);
                if (notifyDef == string.Empty)
                {
                    return;
                }

                JsonObject? notifyJson = JsonNode.Parse(notifyDef) as JsonObject;
                string enableEmail = GetJsonValue(notifyJson, "notification", "enableemail").ToLowerInvariant();
                if (enableEmail == "yes" || enableEmail == "t")
                {
                    await SendMailNotifyAsync(ctx, notifyJson);
                }
                else
                {
                    PushMessageToRMQ(notifyDef);
                }
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "ASBPegRestObj/PushNotification/ Error");
            }
        }

        /// <summary>
        /// GetNotifyDef: the notification definition as {"notification":{...}}, with the
        /// recipients resolved and the e-mail text base64 encoded. The Pascal concatenated the
        /// JSON text without escaping, so a quote in any value broke it; the port serializes it
        /// (ADR 0007).
        /// </summary>
        public async Task<string> GetNotifyDefAsync(PegActionsContext ctx, string notifyName)
        {
            List<DataRow> rows = await QueryAsync($"select * from AxNotificationDef where lower(Name)={QL(notifyName)}");
            if (rows.Count == 0)
            {
                Log.Debug("GetNotifyDef/ No data found for the Notification {NotifyName}", notifyName);
                return string.Empty;
            }

            DataRow row = rows[0];
            string emailAttach = Str(row, "emailattachment");
            string emailText = Str(row, "emailtext").Trim();
            string emailBody = emailText.Length > 0 ? Convert.ToBase64String(Encoding.UTF8.GetBytes(emailText)) : string.Empty;

            string notifyTo = Str(row, "notifyto").ToLowerInvariant();
            if (notifyTo != string.Empty)
            {
                switch (notifyTo)
                {
                    case "creator":
                        notifyTo = await GetUserFromProcessAsync("AxActiveTasks", "initiator", " taskid = " + Q(ctx.GlobTaskId), string.Empty);
                        break;
                    case "sender":
                        notifyTo = await GetUserFromProcessAsync("AxActiveTasks", "fromuser", " taskid = " + Q(ctx.GlobTaskId), string.Empty);
                        break;
                    case "any user role in this process":
                        notifyTo = await GetUserFromProcessAsync("AxActiveTasks", "touser",
                            " keyvalue = " + Q(ctx.GlobKeyValue) +
                            " and (assigntorole is not null or assigntorole <> '') and (touser is not null or touser <> '')", string.Empty, true);
                        break;
                    case "all users in this process":
                        notifyTo = await GetUserFromProcessAsync("AxActiveTasks", "touser",
                            " keyvalue = " + Q(ctx.GlobKeyValue) + " and (touser is not null or touser <> '')", string.Empty, true);
                        break;
                    case "from field":
                        notifyTo = ":" + Str(row, "fromfieldname").Trim();
                        break;
                }

                if (notifyTo == string.Empty)
                {
                    notifyTo = await GetUserFromProcessAsync("AxActiveTasks", "processowner", " taskid = " + Q(ctx.GlobTaskId), string.Empty);
                }
            }

            var notification = new JsonObject
            {
                ["name"] = Str(row, "name"),
                ["formname"] = Str(row, "formname"),
                ["notifyto"] = notifyTo,
                ["emailcc"] = Str(row, "emailcc"),
                ["emailbcc"] = Str(row, "emailbcc"),
                ["enableemail"] = Str(row, "enableemail"),
                ["emailsubject"] = Str(row, "emailsubject"),
                ["emailtext"] = emailBody,
                ["emailattachment"] = emailAttach,
                ["enablesms"] = Str(row, "enablesms"),
                ["smstext"] = Str(row, "smstext"),
                ["enablewhatsapp"] = Str(row, "enablewhatsapp"),
                ["whatsapptext"] = Str(row, "whatsapptext"),
            };
            return new JsonObject { ["notification"] = notification }.ToJsonString();
        }

        /// <summary>SendMailNotify: sends the notification e-mail; errors are logged, not raised.</summary>
        public async Task<string> SendMailNotifyAsync(PegActionsContext ctx, JsonObject? notifyJson)
        {
            string result = string.Empty;
            XElement mail = await PrepareXMLForMailAsync(ctx, notifyJson);
            Log.Debug("Sending mail {Mail}", mail.ToString(SaveOptions.DisableFormatting));
            try
            {
                RequireForm(ctx, "SendMailNotify");
                result = await _messaging.SendMailAsync(ctx, mail);
                Log.Debug("Mail sent");
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "Error while sending mail");
            }

            return result;
        }

        /// <summary>
        /// PrepareXMLForMail: the &lt;root&gt; mail node (from, to, cc, bcc, subject, body and
        /// attachments) with ':field' parameters filled from the form.
        /// </summary>
        public async Task<XElement> PrepareXMLForMailAsync(PegActionsContext ctx, JsonObject? notifyJson)
        {
            var mail = new XElement("root");
            try
            {
                mail.Add(new XElement("mailfrom", await GetUserMailIDAsync(ctx, ctx.UserName)));
                mail.Add(new XElement("mailto", await GetEmailIdAsync(ctx, GetJsonValue(notifyJson, "notification", "notifyto"))));
                mail.Add(new XElement("cc", await GetEmailIdAsync(ctx, GetJsonValue(notifyJson, "notification", "emailcc"))));
                mail.Add(new XElement("bcc", await GetEmailIdAsync(ctx, GetJsonValue(notifyJson, "notification", "emailbcc"))));

                string emailBody = GetJsonValue(notifyJson, "notification", "emailtext");
                if (emailBody != string.Empty)
                {
                    byte[] decoded = Convert.FromBase64String(emailBody);
                    if (decoded.Length > 0)
                    {
                        emailBody = Encoding.UTF8.GetString(decoded);
                    }
                }

                mail.Add(new XElement("subject", FillDynamicParams(ctx, GetJsonValue(notifyJson, "notification", "emailsubject"))));
                mail.Add(new XElement("body", FillDynamicParams(ctx, emailBody)));

                string attachment = GetJsonValue(notifyJson, "notification", "emailattachment");
                if (attachment != string.Empty)
                {
                    if (attachment.Contains(','))
                    {
                        attachment = attachment.Replace(",", ";f__");
                    }
                    else if (attachment.Contains(';'))
                    {
                        attachment = attachment.Replace(";", ";f__");
                    }

                    attachment = "f__" + attachment;
                }

                mail.Add(new XElement("attach", attachment));
                mail.Add(new XElement("msoutlook", string.Empty));
                mail.Add(new XElement("edattach", attachment));
                mail.Add(new XElement("attachrenamelist", string.Empty));
            }
            catch (Exception ex)
            {
                Log.Debug(ex, "Error in PrepareXMLForMail");
            }

            return mail;
        }

        /// <summary>GetEmailId (nested in PrepareXMLForMail): user names become their e-mail ids; ':field' is kept.</summary>
        private async Task<string> GetEmailIdAsync(PegActionsContext ctx, string mailTo)
        {
            if (mailTo == string.Empty)
            {
                return string.Empty;
            }

            if (mailTo.Trim().StartsWith(':'))
            {
                return mailTo;
            }

            var addresses = new List<string>();
            int idx = 1;
            string item = GetNthString(mailTo, idx);
            while (item != string.Empty)
            {
                addresses.Add(EmailPattern.IsMatch(item) ? item : await GetUserMailIDAsync(ctx, item));
                idx++;
                item = GetNthString(mailTo, idx);
            }

            return string.Join(",", addresses);
        }

        /// <summary>
        /// GetUserMailID: the user's e-mail id; also sets the mail sender credentials when the
        /// user has an e-mail password. The Pascal added the EmailPassword column to axusers
        /// when it was missing; the port reads it only when present and never alters the
        /// schema (ADR 0001).
        /// </summary>
        public async Task<string> GetUserMailIDAsync(PegActionsContext ctx, string userName)
        {
            List<DataRow> rows = await QueryAsync("select * from Axusers where username = " + Q(userName));
            string email = string.Empty;
            if (rows.Count > 0)
            {
                email = Str(rows[0], "Email");
                ctx.MailFrom = email;
                string password = rows[0].Table.Columns.Contains("EmailPassword") ? Str(rows[0], "EmailPassword") : string.Empty;
                if (ctx.MailFrom != string.Empty && password != string.Empty)
                {
                    ctx.MailUserId = ctx.MailFrom;
                    ctx.MailPassword = password;
                }
            }

            return email.Trim();
        }
    }
}
