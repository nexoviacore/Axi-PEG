using System.Threading.Tasks;
using System.Xml.Linq;
using Serilog;

namespace AxPeg.Services.Peg.Actions
{
    /// <summary>
    /// The delivery side of TAxPEGActions notifications: TPublishToRMQ.PublishMessage
    /// (uPublishToRMQ.pas) and TXSMTP.SendMail (uXSMTP.pas, replaced by a queue to AxMessageHub).
    /// Neither unit was part of the provided legacy sources. No outbox and no retries (ADR 0011).
    /// </summary>
    public interface IPegActionsMessaging
    {
        /// <summary>TPublishToRMQ.Create(Sdef) with the notification fields, then PublishMessage.</summary>
        Task PublishMessageAsync(PegActionsContext context, PegNotification notification);

        /// <summary>
        /// TXSMTP.SendMail(mail) through the mail queue. Returns 'Success' when queued, or '' when it
        /// was not (logged, not raised).
        /// </summary>
        Task<string> SendMailAsync(PegActionsContext context, XElement mail);

        /// <summary>Whether mail delivery is configured.</summary>
        bool MailEnabled { get; }

        /// <summary>The notification template of the task's definition; '' when none is set.</summary>
        Task<string> NotificationTemplateAsync(PegNotification notification);
    }

    public sealed class PendingPegActionsMessaging : IPegActionsMessaging
    {
        public Task PublishMessageAsync(PegActionsContext context, PegNotification notification)
        {
            Log.Warning("PEG notification for task {TaskId} not published: uPublishToRMQ.pas is not available to migrate.", notification.TaskId);
            return Task.CompletedTask;
        }

        public Task<string> SendMailAsync(PegActionsContext context, XElement mail)
        {
            Log.Warning("PEG mail notification not sent: no mail delivery in this stub.");
            return Task.FromResult(string.Empty);
        }

        public bool MailEnabled => false;

        public Task<string> NotificationTemplateAsync(PegNotification notification) => Task.FromResult(string.Empty);
    }
}
