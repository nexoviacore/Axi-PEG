using System;
using System.Collections.Generic;
using System.Data;
using System.Threading.Tasks;
using Serilog;
using static AxPeg.Services.Peg.PegLegacy;

namespace AxPeg.Services.Peg
{
    // Entry points for the CanInitiate and IsV2Process routes. Unlike the rest of the engine,
    // these own the connection and transaction, since no TStoreData save surrounds them.
    public sealed partial class AxPegEngine
    {
        /// <summary>
        /// CanInitiate route: TAxPEG.CanInitiatePEG on its own connection and transaction.
        /// Opens the missing make tasks of the same index and reports whether all of them are done.
        /// </summary>
        public async Task<bool> CanInitiateAsync(string appName, string processName, string taskName, string indexNo, string keyValue)
        {
            bool inTransaction = false;
            try
            {
                await _db.OpenConnectionAsync(appName);
                await _db.BeginTransactionAsync();
                inTransaction = true;

                var ctx = new PegContext { AppName = appName, PEGGlobalKeyValue = keyValue ?? string.Empty };
                bool canInitiate = await CanInitiatePEGAsync(ctx, processName ?? string.Empty, taskName ?? string.Empty, indexNo ?? string.Empty, keyValue ?? string.Empty);

                inTransaction = false;
                await _db.CommitTransactionAsync();
                await _actions.SendHeldMailsAsync(ctx);
                return canInitiate;
            }
            catch (Exception ex)
            {
                if (inTransaction)
                {
                    try { await _db.RollbackTransactionAsync(); }
                    catch (Exception rollbackEx) { Log.Warning(rollbackEx, "CanInitiate/rollback failed"); }
                }

                Log.Error(ex, "CanInitiate/Error for process {ProcessName}, task {TaskName}", processName, taskName);
                return false;
            }
            finally
            {
                await _db.CloseConnectionAsync();
            }
        }

        /// <summary>
        /// IsV2Process route: TASBPegObj.IsPEGV2Process (CheckAxProcessDef(transid, 'v2')), matched
        /// on the process name because the route has no transid. The schema has no V1/V2 flag, so
        /// a process is V2 when it has an active axprocessdefv2 row.
        /// </summary>
        public async Task<bool> IsPEGV2ProcessAsync(string appName, string processName)
        {
            try
            {
                await _db.OpenConnectionAsync(appName);
                List<DataRow> rows = await QueryAsync(
                    $"select count(*) from axprocessdefv2 where lower(processname)={QL(processName ?? string.Empty)} and lower(active)='t'");
                return rows.Count > 0 && Convert.ToInt32(rows[0][0]) > 0;
            }
            catch (Exception ex)
            {
                Log.Error(ex, "IsPEGV2Process/Error for process {ProcessName}", processName);
                return false;
            }
            finally
            {
                await _db.CloseConnectionAsync();
            }
        }
    }
}
