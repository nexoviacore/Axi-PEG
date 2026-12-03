using System;
using System.Threading.Tasks;

namespace AxPeg.Services.Peg.Actions
{
    /// <summary>
    /// TAxAmend (uAxAmend.pas, ported as <see cref="AxPeg.Services.Peg.AxAmend"/>): accepts or
    /// discards the pending amendment of the record loaded in a form session. The Pascal built it
    /// from Sdef and handed it the session's store data and parser.
    /// </summary>
    public interface IPegAmendRuntime
    {
        /// <summary>
        /// TAxAmend.AcceptAmend. <paramref name="callValidateAndSave"/> is the
        /// TAxPEGActions.CallValidateAndSave callback the Pascal assigned before the call.
        /// </summary>
        /// <param name="copyStructFlags">
        /// TASBPegObj.AcceptAmend first copied Sdef.isPegAttached and IsAmendmentEnabled to the
        /// session's store data definition; TAxPEGActions did not.
        /// </param>
        Task AcceptAmendAsync(PegStructInfo? structInfo, IPegFormSession form, Func<Task<string>> callValidateAndSave, bool copyStructFlags = false);

        /// <summary>TAxAmend.DiscardAmend.</summary>
        Task DiscardAmendAsync(PegStructInfo? structInfo, IPegFormSession form);
    }

    /// <summary>
    /// Refuses, so an amendment workflow never reports success without applying or discarding
    /// the amendment. No longer registered (kept for the tests).
    /// </summary>
    public sealed class PendingPegAmendRuntime : IPegAmendRuntime
    {
        private const string Message = "The Axpert amendment runtime (uAxAmend: TAxAmend) has not been migrated.";

        public Task AcceptAmendAsync(PegStructInfo? structInfo, IPegFormSession form, Func<Task<string>> callValidateAndSave, bool copyStructFlags = false) =>
            throw new NotSupportedException(Message);

        public Task DiscardAmendAsync(PegStructInfo? structInfo, IPegFormSession form) =>
            throw new NotSupportedException(Message);
    }
}
