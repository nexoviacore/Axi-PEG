using System;
using System.Collections.Generic;
using System.Data;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using AxPeg.Repositories.Interfaces;
using AxPeg.Services.Storage;
using AxStructDef.Models;
using Serilog;
using static AxPeg.Services.Peg.PegLegacy;
using ArmStructDef = AxStructDef.StructDef;

namespace AxPeg.Services.FormRuntime
{
    /// <summary>One row of a source DC.</summary>
    /// <param name="RecordId">The row's record id (the target's sourceid); 0 when unknown.</param>
    /// <param name="Existed">The row was saved before this edit.</param>
    /// <param name="Deleted">The row was deleted in this edit.</param>
    public sealed record GenMapSourceRow(double RecordId, bool Existed, bool Deleted);

    /// <summary>The saved source record the GenMaps post from.</summary>
    /// <param name="TransId">The source form.</param>
    /// <param name="RecordId">The source header record id.</param>
    /// <param name="PrimaryRecordId">The source primary record id ('primaryrecordid' mappings).</param>
    /// <param name="IsGridDc">Whether a source DC is a grid; null when the form has no such DC.</param>
    /// <param name="GetRows">The rows of a source DC, deleted ones included (row n is item n-1); one row for a non-grid DC.</param>
    /// <param name="GetFieldValue">A source value by field and row; empty when there is none.</param>
    /// <param name="GetOldFieldValue">The value the row had before this edit; empty when there is none.</param>
    public sealed record GenMapSource(
        string TransId,
        double RecordId,
        double PrimaryRecordId,
        Func<string, bool?> IsGridDc,
        Func<string, IReadOnlyList<GenMapSourceRow>> GetRows,
        Func<string, int, string?> GetFieldValue,
        Func<string, int, string?> GetOldFieldValue);

    /// <summary>One target record to post.</summary>
    /// <param name="IsUpdate">An existing record was loaded.</param>
    /// <param name="SourceId">The source row's record id.</param>
    /// <param name="SourcePrimaryId">The source primary record id.</param>
    /// <param name="SourceRow">The source row number.</param>
    /// <param name="RecordNo">Which record of the mapping this is (1-based).</param>
    /// <param name="Mapped">The mapping collected for record 1; null to collect it now.</param>
    public sealed record GenMapPost(
        bool IsUpdate,
        double SourceId,
        double SourcePrimaryId,
        int SourceRow,
        int RecordNo,
        ArmStructDef.GenMapBuffer? Mapped);

    /// <summary>The existing target of each record to post (0 = create) and the targets to delete.</summary>
    public sealed record GenMapPairing(IReadOnlyList<double> RecordTargetIds, IReadOnlyList<double> RemovedTargetIds);

    /// <summary>The GenMaps on the way to this posting, and the targets already deleted by this save.</summary>
    public sealed class GenMapContext
    {
        private readonly HashSet<string> _chain;

        public GenMapContext()
            : this(new HashSet<string>(StringComparer.OrdinalIgnoreCase), new HashSet<string>(StringComparer.OrdinalIgnoreCase))
        {
        }

        private GenMapContext(HashSet<string> chain, HashSet<string> removed)
        {
            _chain = chain;
            Removed = removed;
        }

        public HashSet<string> Removed { get; }

        public bool IsOnChain(string transId, string mapName) => _chain.Contains(transId + "\n" + mapName);

        /// <summary>The context of the targets posted by a map.</summary>
        public GenMapContext Descend(string transId, string mapName) =>
            new(new HashSet<string>(_chain, _chain.Comparer) { transId + "\n" + mapName }, Removed);
    }

    /// <summary>One target form of a GenMap, on the source's connection.</summary>
    public interface IGenMapTarget
    {
        /// <summary>The target's primary table, with its schema prefix.</summary>
        string PrimaryTable { get; }

        /// <summary>The record id column of the primary table.</summary>
        string PrimaryKey { get; }

        /// <summary>The target's own GenMaps.</summary>
        IReadOnlyList<TGenMap> GenMaps { get; }

        /// <summary>The loaded record is cancelled.</summary>
        bool Cancelled { get; }

        Task LoadDataAsync(double recordId);

        /// <summary>
        /// AxPut's PairGenMapTargets: the existing targets matched to the records the mapping fills;
        /// null when that cannot be proven (then by position).
        /// </summary>
        GenMapPairing? PairTargets(TGenMap map, IReadOnlyList<double> existing);

        /// <summary>Maps the source values into the form, validates it and saves it as the map's child transaction.</summary>
        Task<ArmStructDef.GenMapBuffer> PostGenMapAsync(TGenMap map, GenMapPost post);

        /// <summary>Posts the saved target's own GenMaps, with it as the source.</summary>
        Task PostOwnGenMapsAsync(GenMapContext context);

