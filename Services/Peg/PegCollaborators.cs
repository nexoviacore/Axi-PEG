using System.Threading.Tasks;
using Serilog;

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
    }

    /// <summary>
    /// TPublishToRMQ (uPublishToRMQ.pas). That unit was not part of the provided legacy
    /// sources, so its message format cannot be ported yet.
    /// </summary>
    public interface IPegNotificationPublisher
    {
        Task PublishMessageAsync(PegContext context, PegNotification notification);
        Task PushSaveDataAsync(PegContext context, string queueName, string apiPayload, string rmqApiUrl, string scriptsApiUrl);
    }

    public sealed class PendingPegTaskActions : IPegTaskActions
    {
        public Task DoAutoForwardForSameUserAsync(PegContext context, string taskId)
        {
            Log.Warning("PEG DoAutoForwardForSameUser for task {TaskId} skipped: uAxPEGActions is not migrated yet.", taskId);
            return Task.CompletedTask;
        }

        public Task CallPEGApproveUsingTaskIdAsync(PegContext context, string taskId)
        {
            Log.Warning("PEG CallPEGApproveUsingTaskId for task {TaskId} skipped: uAxPEGActions is not migrated yet.", taskId);
            return Task.CompletedTask;
        }

        public Task DoAutoApprovalForOrphanTasksAsync(PegContext context, string transId, string taskId, string processName, string taskName, string keyField, string keyValue)
        {
            Log.Warning("PEG DoAutoApprovalForOrphanTasks for task {TaskId} skipped: uAxPEGActions is not migrated yet.", taskId);
            return Task.CompletedTask;
        }
    }

    public sealed class PendingPegNotificationPublisher : IPegNotificationPublisher
    {
        public Task PublishMessageAsync(PegContext context, PegNotification notification)
        {
            Log.Warning("PEG notification for task {TaskId} not published: uPublishToRMQ.pas is not available to migrate.", notification.TaskId);
            return Task.CompletedTask;
        }

        public Task PushSaveDataAsync(PegContext context, string queueName, string apiPayload, string rmqApiUrl, string scriptsApiUrl)
        {
            Log.Warning("PEG save data for queue {QueueName} not pushed: uPublishToRMQ.pas is not available to migrate.", queueName);
            return Task.CompletedTask;
        }
    }
}
