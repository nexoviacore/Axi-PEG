using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using System.Xml.Linq;
using AxParserApp;
using AxPeg.Repositories.Interfaces;
using AxPeg.Services.Interfaces;
using AxPeg.Services.Peg;
using AxPeg.Services.Peg.Actions;
using AxPeg.Services.Storage;
using AxStructDef.Models;
using AxValidate;
using AxValidate.Dto;
using Serilog;
using ArmFieldRec = AxStructDef.Models.FieldRec;
using ArmStructDef = AxStructDef.StructDef;
using StoreFieldRec = AxPeg.Services.Storage.FieldRec;

namespace AxPeg.Services.FormRuntime
{
    /// <summary>
    /// One TDbCall on the ARM form libraries: the ported <see cref="FormDataStore"/> loads and saves
    /// the record on AxPeg's connection; the ARM StructDef, parser and Validate hold the same
    /// values so expressions and field validation run as in Axpert. Values flow
    /// FormDataStore → ARM on load, request → ARM on submit (where ARM validates each field and runs
    /// its expressions), and ARM → FormDataStore just before the save.
    /// </summary>
    public sealed class ArmFormSession : IAxAmendFormSession, IGenMapTarget, IPegStartSession, IPegAmendSession, IPegLoadStatusSession
    {
        private readonly ArmStructDef _arm;
        private readonly AxParser _parser;
        private readonly Validate _validate;
        private readonly FormDataStore _store;
        private readonly IAxPegRepository _db;
        private readonly Func<string, Task<ArmFormSession>>? _createSession;
        private bool _loaded;

        /// <summary>The source form's definition, when this session is a GenMap target.</summary>
        private ArmStructDef? _genMapParent;

        // The record as loaded, for GenMap: record ids of each DC's rows and the old values.
        private readonly Dictionary<int, List<double>> _loadedRows = new();
        private readonly Dictionary<(string Field, int Row), (string Value, double IdValue)> _loadedValues = new();

        public ArmFormSession(string transId, ArmStructDef arm, AxParser parser, Validate validate, FormDataStore store, IAxPegRepository db,
            Func<string, Task<ArmFormSession>>? createSession = null)
        {
            _createSession = createSession;
            TransId = transId;
            _arm = arm;
            _parser = parser;
            _validate = validate;
            _store = store;
            _db = db;
        }

        public string TransId { get; }

        public string StoreTransType => _store.TransType;

        public double LastSavedRecordId => _store.LastSavedRecordId;

        public bool HasParser => true;

        public string Evaluate(string expression)
        {
            _parser.Evaluate(expression);
            return _parser.Value;
        }

        public string GetVarValue(string name) => _parser.GetVarValue(name);

        public void RegisterVar(string name, char type, string value) =>
            _parser.RegisterVar(name, type.ToString(), value);

        public string GetFieldValue(string fieldName, int rowNo) => _store.GetFieldValue(fieldName, rowNo);

        /// <summary>dbCall.storedata.</summary>
        public FormDataStore Store => _store;

        /// <summary>dbCall.NewMaxRows. The save here sizes the frames from the store data, so it is kept for AxAmend only.</summary>
        public List<string> NewMaxRows { get; } = new();

        /// <summary>Parser.Varlist with VarTypeStr (VarTypeList holds one type per variable).</summary>
        public IReadOnlyList<KeyValuePair<string, string>> ParserVariables()
        {
            var result = new List<KeyValuePair<string, string>>();
            List<string> names = _parser.VarList ?? new List<string>();
            List<string> types = _parser.VarTypeList ?? new List<string>();
            for (int i = 0; i < names.Count; i++)
            {
                result.Add(new KeyValuePair<string, string>(names[i], i < types.Count ? types[i] : string.Empty));
            }

            return result;
        }

