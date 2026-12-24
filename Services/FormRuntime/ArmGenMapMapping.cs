using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using AxStructDef.Models;
using ArmStructDef = AxStructDef.StructDef;

namespace AxPeg.Services.FormRuntime
{
    /// <summary>A row of a source grid DC as GenMap sees it.</summary>
    /// <param name="RecordId">The row's record id.</param>
    /// <param name="Existed">The row was loaded before this edit.</param>
    /// <param name="Deleted">The row was loaded and is gone now.</param>
    /// <param name="StoreRow">The row number in the store data; 0 for a deleted row.</param>
    public sealed record GenMapGridRow(double RecordId, bool Existed, bool Deleted, int StoreRow);

    /// <summary>The GenMap calls on the ARM StructDef, in the order of AxPut's genmap branch.</summary>
    public static class ArmGenMapMapping
    {
        /// <summary>
        /// The source grid as AxPut's source has it after an edit: the loaded rows in their order,
        /// deleted ones included (row action delete), then the new rows. AxPeg removes deleted rows
        /// from the store data.
        /// </summary>
        public static List<GenMapGridRow> MergeRows(IReadOnlyList<double> loadedIds, IReadOnlyList<(int Row, double RecordId)> saved)
        {
            var loaded = new HashSet<double>(loadedIds.Where(id => id > 0));
            var result = new List<GenMapGridRow>();
            foreach (double id in loadedIds.Where(id => id > 0))
            {
                int row = saved.FirstOrDefault(r => r.RecordId == id).Row;
                result.Add(new GenMapGridRow(id, true, row == 0, row));
            }

            result.AddRange(saved.Where(r => !loaded.Contains(r.RecordId))
                .Select(r => new GenMapGridRow(r.RecordId, false, false, r.Row)));
            return result;
        }

        /// <summary>
        /// Writes a grid DC's rows, record ids and row actions to the source definition. Needed
        /// because ARM's DeleteRow does not move the values and ids of the later rows, and new rows
        /// have no record id until FormDataStore saves them. As in ARM, a deleted row keeps its loaded
        /// values (ARM blanks only values a request submits with the delete, and AxPeg has none),
        /// and the old value of a loaded row is the loaded one.
        /// </summary>
        /// <param name="current">The saved value and id value of a field in a store row; null when there is none.</param>
        /// <param name="loaded">The value and id value a loaded row had, by record id; null when there is none.</param>
        public static void SyncGridFrame(ArmStructDef source, int frameNo, IReadOnlyList<GenMapGridRow> rows,
            Func<string, int, (string Value, double IdValue)?> current,
            Func<string, double, (string Value, double IdValue)?> loaded)
        {
            TFrame frame = source.Frames[frameNo - 1];
            List<TField> fields = source.Flds.Where(f => f.FrameNo == frameNo).ToList();
            frame.RecordIdDict.Clear();
            frame.RowActionDict.Clear();

            // Values left at old row numbers would be read again. The lists are indexed together.
            foreach (TField field in fields)
            {
                field.FieldValList.Clear();
                field.OldFieldValList.Clear();
                field.IDValList.Clear();
                field.OldIDValList.Clear();
                field.RecIDList.Clear();
                field.OldRecIDList.Clear();
            }

            for (int row = 1; row <= rows.Count; row++)
            {
                GenMapGridRow gridRow = rows[row - 1];
                foreach (TField field in fields)
                {
                    (string Value, double IdValue)? old = gridRow.Existed ? loaded(field.FieldName, gridRow.RecordId) : null;
                    (string Value, double IdValue)? now = gridRow.Deleted ? old : current(field.FieldName, gridRow.StoreRow);
                    source.SubmitValue(field.FieldName, row, now?.Value ?? string.Empty, string.Empty,
                        (long)(now?.IdValue ?? 0), 0, (long)gridRow.RecordId);
                    if (gridRow.Existed)
                    {
                        field.OldFieldValList[row.ToString(CultureInfo.InvariantCulture)] = old?.Value ?? string.Empty;
                    }
                }

                source.SubmitRecordId(frameNo, row, (long)gridRow.RecordId);
                source.SetGridRowAction(frameNo, row, gridRow.Deleted ? "delete" : gridRow.Existed ? "edit" : "create");
            }

            frame.RowCount = rows.Count;
        }

        /// <summary>
        /// Collects the mapping of one source row: specific-row mappings in target row order, then
        /// the grid mappings. Nothing is written to the target until ApplyGenMapBuffer.
        /// </summary>
        public static ArmStructDef.GenMapBuffer Collect(ArmStructDef target, ArmStructDef source, TGenMap map, int sourceRow)
        {
            ArmStructDef.GenMapBuffer buffer = target.BeginGenMapBuffer();
            try
            {
                for (int ordNo = 1; ; ordNo++)
                {
                    bool found = false;
                    foreach (GenMapField field in map.FieldMappings)
                    {
                        if (target.ShouldProcessAsSpecificRow(field) && field.TargetRow == ordNo)
                        {
                            target.FillSpecificRow(field, sourceRow);
                            found = true;
                        }
                    }

                    if (!found)
                    {
                        break;
                    }
                }

                target.SaveGridGenMap(source, map);
            }
            finally
            {
                target.EndGenMapBuffer();
            }

            return buffer;
        }

        /// <summary>AxPutService.PairGenMapTargets.</summary>
        public static GenMapPairing? PairTargets(ArmStructDef target, ArmStructDef source, TGenMap map, IReadOnlyList<double> existing)
        {
            if (map.FieldMappings == null || map.FieldMappings.Any(f => target.ShouldProcessAsSpecificRow(f)))
            {
                return null;
            }

            ArmStructDef.GenMapBuffer probe = target.BeginGenMapBuffer();
            try
            {
                target.SaveGridGenMap(source, map);
            }
            finally
            {
                target.EndGenMapBuffer();
            }

            List<int>? recordRows = probe.RecordSourceRows(out int sourceFrameNo);
            if (recordRows == null)
            {
                return null;
            }

            // Source rows saved before this edit, deleted ones included.
            var existingRows = new List<int>();
            for (int row = 1; row <= source.GetRowCount(sourceFrameNo); row++)
            {
                if (source.GetRecordId(sourceFrameNo, row) > 0
                    && !string.Equals(source.GetRowAction(sourceFrameNo, row), "create", StringComparison.OrdinalIgnoreCase))
                {
                    existingRows.Add(row);
                }
            }

            if (existingRows.Count != existing.Count)
            {
                return null;
            }

            var targetOfRow = new Dictionary<int, double>();
            for (int k = 0; k < existingRows.Count; k++)
            {
                targetOfRow[existingRows[k]] = existing[k];
            }

            List<double> recordTargets = recordRows.Select(row => targetOfRow.TryGetValue(row, out double id) ? id : 0).ToList();
            return new GenMapPairing(recordTargets, existing.Where(id => !recordTargets.Contains(id)).ToList());
        }
    }
}