        /// <summary>The loaded record as a GenMap source.</summary>
        GenMapSource AsSource();

        /// <summary>TStoreData.DeleteTrans of the loaded record.</summary>
        Task DeleteAsync();
    }

    /// <summary>
    /// GenMap on save, in the calling order of AxPut's genmap branch (AxPutService.SaveData) and
    /// GenMapTargetService. For each map of the saved form, and each row of its source DC, the
    /// target records of that row (sourceid, mapname) are updated or created; targets are deleted
    /// when the control field turns off, the source row is deleted or the mapping fills fewer
    /// records. A target's own GenMaps follow its save. The mapping and validation are ARM's and
    /// the save and delete are FormDataStore's (see <see cref="ArmFormSession"/>). It runs on the
    /// caller's connection and transaction and never begins or commits one; errors are raised,
    /// so the caller rolls the source save back with the targets.
    ///
    /// Deleting or cancelling the whole source record is not reachable in AxPeg (nothing calls
    /// FormDataStore.DeleteTransAsync or CancelTransAsync for a source), so it is not handled here.
    ///
    /// Intentional parity deviation: the map's OnApprove / OnReject flags are ignored, as ARM does.
    /// </summary>
    public sealed class ArmGenMapPoster
    {
        private readonly IAxPegRepository _db;
        private readonly Func<TGenMap, Task<IGenMapTarget>> _createTarget;

        public ArmGenMapPoster(IAxPegRepository db, Func<TGenMap, Task<IGenMapTarget>> createTarget)
        {
            _db = db;
            _createTarget = createTarget;
        }

        /// <summary>A save held as an amendment, or of a cancelled record, posts nothing.</summary>
        public static bool ShouldPost(bool heldAsAmendment, bool cancelled) => !heldAsAmendment && !cancelled;

        public async Task PostAsync(IReadOnlyList<TGenMap> maps, GenMapSource source, GenMapContext? context = null)
        {
            context ??= new GenMapContext();
            foreach (TGenMap map in maps)
            {
                // Intentional parity deviation: ARM has no loop guard and never ends on a cycle of maps.
                if (context.IsOnChain(source.TransId, map.Name))
                {
                    Log.Warning("GenMap {Map} of {TransId} is NOT posted again: it is already on the chain of this save (cycle).",
                        map.Name, source.TransId);
                    continue;
                }

                bool? grid = source.IsGridDc(map.SourceDC);
                if (grid == null)
                {
                    Log.Warning("GenMap {Map} of {TransId} is NOT posted: source DC '{Dc}' does not exist.",
                        map.Name, source.TransId, map.SourceDC);
                    continue;
                }

                IReadOnlyList<GenMapSourceRow> rows = source.GetRows(map.SourceDC);
                for (int i = 0; i < rows.Count; i++)
                {
                    await PostRowAsync(map, source, context, grid.Value, rows[i], i + 1);
                }
            }
        }

        private async Task PostRowAsync(TGenMap map, GenMapSource source, GenMapContext context, bool grid,
            GenMapSourceRow sourceRow, int row)
        {
            bool removeOnEdit = sourceRow.Existed && sourceRow.RecordId > 0;
            if (sourceRow.Deleted)
            {
                if (removeOnEdit)
                {
                    await RemoveAsync(map, sourceRow.RecordId, context);
                }

                return;
            }

            if (!string.IsNullOrEmpty(map.GenControlField))
            {
                string value = Value(source.GetFieldValue, map.GenControlField, row);
                if (!IsTrue(value))
                {
                    if (removeOnEdit && IsTrue(Value(source.GetOldFieldValue, map.GenControlField, row)))
                    {
                        await RemoveAsync(map, sourceRow.RecordId, context);
                    }
                    else
                    {
                        Log.Information("GenMap {Map} of {TransId} row {Row} is not posted: control field {Field} = '{Value}'.",
                            map.Name, source.TransId, row, map.GenControlField, value);
                    }

                    return;
                }
            }

            if (sourceRow.RecordId <= 0)
            {
                throw new InvalidOperationException($"GenMap {map.Name}: the saved record id of '{source.TransId}' row {row} is unknown.");
            }

            IGenMapTarget target = await _createTarget(map);
            List<double> existing = await FindTargetRecordIdsAsync(target, sourceRow.RecordId, map.Name);
            GenMapPairing? pairing = !grid && existing.Count > 0 ? target.PairTargets(map, existing) : null;
            IReadOnlyList<double> recordTargets = pairing?.RecordTargetIds ?? existing;

            // Each record of the mapping is its own target transaction.
            ArmStructDef.GenMapBuffer? mapped = null;
            int recordNo = 1;
            do
            {
                if (recordNo > 1)
                {
                    target = await _createTarget(map);
                }

                double targetId = recordTargets.Count >= recordNo ? recordTargets[recordNo - 1] : 0;
                if (targetId > 0)
                {
                    await target.LoadDataAsync(targetId);
                }

                mapped = await target.PostGenMapAsync(map,
                    new GenMapPost(targetId > 0, sourceRow.RecordId, source.PrimaryRecordId, row, recordNo, mapped));

                if (target.GenMaps.Count > 0)
                {
                    await target.PostOwnGenMapsAsync(context.Descend(source.TransId, map.Name));
                }

                recordNo++;
            }
            while (recordNo <= mapped.RecordCount);

            if (pairing != null)
            {
                if (pairing.RemovedTargetIds.Count > 0)
                {
                    await RemoveAsync(map, sourceRow.RecordId, context, onlyIds: pairing.RemovedTargetIds);
                }
            }
            else if (sourceRow.Existed && existing.Count > mapped.RecordCount)
            {
                await RemoveAsync(map, sourceRow.RecordId, context, keepFirst: mapped.RecordCount);
            }
        }

