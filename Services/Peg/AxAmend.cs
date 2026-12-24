using System;
using System.Threading.Tasks;
using AxPeg.Lib.Interfaces;
using AxPeg.Repositories.Interfaces;
using AxPeg.Services.Peg.Actions;
using Serilog;

namespace AxPeg.Services.Peg
{
    /// <summary>
    /// TAxAmend (uAxAmend.pas): keeps an amendment of a saved transaction in AxAmend until it is
    /// approved. SaveAmend writes the edited field values (old and new), the parser variables and
    /// the record id list of the save; AcceptAmend reads the latest amendment of the record back
    /// into the loaded form and saves it; DiscardAmend keeps the amendment (the Pascal returns
    /// before deleting).
    /// </summary>
    /// <remarks>
    /// The Pascal object held its host's objects and its lists as fields; here they live in an
    /// <see cref="AxAmendContext"/> per call (ADR 0004). The SQL runs on the caller's connection
    /// and transaction.
    /// </remarks>
    public sealed partial class AxAmend : PegSqlBase, IPegAmendmentStore, IPegAmendRuntime
    {
        /// <summary>EndStr: ends each entry of the stored lists.</summary>
        private const string EndStr = "$$";

        private const string Table = "AxAmend";

        public AxAmend(IAxPegRepository db, IAxRuntime runtime)
            : base(db, runtime)
        {
        }

        /// <summary>
        /// TAxAmend.SaveAmend, as TAxPEG.SaveAmend called it: the store data, parser and
        /// deleted-rows node come from <paramref name="pegContext"/>. Nothing is stored when the
        /// store data is not assigned. Errors are raised.
        /// </summary>
        public async Task SaveAmendAsync(PegContext pegContext)
        {
            Log.Debug("AxAmend/SaveAmend starts...");
            var ctx = new AxAmendContext
            {
                FormDataStore = pegContext.FormDataStoreObject,
                ParserVarList = pegContext.GetParserVarList,
                ParserGetVarValue = pegContext.GetParserVarValue,
                DelRowsNode = pegContext.DelRowsNode,
                UserName = pegContext.UserName,
                SessionId = pegContext.SessionId,
            };

            if (ctx.FormDataStore == null)
            {
                Log.Debug("AxAmend/SaveAmend StoreData not assigned.");
                return;
            }

            // Use draft logic to store Amend data
            StoreFieldList(ctx);
            StoreParserList(ctx);
            StoreOtherLists(ctx);
            await PushDataIntoAxAmendAsync(ctx);
            Log.Debug("AxAmend/SaveAmend ends.");
        }

        /// <summary>
        /// AcceptAmend, as TAxPEGActions.AcceptAmend and TASBPegObj.AcceptAmend called it:
        /// restores the latest amendment of the loaded record into the form, then calls
        /// <paramref name="callValidateAndSave"/>. Errors are logged and raised.
        /// </summary>
        public async Task AcceptAmendAsync(PegStructInfo? structInfo, IPegFormSession form, Func<Task<string>> callValidateAndSave, bool copyStructFlags = false)
        {
            try
            {
                if (form is not IAxAmendFormSession dbCall)
                {
                    throw new NotSupportedException("AcceptAmend: the form runtime does not give access to its store data and parser (dbCall).");
                }

                // TASBPegObj.AcceptAmend copies the form definition's PEG flags to the store data first.
                if (copyStructFlags && structInfo != null)
                {
                    dbCall.Store.StructDef.IsPegAttached = structInfo.IsPegAttached;
                    dbCall.Store.StructDef.IsAmendmentEnabled = structInfo.IsAmendmentEnabled;
                }

                var ctx = new AxAmendContext
                {
                    FormDataStore = dbCall.Store,
                    DBCall = dbCall,
                    ParserVarList = dbCall.ParserVariables,
                    ParserGetVarValue = dbCall.GetVarValue,
                    ParserRegisterVar = dbCall.RegisterVar,
                    CallValidateAndSave = callValidateAndSave,
                    UserName = dbCall.Store.UserName,
                };

                await AcceptAmendCoreAsync(ctx);
            }
            catch (Exception e)
            {
                Log.Debug("AxPEGActions/AcceptAmend/ Error : {Message}", e.Message);
                throw;
            }
        }

        /// <summary>TAxAmend.AcceptAmend.</summary>
        private async Task AcceptAmendCoreAsync(AxAmendContext ctx)
        {
            Log.Debug("AxAmend/AcceptAmend starts...");
            if (ctx.FormDataStore == null)
            {
                Log.Debug("AxAmend/AcceptAmend StoreData not assigned.");
                return;
            }

            await ReStoreDataAsync(ctx);
            if (ctx.CallValidateAndSave != null)
            {
                await ctx.CallValidateAndSave();
            }
            else
            {
                throw new InvalidOperationException("AxAmend/AcceptAmend CallValidateAndSave not Assigned.");
            }

            Log.Debug("AxAmend/AcceptAmend ends.");
        }

        /// <summary>
        /// TAxAmend.DiscardAmend: returns at once ("As of now commenting discard to keep all
        /// amend data"), so the amendment rows stay in AxAmend. DiscardAmendDataAsync is ported
        /// but, as in the Pascal, not reached.
        /// </summary>
        public Task DiscardAmendAsync(PegStructInfo? structInfo, IPegFormSession form)
        {
            Log.Debug("AxAmend/DiscardAmend starts...");
            return Task.CompletedTask;
        }
    }
}
