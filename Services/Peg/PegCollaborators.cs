using System.Threading.Tasks;

namespace AxPeg.Services.Peg
{
    /// <summary>
    /// The TAxPEGActions calls that TAxPEG makes (uAxPEGActions.pas).
    /// The real implementation arrives with the uAxPEGActions migration.
    /// </summary>
    public interface IPegTaskActions
    {
        Task DoAutoForwardForSameUserAsync(PegContext context, string taskId);
        Task CallPEGApproveUsingTaskIdAsync(PegContext context, string taskId);
        Task DoAutoApprovalForOrphanTasksAsync(PegContext context, string transId, string taskId, string processName, string taskName, string keyField, string keyValue);

        /// <summary>Sends the template mails held during the transaction; the caller calls it after its commit.</summary>
        Task SendHeldMailsAsync(PegContext context);
    }

    /// <summary>
    /// TPublishToRMQ (uPublishToRMQ.pas) as TAxPEG uses it; implemented by
    /// <see cref="Actions.PublishToRMQ"/> over ARM's ARMPushToQueue.
    /// </summary>
    public interface IPegNotificationPublisher
    {
        Task PublishMessageAsync(PegContext context, PegNotification notification);
        Task PushSaveDataAsync(PegContext context, string queueName, string apiPayload, string rmqApiUrl, string scriptsApiUrl);
    }
}