        /// <summary>
        /// GenMapTargetService.RemoveTargetsAsync: deletes the targets of (sourceid, mapname) and
        /// their own targets. A cancelled target is left alone; the delete control rule applies.
        /// </summary>
        private async Task RemoveAsync(TGenMap map, double sourceId, GenMapContext context,
            int keepFirst = 0, IReadOnlyList<double>? onlyIds = null)
        {
            if (sourceId <= 0)
            {
                return;
            }

            IGenMapTarget probe = await _createTarget(map);
            List<double> ids = (await FindTargetRecordIdsAsync(probe, sourceId, map.Name))
                .Skip(keepFirst)
                .Where(id => id > 0 && (onlyIds == null || onlyIds.Contains(id)))
                .ToList();

            foreach (double id in ids)
            {
                if (!context.Removed.Add(map.TargetTransId + ":" + id.ToString(CultureInfo.InvariantCulture)))
                {
                    continue;
                }

                IGenMapTarget target = await _createTarget(map);
                await target.LoadDataAsync(id);
                if (target.Cancelled)
                {
                    continue;
                }

                Log.Information("GenMap {Map}: deleting {Target} record {Id} of source {SourceId}.",
                    map.Name, map.TargetTransId, id, sourceId);
                GenMapSource asSource = target.AsSource();
                try
                {
                    await target.DeleteAsync();
                }
                catch (FormDataStoreException ex)
                {
                    string caption = string.IsNullOrEmpty(map.TargetCaption) ? map.TargetTransId : map.TargetCaption;
                    throw new InvalidOperationException($"GenMap {map.Name} to {caption}: {ex.Message}", ex);
                }

                // RemoveAllTargetsAsync of the deleted target: grid row ids, else the header id.
                foreach (TGenMap child in target.GenMaps)
                {
                    bool? grid = asSource.IsGridDc(child.SourceDC);
                    if (grid == null)
                    {
                        continue;
                    }

                    IEnumerable<double> childSources = grid.Value
                        ? asSource.GetRows(child.SourceDC).Select(r => r.RecordId)
                        : new[] { id };
                    foreach (double childSourceId in childSources.ToList())
                    {
                        await RemoveAsync(child, childSourceId, context);
                    }
                }
            }
        }

        /// <summary>The value of a row, or of row 1 when it is empty.</summary>
        private static string Value(Func<string, int, string?> read, string field, int row)
        {
            string value = read(field, row) ?? string.Empty;
            return value.Length == 0 && row != 1 ? read(field, 1) ?? string.Empty : value;
        }

        private static bool IsTrue(string value) => string.Equals(value, "t", StringComparison.OrdinalIgnoreCase);

        /// <summary>The target records posted from this source by this map, oldest first (AxPutRepository.GetChildTransRecordId).</summary>
        private async Task<List<double>> FindTargetRecordIdsAsync(IGenMapTarget target, double sourceId, string mapName)
        {
            string table = string.Join(".", target.PrimaryTable.Split('.').Select(Ident));
            string key = Ident(target.PrimaryKey);
            string sql = $"select {key} from {table} where sourceid = {((long)sourceId).ToString(CultureInfo.InvariantCulture)}"
                + $" and mapname = {Q(mapName)} order by {key}";
            Log.Debug("GenMap SQL: {Sql}", sql);
            DataTable? rows = await _db.ExecuteQueryAsync(sql);
            return rows == null
                ? new List<double>()
                : rows.Rows.Cast<DataRow>().Select(row => Convert.ToDouble(row[0], CultureInfo.InvariantCulture)).ToList();
        }
    }
}
