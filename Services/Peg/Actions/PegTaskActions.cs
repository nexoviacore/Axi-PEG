using System.Threading.Tasks;

namespace AxPeg.Services.Peg.Actions
{
    /// <summary>
    /// The TAxPEGActions calls TAxPEG makes, on the ported actions engine. Each call builds a
    /// fresh actions context the way TAxPEG configured a new TAxPEGActions instance before it
    /// (uAxPEG 1.pas: DoAutoApprovalForOrphanTasks, DoAutoForwardForSameUser,
    /// CallPEGApproveUsingTaskId).
    /// </summary>
    public sealed class PegTaskActions : IPegTaskActions
    {
        private readonly AxPegActionsEngine _engine;

        public PegTaskActions(AxPegActionsEngine engine)
        {
            _engine = engine;
        }

        public Task DoAutoApprovalForOrphanTasksAsync(PegContext context, string transId, string taskId, string processName,
            string taskName, string keyField, string keyValue)
        {
            // TransType := pTransid; Object_ASBDataObj := Object_ASBDataObj; amendment flags left at their defaults.
            PegActionsContext actions = CreateContext(context, transId, context.HostFormSession);
            return _engine.DoAutoApprovalForOrphanTasksAsync(actions, transId, taskId, processName, taskName, keyField, keyValue);
        }

        public Task DoAutoForwardForSameUserAsync(PegContext context, string taskId)
        {
            // Object_ASBDataObj := nil, so the actions open their own form runtime.
            PegActionsContext actions = CreateContext(context, context.TransType, hostFormSession: null);
            actions.IsAmendment = context.IsAmendment;
            actions.IsPEGAttached = context.PEGAttachedForActions;
            return _engine.DoAutoForwardForSameUserAsync(actions, taskId);
        }

        public Task CallPEGApproveUsingTaskIdAsync(PegContext context, string taskId)
        {
            // With auto approval the previous and current level transids may differ, so the
            // Pascal recreated the form runtime (Object_ASBDataObj := nil).
            PegActionsContext actions = CreateContext(context, context.TransType, context.AutoApproval ? null : context.HostFormSession);
            actions.IsAmendment = context.IsAmendment;
            actions.IsPEGAttached = context.PEGAttachedForActions;
            actions.AutoApproval = context.AutoApproval;
            actions.IsPEGApprovalOnSave = context.IsPEGApprovalOnSave;
            return _engine.CallPEGApproveUsingTaskIdAsync(actions, taskId);
        }

        public Task SendHeldMailsAsync(PegContext context) =>
            _engine.SendHeldMailsAsync(CreateContext(context, context.TransType, hostFormSession: null));

        private static PegActionsContext CreateContext(PegContext context, string transType, IPegFormSession? hostFormSession) => new()
        {
            SessionUserName = context.UserName,
            AppName = context.AppName,
            TransType = transType,
            HostFormSession = hostFormSession,
            ShortDateFormat = context.ShortDateFormat,
            LongTimeFormat = context.LongTimeFormat,
            MailOutbox = context.MailOutbox,
        };
    }
}