        /// <summary>
        /// dbCall.storedata.DeleteRow, applied to the ARM definition too so that the save
        /// (which copies the ARM values into the store data) does not bring the row back.
        /// ARM's DeleteRow renumbers its field list only: the row count and the per-row values,
        /// ids and actions are rewritten from the store data, or validation would fill a row
        /// at the old count and the save would insert it.
        /// </summary>
        public async Task DeleteRowAsync(int frameNo, int rowNo)
        {
            List<string> actions = Enumerable.Range(1, _arm.GetRowCount(frameNo))
                .Where(row => row != rowNo)
                .Select(row => _arm.GetRowAction(frameNo, row))
                .ToList();
            await _store.DeleteRowAsync(frameNo, rowNo);
            _arm.DeleteRow(frameNo, rowNo);

            List<GenMapGridRow> rows = Enumerable.Range(1, _store.GetRowCount(frameNo))
                .Select(row => (Row: row, Id: _store.GetRecordId(frameNo, row)))
                .Select(r => new GenMapGridRow(r.Id, r.Id > 0, false, r.Row))
                .ToList();
            ArmGenMapMapping.SyncGridFrame(_arm, frameNo, rows,
                (field, row) => _store.GetFieldRec(field, row) is StoreFieldRec rec ? (rec.Value, rec.IdValue) : null,
                (field, id) => _store.GetFieldRec(field, rows.First(r => r.RecordId == id).StoreRow) is StoreFieldRec rec
                    ? (rec.OldValue, rec.OldIdValue)
                    : null);

            // The rows left keep their actions (a GenMap target deletes its marked rows one by one).
            for (int row = 1; row <= Math.Min(actions.Count, rows.Count); row++)
            {
                if (actions[row - 1].Length > 0)
                {
                    _arm.SetGridRowAction(frameNo, row, actions[row - 1]);
                }
            }
        }

        /// <summary>FormDataStore.SubmitValue, applied to the ARM definition too (see <see cref="DeleteRowAsync"/>).</summary>
        public void SubmitValue(string fieldName, int rowNo, string value, string oldValue, double idValue, double oldIdValue, double recordId)
        {
            _store.SubmitValue(fieldName, rowNo, value, oldValue, idValue, oldIdValue, recordId);
            _arm.SubmitValue(fieldName, rowNo, value, oldValue, (long)idValue, (long)oldIdValue, (long)recordId);
        }

        /// <summary>dbCall.LoadData: TStoreData.LoadTrans, then the loaded rows into ARM (SubmitValueOnLoad).</summary>
        public async Task LoadDataAsync(double recordId)
        {
            await _store.LoadTransAsync(recordId);
            _loaded = true;
            SnapshotLoaded();

            long recId = (long)recordId;
            _arm.LastSavedRecordid = recId;
            _parser.RegisterVar("recordid", "n", recId.ToString(CultureInfo.InvariantCulture));

            var data = new Dictionary<string, Dictionary<string, Dictionary<string, string>>>(StringComparer.OrdinalIgnoreCase);
            foreach (StoreFieldRec rec in _store.FieldList.Where(r => r.RowNo > 0 && r.FrameNo > 0))
            {
                Dictionary<string, string> row = Row(data, rec.FrameNo, rec.RowNo);
                row[rec.FieldName] = rec.Value;
                row["axp_recid"] = RecordIdText(_store.GetRecordId(rec.FrameNo, rec.RowNo));
                row["axrow_action"] = "edit";
            }

            string result = await _validate.SubmitValueOnLoad(new TStructRequestDto
            {
                Transid = TransId,
                Action = "edit",
                Submitdata = data,
            });
            ThrowOnError(result, "LoadData");
        }

        /// <inheritdoc />
        public PegContext? PegContext => _store.PegContext;

        /// <inheritdoc />
        public async Task<PegStartStatus> StartPegAsync(IAxPegEngine peg, string appName, double recordId, bool newRecord)
        {
            await LoadForPegAsync(peg, appName, recordId);
            return await _store.StartPegForSavedRecordAsync(newRecord);
        }

