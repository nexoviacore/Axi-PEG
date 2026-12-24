using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using ARMCommon.Interface;
using ARMCommon.Model;
using AxPeg.Services.Storage;
using Serilog;
using ArmStructDef = AxStructDef.StructDef;

namespace AxPeg.Services.FormRuntime
{
    /// <summary>
    /// TMDMap (uMDMap, not in the sources) on the ARM form definition: ARM's
    /// <c>StructDef.DoMDMapAsync</c> builds the master table updates from the values the form
    /// holds, as AxPut does, and they run here on AxPeg's connection. AxPeg starts its
    /// transaction with a BEGIN statement on that connection, so the updates are committed or
    /// rolled back with the save.
    ///
    /// Intentional parity deviation: the results are those of ARM's AxPut. ARM reads row 1 of a
    /// grid only, Add / Less post the full new value on an edit (not the difference from the old
    /// value), and deleted rows or records are not reversed in the master.
    /// </summary>
    public sealed class ArmFormDataStoreMDMap : IFormDataStoreMDMap
    {
        private readonly ArmStructDef _arm;
        private readonly IDbHelper _db;

        public ArmFormDataStoreMDMap(ArmStructDef arm, IDbHelper db)
        {
            _arm = arm;
            _db = db;
        }

        public string CompanyName { get; set; } = string.Empty;

        /// <summary>Not used: ARM reads the values from its own form definition, which holds the same values.</summary>
        public void Bind(Action<string, int, FieldData> getFieldData, Func<int, int> getRowCount, bool newTrans)
        {
        }

        /// <summary>ARM has no map reversal for a deleted row; the master is left as it is.</summary>
        public Task DeleteRowAsync(string transType, int frameNo, int row)
        {
            Log.Warning("MDMap of {TransType}: deleted row {Row} of frame {FrameNo} is not reversed in the master table.", transType, row, frameNo);
            return Task.CompletedTask;
        }

        /// <summary>Posts the saved values into the mapped tables. An error is raised, so the save is rolled back.</summary>
        public async Task SubmitAsync(string transType, bool delete)
        {
            if (delete)
            {
                Log.Warning("MDMap of {TransType}: the deleted record is not reversed in the master table.", transType);
                return;
            }

            // DoMDMapAsync adds to this list and returns it: clear what an earlier save of the session left.
            _arm.PreparedSqlOperations.Clear();
            List<SQLCommandBuilder> commands = await _arm.DoMDMapAsync();
            foreach (SQLCommandBuilder command in commands)
            {
                Log.Debug("MDMap SQL of {TransType}: {Sql}", transType, command.Query);
                NonQueryResult result = await _db.ExecuteNonQueryAsync(
                    command.Query, command.ParameterNames, command.ParameterTypes, command.ParameterValues);
                if (!string.IsNullOrEmpty(result.error))
                {
                    throw new FormDataStoreException($"MDMap of {transType} failed: {result.error}");
                }
            }
        }
    }
}
