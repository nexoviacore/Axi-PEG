using System.Collections.Generic;
using System.Linq;
using AxPeg.Services.Peg;
using AxPeg.Services.Peg.Actions;
using AxPeg.Services.Storage;
using AxStructDef.Models;
using ArmStructDef = AxStructDef.StructDef;

namespace AxPeg.Services.FormRuntime
{
    /// <summary>
    /// Copies an ARM form definition (AxStructDef.StructDef, ARM's .NET TStructDef) into the
    /// definition shapes AxPeg uses: <see cref="StructDef"/> for the ported TStoreData and
    /// <see cref="PegStructInfo"/> for the actions. Member names follow the Pascal on both sides.
    /// </summary>
    public static class ArmStructDefMapper
    {
        public static StructDef ToStoreStructDef(ArmStructDef arm, string transId)
        {
            TStruct? s = arm.Struct;
            var sdef = new StructDef
            {
                TransId = s?.TransId is { Length: > 0 } id ? id : transId,
                SchemaName = arm.CompanyName ?? string.Empty,
                NoChange = s?.NoChange ?? string.Empty,
                DelControl = s?.DelControl ?? string.Empty,
                Tables = string.Join(",", arm.Tables ?? new List<string>()),
                IsPegAttached = s?.IsPegAttached ?? false,
                IsAmendmentEnabled = s?.IsAmendmentEnabled ?? false,
                TrackAllFields = s?.TrackAllFields ?? false,
                HasAutoGenFields = arm.HasAutoGenFields,
                TreeTables = s?.TreeTables ?? string.Empty,
                TreeParents = s?.TreeParents ?? string.Empty,
                HasImgPath = arm.HasImgPath,
            };

            sdef.ImgFldList.AddRange(arm.ImgFldList ?? new List<string>());

            foreach (TField f in arm.Flds ?? new List<TField>())
            {
                sdef.Flds.Add(new StructField
                {
                    FieldName = f.FieldName,
                    Caption = f.Caption,
                    FrameNo = f.FrameNo,
                    TableName = f.Tablename,
                    Hidden = f.Hidden,
                    DataType = string.IsNullOrEmpty(f.DataType) ? "c" : f.DataType.ToLowerInvariant(),
                    AsGrid = f.AsGrid,
                    SourceKey = f.SourceKey,
                    OrderNo = f.OrderNo,
                    Dec = f.Dec,
                    CurDec = f.CurDec,
                    EncryptValue = f.EncryptValue,
                    CustType = f.CustType ?? string.Empty,
                    CField = f.CField,
                    CExp = f.Cexp ?? string.Empty,
                    SourceTable = f.Sourcetable,
                    SourceField = f.SourceField,
                    ModeOfEntry = f.ModeofEntry,
                    ComponentType = f.ComponentType,
                });
            }

            foreach (TFrame frame in arm.Frames ?? new List<TFrame>())
            {
                sdef.Frames.Add(new StructFrame
                {
                    FrameNo = frame.FrameNo,
                    TableName = frame.TableName,
                    Caption = frame.Caption ?? string.Empty,
                    StartIndex = frame.StartIndex,
                    FieldCount = frame.FieldCount,
                    HasDataRows = frame.HasDataRows,
                    Popup = frame.Popup,
                    PopParent = frame.PopParent,
                });
            }

            return sdef;
        }

        /// <summary>The definition facts the actions read (TstructDef.Create in TAxPEGActions).</summary>
        public static PegStructInfo ToStructInfo(ArmStructDef arm, string transId)
        {
            string primaryTable = !string.IsNullOrEmpty(arm.PrimaryTable)
                ? arm.PrimaryTable
                : arm.Frames?.FirstOrDefault()?.TableName ?? string.Empty;

            List<PegFormField> fields = (arm.Flds ?? new List<TField>())
                .Select(f => new PegFormField(f.FieldName, f.FrameNo, f.Hidden))
                .ToList();

            return new PegStructInfo(arm.Struct?.TransId is { Length: > 0 } id ? id : transId, primaryTable, fields)
            {
                IsAmendmentEnabled = arm.Struct?.IsAmendmentEnabled ?? false,
                IsPegAttached = arm.Struct?.IsPegAttached ?? false,
            };
        }
    }
}
