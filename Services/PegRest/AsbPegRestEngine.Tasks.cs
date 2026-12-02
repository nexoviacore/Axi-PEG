using System;
using System.Threading.Tasks;
using AxPeg.Services.Peg.Actions;
using Serilog;

namespace AxPeg.Services.PegRest
{
    /// <summary>
    /// Task creation and navigation of TASBPegObj. Its copies of the task routines run on
    /// <see cref="AxPegActionsEngine"/> with <see cref="PegActionsContext.AsbRestCopy"/> set,
    /// which selects the TASBPegObj variants where they differ. The two routines below are the
    /// ones TASBPegObj delegated to a new TAxPEGActions object.
    /// </summary>
    public sealed partial class AsbPegRestEngine
    {
        /// <summary>
        /// TASBPegObj.DoAutoForwardForSameUser: TAxPEGActions.DoAutoForwardForSameUser on a new
        /// actions object (TransType := pTransid, the REST object's ASBDataObj). Errors are logged.
        /// </summary>
        public async Task DoAutoForwardForSameUserAsync(PegRestContext rctx, string transId, string taskId)
        {
            Log.Debug("DoAutoForwardForSameUser starts...");
            try
            {
                PegActionsContext actions = AxPegActionsEngine.ChildContext(rctx.Actions, transId, rctx.Actions.HostFormSession);
                await _actions.DoAutoForwardForSameUserAsync(actions, taskId);
            }
            catch (Exception e)
            {
                Log.Debug("Error in DoAutoForwardForSameUser {Message}", e.Message);
            }

            Log.Debug("DoAutoForwardForSameUser ends.");
        }

        /// <summary>
        /// TASBPegObj.DoAutoApprovalForOrphanTasks: TAxPEGActions.DoAutoApprovalForOrphanTasks on a
        /// new actions object. The task insert calls it through the same child context.
        /// </summary>
        public async Task DoAutoApprovalForOrphanTasksAsync(PegRestContext rctx, string transId, string taskId, string processName,
            string taskName, string keyField, string keyValue)
        {
            Log.Debug("DoAutoApprovalForOrphanTasks starts...");
            try
            {
                PegActionsContext actions = AxPegActionsEngine.ChildContext(rctx.Actions, transId, rctx.Actions.HostFormSession);
                await _actions.DoAutoApprovalForOrphanTasksAsync(actions, transId, taskId, processName, taskName, keyField, keyValue);
            }
            catch (Exception e)
            {
                Log.Debug("Error in DoAutoApprovalForOrphanTasks {Message}", e.Message);
            }

            Log.Debug("DoAutoApprovalForOrphanTasks ends.");
        }
    }
}
