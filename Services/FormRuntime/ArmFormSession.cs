using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using System.Xml.Linq;
using AxParserApp;
using AxPeg.Repositories.Interfaces;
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
    /// One TDbCall on the ARM form libraries: the ported <see cref="StoreData"/> loads and saves
    /// the record on AxPeg's connection; the ARM StructDef, parser and Validate hold the same
    /// values so expressions and field validation run as in Axpert. Values flow
    /// StoreData → ARM on load, request → ARM on submit (where ARM validates each field and runs
    /// its expressions), and ARM → StoreData just before the save.
    /// </summary>
    public sealed class ArmFormSession : IAxAmendFormSession
    {
        private readonly ArmStructDef _arm;
        private readonly AxParser _parser;
        private readonly Validate _validate;
        private readonly StoreData _store;
        private readonly IAxPegRepository _db;
        private bool _loaded;

        public ArmFormSession(string transId, ArmStructDef arm, AxParser parser, Validate validate, StoreData store, IAxPegRepository db)
        {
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
        public StoreData Store => _store;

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
        /// </summary>
        public async Task DeleteRowAsync(int frameNo, int rowNo)
        {
            await _store.DeleteRowAsync(frameNo, rowNo);
            _arm.DeleteRow(frameNo, rowNo);
        }

        /// <summary>StoreData.SubmitValue, applied to the ARM definition too (see <see cref="DeleteRowAsync"/>).</summary>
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
        /// the caller's transaction. Returns the save result JSON; a validation failure is
        /// raised, as in the Pascal (raise dbCall.ErrorStr), so the calling action stops.
        /// </summary>
        public async Task<string> ValidateAndSaveAsync(bool initPEG, bool splitResult)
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
            await _store.StoreTransAsync();
            return SavedJson();
        }

        /// <summary>
        /// TASBPegObj.CallValidateAndSave: the same in its own transaction. Intentional parity
        /// deviation (ADR 0007): a failed save is rolled back instead of leaving partial writes.
        /// The error is raised, so the calling action stops.
        /// </summary>
        public async Task<string> ValidateAndSaveInOwnTransactionAsync(bool callFromAcceptAmend, bool splitResult)
        {
            await _db.BeginTransactionAsync();
            try
            {
                string result = await ValidateAndSaveAsync(callFromAcceptAmend, splitResult);
                await _db.CommitTransactionAsync();
                return result;
            }
            catch (Exception ex)
            {
                Log.Error(ex, "CallValidateAndSave of {TransId} failed.", TransId);
                try
                {
                    await _db.RollbackTransactionAsync();
                }
                catch (Exception rollbackEx)
                {
                    // Keep the save error: it is the one the caller must see.
                    Log.Error(rollbackEx, "Rollback of the save of {TransId} failed.", TransId);
                }

                throw;
            }
        }

        /// <summary>The values ARM holds after submit and validation (expressions included) into the store data.</summary>
        private void CopyArmValuesToStore()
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
