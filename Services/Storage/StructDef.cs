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

        /// <summary>structdef.GetField: the field with this name (case-insensitive), or null.</summary>
        public StructField? GetField(string fieldName) =>
            Flds.FirstOrDefault(field => string.Equals(field.FieldName, fieldName, StringComparison.OrdinalIgnoreCase));

        /// <summary>structdef.GetFieldIndex: the index of the field in Flds, or -1.</summary>
        public int GetFieldIndex(string fieldName) =>
            Flds.FindIndex(field => string.Equals(field.FieldName, fieldName, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>pFld: one field of the form definition.</summary>
    public sealed class StructField
    {
        public string FieldName { get; set; } = string.Empty;
        public int FrameNo { get; set; }
        public string TableName { get; set; } = string.Empty;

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

        /// <summary>StartIndex / FieldCount: the frame's fields in StructDef.Flds.</summary>
        public int StartIndex { get; set; }
        public int FieldCount { get; set; }

        public bool HasDataRows { get; set; }

        /// <summary>Popup / PopParent: a sub-grid frame and the frame it pops up from.</summary>
        public bool Popup { get; set; }
        public int PopParent { get; set; }
    }
}
