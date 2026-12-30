using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using System.Xml.Linq;
using AxPeg.Services.Interfaces;

namespace AxPeg.Services.Peg.Actions
{
    /// <summary>
    /// The Axpert form runtime the actions drive (TASBDataObj, TDbCall, TStoreData, TProfitEval,
    /// TStructDef). That runtime is the uStoredata 2.pas migration; until it exists the default
    /// implementation refuses, so an action never records a status without saving the form data
    /// it was given.
    /// </summary>
    public interface IPegFormRuntime
    {
        // Each call takes the action context: the Axpert session the Pascal runtime held
        // (application, user, the request's globalvars) travels with the request (ADR 0004).

        /// <summary>TstructDef.Create(AxProvider, transid, '', '').</summary>
        Task<PegStructInfo> LoadStructAsync(PegActionsContext ctx, string transId);

        /// <summary>ASBDataObj.CreateAndSetDbCall(transid, '') + CreateMapObjects.</summary>
        Task<IPegFormSession> CreateSessionAsync(PegActionsContext ctx, string transId);

        /// <summary>ASBDataObj.CheckForAccess(transid): the user's access to the form ('' when unchecked, 'e' or 'd' may save).</summary>
        Task<string> CheckForAccessAsync(PegActionsContext ctx, string transId);
    }

    /// <summary>One TDbCall: a loaded transaction with its parser and store data.</summary>
    public interface IPegFormSession
    {
        /// <summary>dbCall.Transid.</summary>
        string TransId { get; }

        /// <summary>dbCall.storedata.TransType.</summary>
        string StoreTransType { get; }

        /// <summary>dbCall.storedata.LastSavedRecordId.</summary>
        double LastSavedRecordId { get; }

        /// <summary>dbCall.Parser is assigned.</summary>
        bool HasParser { get; }

        /// <summary>dbCall.Parser.Evaluate(expr); dbCall.Parser.Value.</summary>
        string Evaluate(string expression);

        /// <summary>dbCall.Parser.GetVarValue(name).</summary>
        string GetVarValue(string name);

        /// <summary>dbCall.Parser.RegisterVar(name, type, value).</summary>
        void RegisterVar(string name, char type, string value);

        /// <summary>dbCall.storedata.GetFieldValue(name, rowNo).</summary>
        string GetFieldValue(string fieldName, int rowNo);

        /// <summary>dbCall.LoadData(recordId).</summary>
        Task LoadDataAsync(double recordId);

        /// <summary>
        /// ASBDataObj.XMLDoc := xml; CreateActionObj(transid, 'tstructs'), then, when
        /// <paramref name="submitClientValues"/>, RemoveDeletedWebRowsFromStoreDate and
        /// SubmitClientValuesToSDForPEG.
        /// </summary>
        Task SubmitAsync(XDocument transactionXml, bool submitClientValues);

        /// <summary>
        /// CallValidateAndSave: validates and saves the store data with PEG and amendment
        /// re-initiation suppressed (unless <paramref name="initPEG"/>), and returns ASBDataObj.GetJSON.
        /// Joins an open transaction; without one the save gets its own.
        /// </summary>
        Task<string> ValidateAndSaveAsync(bool initPEG, bool splitResult);

        /// <summary>
        /// TASBPegObj.CallValidateAndSave: like <see cref="ValidateAndSaveAsync"/>, but it always
        /// starts and commits its own transaction. A failed save is rolled back (ADR 0007). With
        /// <paramref name="callFromAcceptAmend"/> (the final approval of an amendment) the store
        /// data gets bCallFromAcceptAmend and PEG initiation stays on; otherwise PEG is not initiated.
        /// </summary>
        Task<string> ValidateAndSaveInOwnTransactionAsync(bool callFromAcceptAmend, bool splitResult);
    }

    /// <summary>What starting PEG for a saved record did (AxPegInitiate's pegstatus).</summary>
    public enum PegStartStatus
    {
        /// <summary>The form has no process, its conditions do not apply, or the edit does not resume one.</summary>
        NotApplicable,
        Started,
        Resumed,
        AlreadyStarted,

        /// <summary>Axp_ProcessHold holds the process.</summary>
        OnHold,
    }

    /// <summary>The form session of AxPegInitiate: starts PEG for a record another service saved.</summary>
    public interface IPegStartSession
    {
        /// <summary>The engine state of the start: its queued notifications and swallowed error. Null when the engine did not run.</summary>
        PegContext? PegContext { get; }

        /// <summary>
        /// Loads the saved record and runs CheckAxProcessDef on it as the end of StoreTrans would,
        /// on the caller's transaction.
        /// </summary>
        /// <param name="newRecord">The save created the record; false for an edit.</param>
        Task<PegStartStatus> StartPegAsync(IAxPegEngine peg, string appName, double recordId, bool newRecord);
    }

    /// <summary>The form session of AxPegSaveAmend: holds an edit as an amendment instead of saving it.</summary>
    public interface IPegAmendSession
    {
        /// <summary>The engine state of the hold: its queued notifications and swallowed error. Null when the engine did not run.</summary>
        PegContext? PegContext { get; }

        /// <summary>
        /// Loads and locks the saved record, applies and validates <paramref name="submitData"/>
        /// (dc, row, field) and runs SaveAmend, on the caller's transaction. The record itself is
        /// never written. An edit that cannot be held is raised.
        /// </summary>
        Task HoldEditAsync(IAxPegEngine peg, string appName, double recordId,
            Dictionary<string, Dictionary<string, Dictionary<string, string>>> submitData);
    }

    /// <summary>The form session of AxPegLoadStatus: reads the PEG and amendment state of a saved record.</summary>
    public interface IPegLoadStatusSession
    {
        /// <summary>Loads the record and works out its state, as the end of LoadTrans does. Writes nothing.</summary>
        /// <returns>gf.sAxPegStatus and gf.bAxPegReadOnlyTrans.</returns>
        Task<(string Status, bool ReadOnly)> LoadPegStatusAsync(IAxPegEngine peg, string appName, double recordId);
    }

    public sealed class PendingPegFormRuntime : IPegFormRuntime
    {
        private const string Message = "The Axpert form runtime (uStoredata 2.pas: TASBDataObj/TDbCall/TStructDef) has not been migrated.";

        public Task<PegStructInfo> LoadStructAsync(PegActionsContext ctx, string transId) => throw new NotSupportedException(Message);

        public Task<IPegFormSession> CreateSessionAsync(PegActionsContext ctx, string transId) => throw new NotSupportedException(Message);
        public Task<string> CheckForAccessAsync(PegActionsContext ctx, string transId) => throw new NotSupportedException(Message);
    }
}
