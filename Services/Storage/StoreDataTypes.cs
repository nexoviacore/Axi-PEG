using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace AxPeg.Services.Storage
{
    /// <summary>TFieldRec: one field value of one row held by the store data.</summary>
    public sealed class FieldRec
    {
        public string TableName { get; set; } = string.Empty;
        public string FieldName { get; set; } = string.Empty;
        public string DataType { get; set; } = string.Empty;

        /// <summary>RowNo: 1-based row; -1 once the row is deleted (OldRow keeps the row it had).</summary>
        public int RowNo { get; set; }

        public string Value { get; set; } = string.Empty;
        public double IdValue { get; set; }
        public string OldValue { get; set; } = string.Empty;
        public double OldIdValue { get; set; }
        public int FrameNo { get; set; }
        public double RecordId { get; set; }

        /// <summary>PrimaryTable: 'a' primary table, 'b' other table, 'x' sub-grid (popup) frame.</summary>
        public char PrimaryTable { get; set; }

        public int Orders { get; set; }
        public int OldRow { get; set; }
        public bool SourceKey { get; set; }
        public int ParentRowNo { get; set; }
        public int OldParentRow { get; set; }

        /// <summary>ZeroValue: false when a numeric value was submitted empty (stored as '0').</summary>
        public bool ZeroValue { get; set; }

        public bool AutoValue { get; set; }
        public bool ClientNotify { get; set; }
        public StructField? Fld { get; set; }

        /// <summary>WebValue / EncryptValue: the submitted web value, kept to build the changed-rows JSON.</summary>
        public string WebValue { get; set; } = string.Empty;
        public string EncryptValue { get; set; } = string.Empty;
    }

    /// <summary>TRowRec: maps a grid row between screen grid (Sg), page (Pg) and store data (Sd) numbering.</summary>
    public sealed class RowRec
    {
        public int FrmNo { get; set; }
        public int SgRow { get; set; }
        public int PgRow { get; set; }
        public int SdRow { get; set; }
        public int PPgRow { get; set; }
    }

    /// <summary>pFieldData (uMDMap): a field value handed to the map definition.</summary>
    public sealed class FieldData
    {
        public string Value { get; set; } = string.Empty;
        public string OldValue { get; set; } = string.Empty;
        public string DataType { get; set; } = string.Empty;
        public double Id { get; set; }
        public double OldId { get; set; }
        public string Table { get; set; } = string.Empty;
    }

    /// <summary>
    /// TMDMap (uMDMap, not in PegModulesPascal): the map definitions that post a transaction's
    /// rows into other transactions. TStoreData assigned its callbacks before each call.
    /// </summary>
    public interface IStoreDataMDMap
    {
        string CompanyName { get; set; }

        /// <summary>MDMap.GetFieldData := GetFieldData; MDMap.GetRowCount := GetRowCount; MDMap.NewTrans := NewTrans.</summary>
        void Bind(Action<string, int, FieldData> getFieldData, Func<int, int> getRowCount, bool newTrans);

        /// <summary>MDMap.DeleteRow(transtype, frameno, row).</summary>
        Task DeleteRowAsync(string transType, int frameNo, int row);
    }

    /// <summary>
    /// The Axpert session settings TStoreData read from dbm.gf. MaxRecId is the width of a
    /// record id in RecordIdList entries: SetParentDocId reads the table name from column 24,
    /// after a 3-character frame, a 5-character row and the record id, so the width is 15.
    /// </summary>
    public sealed class StoreDataSettings
    {
        /// <summary>gf.isservice: the store data runs inside the web service (tracks inserted/deleted rows).</summary>
        public bool IsService { get; set; } = true;

        /// <summary>gf.ShortDateFormat.DateSeparator.</summary>
        public char DateSeparator { get; set; } = '/';

        /// <summary>gf.ShortDateFormat in Delphi syntax, used by StrToDateTime.</summary>
        public string ShortDateFormat { get; set; } = "dd/mm/yyyy";

        public int MaxRecId { get; set; } = 15;

        /// <summary>gf.MobileWSFlag: the mobile web service (skips the primary table column probe).</summary>
        public bool MobileWSFlag { get; set; }

        /// <summary>gf.ServiceName: the running Axpert service.</summary>
        public string ServiceName { get; set; } = string.Empty;

        /// <summary>Connection.MsDBverno: 'Above 2012' casts MS SQL text columns when loading.</summary>
        public string MsDbVerNo { get; set; } = string.Empty;

        /// <summary>gf.MsSql_Unicode_Char: the prefix of the cast type ('n' for ntext).</summary>
        public string MsSqlUnicodeChar { get; set; } = string.Empty;

        /// <summary>gf.sqllower: the lowercase function of the database.</summary>
        public string SqlLower { get; set; } = "lower";
    }

    /// <summary>EDataBaseError raised by the store data.</summary>
    public sealed class StoreDataException : Exception
    {
        public StoreDataException(string message) : base(message)
        {
        }

        public StoreDataException(string message, Exception inner) : base(message, inner)
        {
        }
    }

    /// <summary>
    /// TStringList as the store data used it for name=value lists (ins_del_rows,
    /// subgrid_del_recid_list): unsorted, case-insensitive IndexOf and IndexOfName.
    /// </summary>
    public sealed class DelphiStringList
    {
        public List<string> Items { get; } = new();

        public int Count => Items.Count;

        public string this[int index]
        {
            get => Items[index];
            set => Items[index] = value;
        }

        public void Add(string value) => Items.Add(value);

        public void Clear() => Items.Clear();

        public int IndexOf(string value) => Items.FindIndex(item => string.Equals(item, value, StringComparison.OrdinalIgnoreCase));

        /// <summary>Names[i]: the text before the first '=' ('' when there is none).</summary>
        public string Name(int index)
        {
            int separator = Items[index].IndexOf('=');
            return separator >= 0 ? Items[index].Substring(0, separator) : string.Empty;
        }

        /// <summary>ValueFromIndex[i]: the text after the first '='.</summary>
        public string ValueFromIndex(int index)
        {
            int separator = Items[index].IndexOf('=');
            return separator >= 0 ? Items[index].Substring(separator + 1) : string.Empty;
        }

        public int IndexOfName(string name)
        {
            for (int i = 0; i < Items.Count; i++)
            {
                if (string.Equals(Name(i), name, StringComparison.OrdinalIgnoreCase))
                {
                    return i;
                }
            }

            return -1;
        }
    }

    public static class DelphiList
    {
        /// <summary>
        /// TList.Sort: the Delphi RTL quicksort. It is not stable, so records that compare equal
        /// keep the order this algorithm leaves them in, which List.Sort would not reproduce.
        /// </summary>
        public static void QuickSort<T>(List<T> list, Comparison<T> compare)
        {
            if (list.Count > 1)
            {
                QuickSort(list, 0, list.Count - 1, compare);
            }
        }

        private static void QuickSort<T>(List<T> list, int left, int right, Comparison<T> compare)
        {
            int i;
            do
            {
                i = left;
                int j = right;
                T pivot = list[(left + right) >> 1];
                do
                {
                    while (compare(list[i], pivot) < 0)
                    {
                        i++;
                    }

                    while (compare(list[j], pivot) > 0)
                    {
                        j--;
                    }

                    if (i <= j)
                    {
                        if (i != j)
                        {
                            (list[i], list[j]) = (list[j], list[i]);
                        }

                        i++;
                        j--;
                    }
                }
                while (i <= j);

                if (left < j)
                {
                    QuickSort(list, left, j, compare);
                }

                left = i;
            }
            while (i < right);
        }
    }
}
