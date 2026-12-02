using System.Threading.Tasks;
using System.Xml.Linq;
using Serilog;

namespace AxPeg.Services.Peg.Actions
{
    /// <summary>
    /// The delivery side of TAxPEGActions notifications: TPublishToRMQ.PublishMessage
    /// (uPublishToRMQ.pas) and TXSMTP.SendMail (uXSMTP.pas). Neither unit was part of the
    /// provided legacy sources, so their message formats cannot be ported yet. Delivery
    /// behavior stays as it was: no outbox and no retries (ADR 0011).
    /// </summary>
    public interface IPegActionsMessaging
    {
        /// <summary>TPublishToRMQ.Create(Sdef) with the notification fields, then PublishMessage.</summary>
        Task PublishMessageAsync(PegActionsContext context, PegNotification notification);

        /// <summary>
        /// AxProvider.SetMailVars(mail) and TXSMTP.SendMail(mail) for the loaded form
        /// (attachments printed through TPrintDocs). Returns the SendMail result.
        /// </summary>
        Task<string> SendMailAsync(PegActionsContext context, XElement mail);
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
            Log.Warning("PEG mail notification not sent: uXSMTP.pas is not available to migrate.");
            return Task.FromResult(string.Empty);
        }
    }
}
