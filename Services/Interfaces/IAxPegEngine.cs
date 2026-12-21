using System.Threading.Tasks;
using AxPeg.Services.Peg;

namespace AxPeg.Services.Interfaces
{
    /// <summary>
    /// The public surface of TAxPEG (uAxPEG 1.pas). Every call runs on a connection
    /// and transaction the caller has already opened, as TAxPEG ran inside the
    /// TStoreData save transaction.
    /// </summary>
    public interface IAxPegEngine
    {
        /// <summary>CheckAxProcessDef: starts or advances PEG for the saved transaction.</summary>
        Task CheckAxProcessDefAsync(PegContext context);

        /// <summary>CancelPEGActiveTasks: marks the open tasks of the record as cancelled.</summary>
        Task CancelPEGActiveTasksAsync(PegContext context);

        /// <summary>IsPegActiveTaskExists.</summary>
        Task<bool> IsPegActiveTaskExistsAsync(PegContext context, string keyField = "");

        /// <summary>PushMessagesToRMQ: publishes the queued notifications.</summary>
        Task PushMessagesToRMQAsync(PegContext context);

        /// <summary>PushSaveDataToQueue.</summary>
        Task PushSaveDataToQueueAsync(PegContext context, string queueName, string apiPayload);

        /// <summary>CallPEGApproveUsingTaskId.</summary>
        Task CallPEGApproveUsingTaskIdAsync(PegContext context, string taskId);

        /// <summary>IsPegTaskInitiated: sets and returns context.AxPegReadOnlyTrans and appends the PEG status to context.AxPegStatus.</summary>
        Task<bool> IsPegTaskInitiatedAsync(PegContext context);

        /// <summary>HasPegActiveTasks: a returned/recalled make task is open for the user, or the process was withdrawn.</summary>
        Task<bool> HasPegActiveTasksAsync(PegContext context);

        /// <summary>SaveAmend: stores the amendment and starts its approval process.</summary>
        Task SaveAmendAsync(PegContext context);

        /// <summary>FetchAmendForLoadData: sets context.AxPegReadOnlyTrans and context.AxPegStatus for an amendment.</summary>
        Task FetchAmendForLoadDataAsync(PegContext context);

        /// <summary>CanInitiate route: CanInitiatePEG on its own connection and transaction.</summary>
        Task<bool> CanInitiateAsync(string appName, string processName, string taskName, string indexNo, string keyValue);

        /// <summary>IsV2Process route: IsPEGV2Process, matched on the process name.</summary>
        Task<bool> IsPEGV2ProcessAsync(string appName, string processName);

        /// <summary>GetNickName.</summary>
        Task<string> GetNickNameAsync(PegContext context, string userName);
    }
}
