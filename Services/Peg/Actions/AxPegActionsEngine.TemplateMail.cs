using System;
using System.Collections.Generic;
using System.Data;
using System.Linq;
using System.Threading.Tasks;
using System.Xml.Linq;
using Serilog;
using static AxPeg.Services.Peg.PegLegacy;

namespace AxPeg.Services.Peg.Actions
{
    /// <summary>The template mails of one request, held while its transaction is open.</summary>
    public sealed class PegMailOutbox
    {
        /// <summary>Notifications already mailed: a bulk approval publishes the earlier ones again, as in the Pascal.</summary>
        public HashSet<PegNotification> Mailed { get; } = new();

        public List<XElement> Held { get; } = new();

        /// <summary>The commit failed, so nothing more is mailed.</summary>
        public bool Closed { get; set; }
    }

    // E-mail of the notification templates (axprocessdefv2.TaskNotification, PostNotify, ...).
    public sealed partial class AxPegActionsEngine
    {
        /// <summary>
        /// Mails the notification's template (AxNotificationDef) when its enableemail is on.
        /// Intentional parity deviation: the Pascal only queued the notification and left the mail
        /// to Axpert's scripts service, which AxMessageHub replaces for AxPeg. The mail is
        /// prepared where the notification is published, while the form holds its record. Inside a
        /// transaction it is held for <see cref="SendHeldMailsAsync"/>. A failure never fails the action.
        /// </summary>
        public async Task SendTemplateMailAsync(PegActionsContext ctx, PegNotification n)
        {
            try
            {
                if (!_messaging.MailEnabled || ctx.MailOutbox.Closed || !ctx.MailOutbox.Mailed.Add(n))
                {
                    return;
                }

                string template = await _messaging.NotificationTemplateAsync(n);
                if (string.IsNullOrEmpty(template))
                {
                    return;
                }

                List<DataRow> rows = await QueryAsync($"select * from AxNotificationDef where lower(Name)={QL(template)}");
                if (rows.Count == 0)
                {
                    Log.Warning("PEG mail for task {TaskId} not sent: template {Template} not found.", n.TaskId, template);
                    return;
                }

                DataRow row = rows[0];
                if (Column(row, "enableemail").ToLowerInvariant() is not ("yes" or "t"))
                {
                    return;
                }

                XElement mail = await PrepareTemplateMailAsync(ctx, row, n);
                if (_db.InTransaction)
                {
                    ctx.MailOutbox.Held.Add(mail);
                }
                else
                {
                    await _messaging.SendMailAsync(ctx, mail);
                }
            }
            catch (Exception ex)
            {
                Log.Warning(ex, "PEG mail for task {TaskId} failed", n.TaskId);
            }
        }

        /// <summary>Sends the mails held during the transaction; called after its commit.</summary>
        public async Task SendHeldMailsAsync(PegActionsContext ctx)
        {
            List<XElement> mails = ctx.MailOutbox.Held.ToList();
            ctx.MailOutbox.Held.Clear();
            foreach (XElement mail in mails)
            {
                try
                {
                    await _messaging.SendMailAsync(ctx, mail);
                }
                catch (Exception ex)
                {
                    Log.Warning(ex, "PEG mail failed");
                }
            }
        }

        /// <summary>The mail node of a template, with ':field' parameters filled from the form.</summary>
        private async Task<XElement> PrepareTemplateMailAsync(PegActionsContext ctx, DataRow row, PegNotification n)
        {
            List<DataRow> task = await QueryAsync($"select initiator, fromuser from AxActiveTasks where taskid = {Q(n.TaskId)}");
            string initiator = Str(task, "initiator");
            string sender = Str(task, "fromuser");

            return new XElement("root",
                new XElement("mailto", await TemplateRecipientsAsync(ctx, row, string.Empty, initiator, sender)),
                new XElement("cc", await TemplateRecipientsAsync(ctx, row, "_cc", initiator, sender)),
                new XElement("bcc", await TemplateRecipientsAsync(ctx, row, "_bcc", initiator, sender)),
                new XElement("subject", FillDynamicParams(ctx, Column(row, "emailsubject"))),
                new XElement("body", FillDynamicParams(ctx, Column(row, "emailtext"))),
                new XElement("attach", Column(row, "emailattachment")));
        }

        /// <summary>The addresses of notifyto, notifyto_cc or notifyto_bcc (a comma-separated list of kinds).</summary>
        private async Task<string> TemplateRecipientsAsync(PegActionsContext ctx, DataRow row, string suffix, string initiator, string sender)
        {
            var addresses = new List<string>();
            foreach (string kind in SplitList(Column(row, "notifyto" + suffix)))
            {
                string users;
                switch (kind.ToLowerInvariant())
                {
                    case "initiator":
                    case "creator":
                        users = initiator;
                        break;
                    case "sender":
                        users = sender;
                        break;
                    case "reporting manager":
                        users = initiator == string.Empty ? string.Empty : await GetReportingManagerAsync(initiator);
                        break;
                    case "from field":
                        users = string.Join(",", SplitList(Column(row, "fromfieldname" + suffix)).Select(field => GetValue(ctx, field)));
                        break;
                    case "others":
                        users = Column(row, "emailaddr" + suffix);
                        break;
                    default:
                        Log.Warning("PEG mail template {Template}: recipient kind '{Kind}' is not supported.", Column(row, "name"), kind);
                        continue;
                }

                foreach (string user in SplitList(users))
                {
                    string address = EmailPattern.IsMatch(user) ? user : await UserEmailAsync(user);
                    if (address != string.Empty)
                    {
                        addresses.Add(address);
                    }
                    else
                    {
                        Log.Warning("PEG mail template {Template}: no e-mail address for user {User}.", Column(row, "name"), user);
                    }
                }
            }

            return string.Join(",", addresses);
        }

        /// <summary>axusers.email, without the sender side effects of <see cref="GetUserMailIDAsync"/>.</summary>
        private async Task<string> UserEmailAsync(string userName) =>
            Str(await QueryAsync($"select email from axusers where lower(username)={QL(userName)}"), "email").Trim();

        private static IEnumerable<string> SplitList(string value) =>
            value.Split(new[] { ',', ';' }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        /// <summary>A template column; '' when this schema does not have it.</summary>
        private static string Column(DataRow row, string name) => row.Table.Columns.Contains(name) ? Str(row, name).Trim() : string.Empty;
    }
}