        /// <inheritdoc />
        public async Task<(string Status, bool ReadOnly)> LoadPegStatusAsync(IAxPegEngine peg, string appName, double recordId)
        {
            await LoadForPegAsync(peg, appName, recordId);
            await _store.LoadPegStatusAsync();
            return (_store.AxPegStatus, _store.AxPegReadOnlyTrans);
        }

        private async Task LoadForPegAsync(IAxPegEngine peg, string appName, double recordId)
        {
            await LoadDataAsync(recordId);
            if (_store.GetRecordId(1, 1) <= 0)
            {
                throw new InvalidOperationException($"Record {RecordIdText(recordId)} of form '{TransId}' was not found.");
            }

            // Assigned after the load: LoadTrans would otherwise work out the PEG read-only state.
            _store.Settings.ConnectionName = appName;
            _store.ObjectAsbDataObj = this;
            _store.SDRegVarToParser = (name, type, value) => _parser.RegisterVar(name, type, value);
            _store.AxPeg = peg;
        }

        /// <inheritdoc />
        public async Task HoldEditAsync(IAxPegEngine peg, string appName, double recordId,
            Dictionary<string, Dictionary<string, Dictionary<string, string>>> submitData)
        {
            // Two edits at the same moment: the second waits here, then finds the first one's tasks.
            await LockRecordAsync(recordId);
            await LoadForPegAsync(peg, appName, recordId);
            string keyField = await _store.CheckEditCanBeHeldAsync();
            string keyValue = _store.GetFieldValue(keyField, 1);

            if (submitData.Values.SelectMany(rows => rows.Values).Any(row => row.Any(f =>
                f.Key.Equals("axrow_action", StringComparison.OrdinalIgnoreCase) && "delete".Equals(f.Value, StringComparison.OrdinalIgnoreCase))))
            {
                throw new InvalidOperationException("Deleting grid rows is not supported for a change that needs approval.");
            }

            ThrowOnError(await _validate.SubmitValue(new TStructRequestDto { Transid = TransId, Action = "edit", Submitdata = submitData }), "SubmitValue");
            OperationResult validation = await _validate.ValidateData();
            if (string.Equals(validation.Result, "Fail", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(validation.Message);
            }

            CopyArmValuesToStore(keepSavedAutoNumbers: true);
            if (_store.GetFieldValue(keyField, 1) != keyValue)
            {
                // The tasks are found by this value: under a new one the record would look free.
                string caption = _store.StructDef.GetField(keyField)?.Caption ?? string.Empty;
                throw new InvalidOperationException($"{(caption == string.Empty ? keyField : caption)} cannot be changed: it identifies the record for approval.");
            }

            // The approver is shown old against new: the old value is the saved one.
            foreach (StoreFieldRec rec in _store.FieldList.Where(r => r.RowNo > 0 && r.RecordId > 0))
            {
                if (LoadedValue(rec.FieldName, rec.RowNo) is (string value, double idValue))
                {
                    rec.OldValue = value;
                    rec.OldIdValue = idValue;
                }
            }

            await _store.HoldEditAsync(keyField);
        }

        /// <summary>Locks the record's header row until the caller's transaction ends.</summary>
        private async Task LockRecordAsync(double recordId)
        {
            string table = _store.CompanyName + _store.PrimaryTableName;
            string where = $" where {_store.PrimaryTableName}id = {RecordIdText(recordId)}";
            bool msSql = (await _db.GetDbTypeAsync()).Replace(" ", string.Empty).StartsWith("ms", StringComparison.OrdinalIgnoreCase);
            await _db.ExecuteQueryAsync(msSql
                ? $"select {_store.PrimaryTableName}id from {table} with (updlock, rowlock){where}"
                : $"select {_store.PrimaryTableName}id from {table}{where} for update");
        }

        /// <summary>
        /// ASBDataObj.XMLDoc := xml + CreateActionObj, then (when <paramref name="submitClientValues"/>)
        /// the request's field values into the form. Values of names that are not form fields, and
        /// all values when nothing is submitted, are registered as parser variables.
        /// </summary>
        public async Task SubmitAsync(XDocument transactionXml, bool submitClientValues)
        {
            // delrowsnode: the rows the user deleted, handed to SaveAmend.
            _store.DelRowsNode = transactionXml.Root?.Element("delrows");

            XElement? dataNode = transactionXml.Root?.Element("data");
            if (dataNode == null)
            {
                return;
            }

            var data = new Dictionary<string, Dictionary<string, Dictionary<string, string>>>(StringComparer.OrdinalIgnoreCase);
            foreach (XElement node in dataNode.Elements())
            {
                string name = node.Name.LocalName;
                if (name.StartsWith("axp_recid", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                string value = node.Value;
                TField? field = _arm.GetField(name);
                if (field == null || !submitClientValues)
                {
                    _parser.RegisterVar(name, ParserType(field), value);
                    continue;
                }

                int rowNo = int.TryParse((string?)node.Attribute("rowno"), NumberStyles.Integer, CultureInfo.InvariantCulture, out int r) && r > 0 ? r : 1;
                Dictionary<string, string> row = Row(data, field.FrameNo, rowNo);
                row[field.FieldName] = value;
                if (_loaded)
                {
                    double recordId = _store.GetRecordId(field.FrameNo, rowNo);
                    row["axp_recid"] = RecordIdText(recordId);
                    row["axrow_action"] = recordId > 0 ? "edit" : "create";
                }
            }

            if (data.Count == 0)
            {
                return;
            }

            string result = await _validate.SubmitValue(new TStructRequestDto
            {
                Transid = TransId,
                Action = _loaded ? "edit" : "create",
                Submitdata = data,
            });
            ThrowOnError(result, "SubmitValue");
        }

        /// <summary>
        /// CallValidateAndSave (TAxPEGActions): validates the form, then TStoreData.StoreTrans on
        /// the caller's transaction, followed by the form's GenMaps. Returns the save result JSON;
        /// a validation failure is raised, as in the Pascal (raise dbCall.ErrorStr), so the
        /// calling action stops. As in the Pascal, an open transaction is joined (the owner commits
        /// or rolls back); without one the save and its GenMaps get their own.
        /// </summary>
        public Task<string> ValidateAndSaveAsync(bool initPEG, bool splitResult) =>
            SaveInTransactionAsync(_db, TransId, () => ValidateAndStoreAsync(initPEG), joinOpen: true);

        private async Task<string> ValidateAndStoreAsync(bool initPEG)
        {
            OperationResult validation = await _validate.ValidateData();
            if (string.Equals(validation.Result, "Fail", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(validation.Message);
            }

            CopyArmValuesToStore();
            _store.CallFromAcceptAmend = initPEG;
            _store.DoNotInitPeg = !initPEG;
            _store.DoNotInitAmendment = !initPEG;

            // StoreTrans only ever sets it: clear what an earlier held save of the session left.
            _store.AxDataAmended = false;
            await _store.StoreTransAsync();
            if (ArmGenMapPoster.ShouldPost(_store.AxDataAmended, _store.Cancelled))
            {
                await PostGenMapsAsync();
            }

            return SavedJson();
        }

        /// <summary>
        /// TASBPegObj.CallValidateAndSave: the same in its own transaction. Intentional parity
        /// deviation (ADR 0007): a failed save is rolled back instead of leaving partial writes.
        /// The error is raised, so the calling action stops.
        /// </summary>
        public Task<string> ValidateAndSaveInOwnTransactionAsync(bool callFromAcceptAmend, bool splitResult) =>
            SaveInTransactionAsync(_db, TransId, () => ValidateAndStoreAsync(callFromAcceptAmend), joinOpen: false);

        /// <summary>The transaction of a save.</summary>
        /// <param name="joinOpen">
        /// Run on an open transaction, leaving commit and rollback to its owner. An own transaction
        /// of such a save is not committed when the database has already aborted it. When false an
        /// own transaction is always started and committed, as TASBPegObj did.
        /// </param>
        public static async Task<string> SaveInTransactionAsync(IAxPegRepository db, string transId, Func<Task<string>> save, bool joinOpen)
        {
            if (joinOpen && db.InTransaction)
            {
                return await save();
            }

            await db.BeginTransactionAsync();
            try
            {
                string result = await save();
                if (joinOpen)
                {
                    await db.EnsureTransactionUsableAsync();
                }

                await db.CommitTransactionAsync();
                return result;
            }
            catch (Exception ex)
            {
                Log.Error(ex, "CallValidateAndSave of {TransId} failed.", transId);
                try
                {
                    await db.RollbackTransactionAsync();
                }
                catch (Exception rollbackEx)
                {
                    // Keep the save error: it is the one the caller must see.
                    Log.Error(rollbackEx, "Rollback of the save of {TransId} failed.", transId);
                }

                throw;
            }
        }

        // ---- GenMap -------------------------------------------------------------------------

        /// <summary>Posts the saved record into the targets of the form's GenMaps (see <see cref="ArmGenMapPoster"/>).</summary>
        private async Task PostGenMapsAsync(GenMapContext? context = null)
        {
            List<TGenMap> maps = _arm.GetChildGenMaps();
            if (maps.Count == 0)
            {
                return;
            }

            if (_createSession == null)
            {
                throw new InvalidOperationException($"The GenMaps of '{TransId}' cannot be posted: no target form sessions.");
            }

            var poster = new ArmGenMapPoster(_db, async map =>
            {
                ArmFormSession target = await _createSession(map.TargetTransId);
                target._genMapParent = _arm;
                return target;
            });

            await poster.PostAsync(maps, BuildGenMapSource(), context);
        }

        private void SnapshotLoaded()
        {
            _loadedRows.Clear();
            _loadedValues.Clear();
            foreach (var frame in _arm.Frames)
            {
                List<(int Row, double RecordId)> rows = StoreRows(frame.FrameNo);
                var ids = new List<double>(new double[rows.Count == 0 ? 0 : rows.Max(r => r.Row)]);
                foreach ((int row, double recordId) in rows)
                {
                    ids[row - 1] = recordId;
                }

                _loadedRows[frame.FrameNo] = ids;
            }

            foreach (StoreFieldRec rec in _store.FieldList.Where(r => r.RowNo > 0))
            {
                _loadedValues[(rec.FieldName.ToLowerInvariant(), rec.RowNo)] = (rec.Value, rec.IdValue);
            }
        }

        /// <summary>The stored rows of a DC with their record ids (the saved ones after a save).</summary>
        private List<(int Row, double RecordId)> StoreRows(int frameNo) =>
            _store.FieldList
                .Where(r => r.FrameNo == frameNo && r.RowNo > 0 && r.TableName != string.Empty)
                .Select(r => r.RowNo)
                .Distinct()
                .OrderBy(row => row)
                .Select(row => (row, StoredRecordId(frameNo, row)))
                .ToList();

        private double StoredRecordId(int frameNo, int rowNo)
        {
            double id = _store.GetParentDocId(frameNo, rowNo);
            return id > 0 ? id : _store.GetRecordId(frameNo, rowNo);
        }

        private GenMapSource BuildGenMapSource()
        {
            long recordId = (long)_store.LastSavedRecordId;
            _arm.LastSavedRecordid = recordId;
            _parser.RegisterVar("recordid", "n", recordId.ToString(CultureInfo.InvariantCulture));

            var gridRows = new Dictionary<int, List<GenMapGridRow>>();
            // A grid with no table rows (nothing saved in it) keeps ARM's values.
            foreach (var frame in _arm.Frames.Where(f => f.AsGrid && (LoadedIds(f.FrameNo).Count > 0
                || _store.FieldList.Any(r => r.FrameNo == f.FrameNo && r.TableName != string.Empty))))
            {
                List<GenMapGridRow> rows = ArmGenMapMapping.MergeRows(LoadedIds(frame.FrameNo), StoreRows(frame.FrameNo));
                int frameNo = frame.FrameNo;
                ArmGenMapMapping.SyncGridFrame(_arm, frameNo, rows,
                    (field, row) => _store.GetFieldRec(field, row) is StoreFieldRec rec ? (rec.Value, rec.IdValue) : null,
                    (field, id) => LoadedValue(field, LoadedIds(frameNo).IndexOf(id) + 1));
                gridRows[frame.FrameNo] = rows;
            }

            // A saved auto number may differ from the one ARM drew during validation.
            foreach (var field in _arm.Flds.Where(f => !f.AsGrid))
            {
                if (string.Equals(_store.StructDef.GetField(field.FieldName)?.ModeOfEntry, "autogenerate", StringComparison.OrdinalIgnoreCase)
                    && _store.GetFieldRec(field.FieldName, 1) is StoreFieldRec saved
                    && !string.IsNullOrEmpty(saved.Value) && saved.Value != _arm.GetFieldValue(field.FieldName, 1))
                {
                    _arm.SubmitValue(field.FieldName, 1, saved.Value);
                }
            }

            return new GenMapSource(
                TransId,
                _store.LastSavedRecordId,
                _store.PrimaryTableId,
                dc => _arm.GetFrameFromName(dc) is { FrameNo: > 0 } frame ? frame.AsGrid : null,
                dc =>
                {
                    var frame = _arm.GetFrameFromName(dc);
                    if (gridRows.TryGetValue(frame.FrameNo, out List<GenMapGridRow>? rows))
                    {
                        return rows.Select(r => new GenMapSourceRow(r.RecordId, r.Existed, r.Deleted)).ToList();
                    }

                    // An unsaved grid's rows have no record id: posting one fails.
                    return frame.AsGrid
                        ? Enumerable.Repeat(new GenMapSourceRow(0, false, false), _arm.GetRowCount(frame.FrameNo)).ToList()
                        : NonGridSourceRows(frame.FrameNo, frame.TableName);
                },
                (field, row) => _arm.GetField(field) == null ? string.Empty : _arm.GetFieldValue(field, row),
                (field, row) =>
                {
                    TField? armField = _arm.GetField(field);
                    if (armField == null)
                    {
                        return string.Empty;
                    }

                    // A synced grid holds the old values itself, at the rows it now has.
                    return gridRows.ContainsKey(armField.FrameNo)
                        ? _arm.GetOldFieldValue(field, row)
                        : LoadedValue(field, row)?.Value ?? string.Empty;
                });
        }

        private (string Value, double IdValue)? LoadedValue(string field, int row) =>
            _loadedValues.TryGetValue((field.ToLowerInvariant(), row), out (string Value, double IdValue) value) ? value : null;

        private List<double> LoadedIds(int frameNo) =>
            _loadedRows.TryGetValue(frameNo, out List<double>? ids) ? ids : new List<double>();

        /// <summary>The single row of a non-grid DC: the header record, or the DC's own row when it has its own table.</summary>
        private List<GenMapSourceRow> NonGridSourceRows(int frameNo, string tableName)
        {
            if (string.Equals(tableName, _store.PrimaryTableName, StringComparison.OrdinalIgnoreCase))
            {
                return new List<GenMapSourceRow> { new(_store.LastSavedRecordId, _loaded, false) };
            }

            double id = StoredRecordId(frameNo, 1);
            if (id <= 0 && _arm.GetRowCount(frameNo) == 0)
            {
                return new List<GenMapSourceRow>();
            }

            return new List<GenMapSourceRow> { new(id, LoadedIds(frameNo).Contains(id), false) };
        }

        string IGenMapTarget.PrimaryTable => _store.CompanyName + _store.PrimaryTableName;

        string IGenMapTarget.PrimaryKey => _store.PrimaryTableName + "id";

        IReadOnlyList<TGenMap> IGenMapTarget.GenMaps => _arm.GetChildGenMaps();

        bool IGenMapTarget.Cancelled => _store.Cancelled || _store.CancelledTrans;

        GenMapPairing? IGenMapTarget.PairTargets(TGenMap map, IReadOnlyList<double> existing) =>
            ArmGenMapMapping.PairTargets(_arm, GenMapParent(), map, existing);

        async Task IGenMapTarget.PostOwnGenMapsAsync(GenMapContext context)
        {
            if (ArmGenMapPoster.ShouldPost(_store.AxDataAmended, _store.Cancelled))
            {
                await PostGenMapsAsync(context);
            }
        }

        GenMapSource IGenMapTarget.AsSource() => BuildGenMapSource();

        async Task IGenMapTarget.DeleteAsync()
        {
            if (!_loaded || _store.PrimaryTableId <= 0)
            {
                throw new InvalidOperationException($"No '{TransId}' record is loaded to delete.");
            }

            // DeleteTrans checks approval, the delete control field and export state only with DataValidate.
            _store.DataValidate = true;
            try
            {
                await _store.DeleteTransAsync(_store.PrimaryTableId);
            }
            catch (FormDataStoreException ex) when (string.IsNullOrEmpty(ex.Message))
            {
                throw new FormDataStoreException("Deleting this transaction is not allowed.");
            }
        }

        private ArmStructDef GenMapParent() =>
            _genMapParent ?? throw new InvalidOperationException($"'{TransId}' was not opened as a GenMap target.");

        /// <summary>The mapping of one target record, in the order of AxPut's genmap branch.</summary>
        async Task<ArmStructDef.GenMapBuffer> IGenMapTarget.PostGenMapAsync(TGenMap map, GenMapPost post)
        {
            ArmStructDef parent = GenMapParent();
            _arm.MapName = map.Name;
            _arm._parentStructDef = parent;
            _arm.SourceId = (long)post.SourceId;

            ArmStructDef.GenMapBuffer buffer = post.Mapped ?? ArmGenMapMapping.Collect(_arm, parent, map, post.SourceRow);

            // Grid rows are paired and trimmed on the first record only: all target grids hang on it.
            bool pairRows = post.IsUpdate && post.RecordNo == 1;
            HashSet<int>? pairedFrames = null;
            if (pairRows)
            {
                var pairing = _arm.PairGenMapGridRows(map, buffer);
                pairedFrames = pairing.PairedFrames;
                foreach (int frameNo in pairing.MarkedFrames)
                {
                    _validate.deletedRowsDict[frameNo] = true;
                }
            }

            _arm.ApplyGenMapBuffer(buffer, post.RecordNo);

            if (pairRows)
            {
                foreach (int frameNo in _arm.MarkGenMapStaleRows(map, buffer, pairedFrames))
                {
                    _validate.deletedRowsDict[frameNo] = true;
                }
            }

            OperationResult validation = await _validate.ValidateData();
            if (string.Equals(validation.Result, "Fail", StringComparison.OrdinalIgnoreCase))
            {
                string caption = string.IsNullOrEmpty(map.TargetCaption) ? map.TargetTransId : map.TargetCaption;
                throw new InvalidOperationException($"GenMap {map.Name} to {caption}: {validation.Message}");
            }

            // Rows ApplyGenMapBuffer removed from ARM: the same deletes, in the same order, before
            // the values (which already use the new row numbers) are copied.
            foreach (ArmStructDef.GenMapOp op in buffer.Ops.Where(o => o.Kind == ArmStructDef.GenMapOpKind.DeleteRow
                && (buffer.RecordCount == 1 || (o.AsGrid ? post.RecordNo == 1 : o.RowNo == post.RecordNo))))
            {
                if (op.AsGrid)
                {
                    await _store.DeleteRowAsync(op.FrameNo, op.RowNo);
                }
                else
                {
                    Log.Warning("GenMap {Map}: the removal of non-grid DC{FrameNo} of {Target} is not supported yet.",
                        map.Name, op.FrameNo, TransId);
                }
            }

            CopyArmValuesToStore(keepSavedAutoNumbers: post.IsUpdate);
            await DeleteMarkedRowsAsync();

            // The target save is written itself: neither held as an amendment nor starting PEG.
            _store.DoNotInitAmendment = true;
            _store.DoNotInitPeg = true;
            await _store.StoreChildTransAsync(map.Name, post.SourceId, post.SourcePrimaryId);
            return buffer;
        }

        /// <summary>Grid rows the mapping marked with row action delete, highest row first.</summary>
        private async Task DeleteMarkedRowsAsync()
        {
            foreach (var frame in _arm.Frames.Where(f => f.AsGrid))
            {
                for (int row = _arm.GetRowCount(frame.FrameNo); row >= 1; row--)
                {
                    if (string.Equals(_arm.GetRowAction(frame.FrameNo, row), "delete", StringComparison.OrdinalIgnoreCase))
                    {
                        await DeleteRowAsync(frame.FrameNo, row);
                    }
                }
            }
        }

        /// <summary>The values ARM holds after submit and validation (expressions included) into the store data.</summary>
        /// <param name="keepSavedAutoNumbers">
        /// ARM's validation draws a new number for autogenerate fields; a saved record keeps its own.
        /// </param>
        private void CopyArmValuesToStore(bool keepSavedAutoNumbers = false)
        {
            foreach (ArmFieldRec rec in _arm.FieldList ?? new List<ArmFieldRec>())
            {
                if (rec.RowNo <= 0 || _store.StructDef.GetField(rec.FieldName) == null)
                {
                    continue;
                }

                if (_store.GetFieldRec(rec.FieldName, rec.RowNo) is StoreFieldRec current
                    && current.Value == rec.Value && current.IdValue == rec.IdValue)
                {
                    continue;
                }

                if (keepSavedAutoNumbers
                    && _store.GetFieldRec(rec.FieldName, rec.RowNo) is StoreFieldRec { RecordId: > 0 } saved
                    && !string.IsNullOrEmpty(saved.Value)
                    && string.Equals(_store.StructDef.GetField(rec.FieldName)?.ModeOfEntry, "autogenerate", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                _store.SubmitValue(rec.FieldName, rec.RowNo, rec.Value, rec.OldValue, rec.IdValue, rec.OldIdValue, rec.RecordId);
            }
        }

        private string SavedJson() =>
            new JsonObject
            {
                ["result"] = new JsonArray(new JsonObject
                {
                    ["message"] = "Saved",
                    ["recordid"] = RecordIdText(_store.LastSavedRecordId),
                }),
            }.ToJsonString();

        private static Dictionary<string, string> Row(
            Dictionary<string, Dictionary<string, Dictionary<string, string>>> data, int frameNo, int rowNo)
        {
            string dc = "dc" + frameNo.ToString(CultureInfo.InvariantCulture);
            if (!data.TryGetValue(dc, out Dictionary<string, Dictionary<string, string>>? rows))
            {
                rows = new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);
                data[dc] = rows;
            }

            string rowKey = "row" + rowNo.ToString(CultureInfo.InvariantCulture);
            if (!rows.TryGetValue(rowKey, out Dictionary<string, string>? row))
            {
                row = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                rows[rowKey] = row;
            }

            return row;
        }

        private static string RecordIdText(double recordId) => ((long)recordId).ToString(CultureInfo.InvariantCulture);

        /// <summary>The parser variable type of a field ('c' when it is not a form field).</summary>
        private static string ParserType(TField? field) =>
            field == null || string.IsNullOrEmpty(field.DataType) ? "c" : field.DataType.Substring(0, 1).ToLowerInvariant();

        private static void ThrowOnError(string result, string step)
        {
            if (result != null && result.StartsWith("Error", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException($"{step}: {result}");
            }
        }
    }
}
