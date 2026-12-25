using System;
using System.Collections.Generic;
using System.Linq;

namespace AxPeg.Services.Storage
{
    /// <summary>
    /// The parts of TStructDef (uStructDef, not in PegModulesPascal) that TStoreData reads.
    /// Reconstructed from its usage in uStoredata 2.pas; every member name follows the Pascal.
    /// The form runtime that loads a form definition fills it.
    /// </summary>
    public sealed class StructDef
    {
        public string TransId { get; set; } = string.Empty;

        /// <summary>structdef.SchemaName: the table-name prefix (TStoreData.CompanyName).</summary>
        public string SchemaName { get; set; } = string.Empty;

        /// <summary>structdef.flds, in definition order.</summary>
        public List<StructField> Flds { get; } = new();

        /// <summary>structdef.frames; frame n is Frames[n - 1].</summary>
        public List<StructFrame> Frames { get; } = new();

        public bool QuickLoad { get; set; }
        public string NoChange { get; set; } = string.Empty;
        public string DelControl { get; set; } = string.Empty;

        /// <summary>structdef.tables: comma list of the form's tables.</summary>
        public string Tables { get; set; } = string.Empty;

        public bool IsPegAttached { get; set; }
        public bool IsAmendmentEnabled { get; set; }

        /// <summary>TrackAllFields: track changes records every field, not only those in TRACKFIELDS.</summary>
        public bool TrackAllFields { get; set; }

        /// <summary>HasAutoGenFields: the form has auto-numbered fields (Sequence table).</summary>
        public bool HasAutoGenFields { get; set; }

        /// <summary>treetables / treeparents: comma lists of tree link tables and the field holding each parent.</summary>
        public string TreeTables { get; set; } = string.Empty;
        public string TreeParents { get; set; } = string.Empty;

        /// <summary>HasImgPath: images are stored as files under a path (dcN_imagepath fields), not in image tables.</summary>
        public bool HasImgPath { get; set; }

        /// <summary>structdef.XML: the form definition XML; PushSaveDataToQueue reads its a31 save-mode node.</summary>
        public string Xml { get; set; } = string.Empty;

        /// <summary>ImgFldList: 'fieldname=type' per image field; type 'i' is not kept in an image table.</summary>
        public List<string> ImgFldList { get; } = new();

        /// <summary>structdef.GetField: the field with this name (case-insensitive), or null.</summary>
        public StructField? GetField(string fieldName) =>
            Flds.FirstOrDefault(field => string.Equals(field.FieldName, fieldName, StringComparison.OrdinalIgnoreCase));

        /// <summary>structdef.GetFieldIndex: the index of the field in Flds, or -1.</summary>
        public int GetFieldIndex(string fieldName) =>
            Flds.FindIndex(field => string.Equals(field.FieldName, fieldName, StringComparison.OrdinalIgnoreCase));

        /// <summary>structdef.GetFrame: the frame with this number.</summary>
        public StructFrame GetFrame(int frameNo) =>
            Frames.FirstOrDefault(frame => frame.FrameNo == frameNo)
            ?? throw new ArgumentOutOfRangeException(nameof(frameNo), $"Frame {frameNo} is not defined.");

        /// <summary>
        /// structdef.flds.sort(sortfldsload): uStructDef is not in the sources. LoadTrans needs the
        /// fields of one table next to each other, the primary (first frame's) table first, so
        /// fields are grouped by the first frame of their table. Fields without a table are
        /// grouped by their own frame and follow the table fields of that group. Within a group
        /// the frame and then the definition order decide. A definition whose tables do not
        /// interleave keeps its order, which matters because LoadTrans calls RowCount (which
        /// walks frame StartIndex ranges) before the order is restored. The sort is stable.
        /// </summary>
        public void SortFldsLoad()
        {
            var firstFrameOfTable = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (StructField field in Flds)
            {
                if (field.TableName != string.Empty &&
                    (!firstFrameOfTable.TryGetValue(field.TableName, out int frame) || field.FrameNo < frame))
                {
                    firstFrameOfTable[field.TableName] = field.FrameNo;
                }
            }

            List<StructField> sorted = Flds
                .Select((field, index) => (field, index))
                .OrderBy(x => x.field.TableName == string.Empty ? x.field.FrameNo : firstFrameOfTable[x.field.TableName])
                .ThenBy(x => x.field.TableName == string.Empty)
                .ThenBy(x => x.field.FrameNo)
                .ThenBy(x => x.index)
                .Select(x => x.field)
                .ToList();
            _defaultOrder ??= new List<StructField>(Flds);
            Flds.Clear();
            Flds.AddRange(sorted);
        }

        /// <summary>
        /// structdef.flds.sort(sortfldsDefault): restores the definition order, which frame
        /// StartIndex and FieldCount refer to.
        /// </summary>
        public void SortFldsDefault()
        {
            if (_defaultOrder == null)
            {
                return;
            }

            Flds.Clear();
            Flds.AddRange(_defaultOrder);
            _defaultOrder = null;
        }

        private List<StructField>? _defaultOrder;
    }

    /// <summary>pFld: one field of the form definition.</summary>
    public sealed class StructField
    {
        public string FieldName { get; set; } = string.Empty;

        /// <summary>Caption: the field's label, written to the change history.</summary>
        public string Caption { get; set; } = string.Empty;

        public int FrameNo { get; set; }
        public string TableName { get; set; } = string.Empty;

        /// <summary>Hidden: the field is not shown on the form (handed to AxPEG as structdef.flds).</summary>
        public bool Hidden { get; set; }

        /// <summary>DataType: 'c', 'n', 'd', 't', 'i' (image) ...; lowercase.</summary>
        public string DataType { get; set; } = "c";

        /// <summary>AsGrid: the field belongs to a grid frame (rows &gt; 1).</summary>
        public bool AsGrid { get; set; }

        /// <summary>SourceKey: the field stores the id of a source record (IdValue).</summary>
        public bool SourceKey { get; set; }

        public int OrderNo { get; set; }
        public int Dec { get; set; }

        /// <summary>CurDec: the maximum decimals of a currency field.</summary>
        public int CurDec { get; set; }

        public bool EncryptValue { get; set; }
        public string CustType { get; set; } = string.Empty;
        public string CField { get; set; } = string.Empty;
        public string CExp { get; set; } = string.Empty;
        public string SourceTable { get; set; } = string.Empty;
        public string SourceField { get; set; } = string.Empty;
        public string ModeOfEntry { get; set; } = string.Empty;
        public string ComponentType { get; set; } = string.Empty;

        /// <summary>
        /// DataRows: indexes into TStoreData.FieldList of this field's records. Owned by the
        /// store data (rebuilt by AfterSort), as the Pascal kept it on the shared definition.
        /// </summary>
        public List<int> DataRows { get; } = new();
    }

    /// <summary>pFrm: one frame (dc) of the form definition.</summary>
    public sealed class StructFrame
    {
        public int FrameNo { get; set; }
        public string TableName { get; set; } = string.Empty;

        /// <summary>Caption: the frame's (dc's) caption, stored with each amended field.</summary>
        public string Caption { get; set; } = string.Empty;

        /// <summary>StartIndex / FieldCount: the frame's fields in StructDef.Flds.</summary>
        public int StartIndex { get; set; }
        public int FieldCount { get; set; }

        public bool HasDataRows { get; set; }

        /// <summary>Popup / PopParent: a sub-grid frame and the frame it pops up from.</summary>
        public bool Popup { get; set; }
        public int PopParent { get; set; }
    }
}
