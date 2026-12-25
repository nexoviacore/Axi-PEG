using System.Data;
using AxPeg.Lib.Interfaces;
using AxPeg.Repositories.Interfaces;
using AxPeg.Services.Storage;
using Moq;
using Xunit;

namespace AxPeg.Tests
{
    /// <summary>
    /// Smoke tests for the uStoredata 2.pas port, group 1: the in-memory field and row store.
    /// </summary>
    public class FormDataStoreTests
    {
        private readonly List<string> _queries = new();
        private readonly Mock<IAxPegRepository> _db = new();

        /// <summary>
        /// A leave form: frame 1 (header, table leave), frame 2 (grid, table leavedays) and
        /// frame 3 (popup sub-grid of frame 2, table leaveslots).
        /// </summary>
        private static StructDef LeaveForm()
        {
            var def = new StructDef { TransId = "lvreq", Tables = "leave,leavedays,leaveslots" };
            def.Flds.Add(new StructField { FieldName = "docno", FrameNo = 1, TableName = "leave", DataType = "c", OrderNo = 1 });
            def.Flds.Add(new StructField { FieldName = "fromdate", FrameNo = 1, TableName = "leave", DataType = "d", OrderNo = 2 });
            def.Flds.Add(new StructField { FieldName = "days", FrameNo = 2, TableName = "leavedays", DataType = "n", AsGrid = true, OrderNo = 3 });
            def.Flds.Add(new StructField { FieldName = "remark", FrameNo = 2, TableName = "leavedays", DataType = "c", AsGrid = true, OrderNo = 4 });
            def.Flds.Add(new StructField { FieldName = "slot", FrameNo = 3, TableName = "leaveslots", DataType = "c", AsGrid = true, OrderNo = 5 });
            def.Flds.Add(new StructField { FieldName = "amount", FrameNo = 1, TableName = "leave", DataType = "n", OrderNo = 6, CurDec = 2, Dec = 2 });
            def.Frames.Add(new StructFrame { FrameNo = 1, TableName = "leave", StartIndex = 0, FieldCount = 2 });
            def.Frames.Add(new StructFrame { FrameNo = 2, TableName = "leavedays", StartIndex = 2, FieldCount = 2 });
            def.Frames.Add(new StructFrame { FrameNo = 3, TableName = "leaveslots", StartIndex = 4, FieldCount = 1, Popup = true, PopParent = 2 });
            return def;
        }

        private FormDataStore CreateStore(StructDef? def = null, IFormDataStoreMDMap? mdMap = null)
        {
            _db.Setup(d => d.GetDbTypeAsync()).ReturnsAsync("postgre");
            _db.Setup(d => d.ExecuteQueryAsync(It.IsAny<string>()))
                .Callback((string sql) => _queries.Add(sql))
                .ReturnsAsync(() =>
                {
                    var probe = new DataTable();
                    probe.Columns.Add("leaveid");
                    probe.Columns.Add("createdon");
                    probe.Columns.Add("UserName");
                    return probe;
                });
            var store = new FormDataStore(_db.Object, Mock.Of<IAxRuntime>(), def ?? LeaveForm(), "lvreq", new FormDataStoreSettings(), mdMap);
            store.SetParentFrames();
            return store;
        }

        private static async Task<FormDataStore> WithPrimaryTable(FormDataStore store)
        {
            await store.SetPrimaryTableNameAsync("leave");
            return store;
        }

        [Fact]
        public async Task SetPrimaryTableName_ProbesTheAuditColumns()
        {
            FormDataStore store = await WithPrimaryTable(CreateStore());

            Assert.Equal("select * from leave where leaveid=0", _queries.Single());
            Assert.True(store.IsCreatedOnDefined);
            Assert.True(store.IsUserNameDefined);
            Assert.False(store.IsModifiedOnDefined);
            Assert.True(store.IsCancelDefined);
        }

        [Fact]
        public async Task SubmitValue_StoresRecordsWithTableFlagsAndNumberRules()
        {
            FormDataStore store = await WithPrimaryTable(CreateStore());

            store.SubmitValue("docno", 5, "LV-1", "", 0, 0, 0);
            store.SubmitValue("days", 2, "1,200.5", "", 0, 0, 0);
            store.SubmitValue("remark", 2, "", "", 0, 0, 0);
            store.SubmitValue("slot", 1, "AM", "", 0, 0, 0);
            store.SubmitValue("days", 3, "", "", 0, 0, 0);

            FieldRec docNo = store.GetFieldRec("docno", 1)!;
            Assert.Equal('a', docNo.PrimaryTable);
            Assert.Equal("LEAVE", docNo.TableName);
            Assert.Equal("1200.5", store.GetFieldValue("days", 2));
            Assert.Equal('b', store.GetFieldRec("days", 2)!.PrimaryTable);
            Assert.Equal('x', store.GetFieldRec("slot", 1)!.PrimaryTable);
            FieldRec emptyDays = store.GetFieldRec("days", 3)!;
            Assert.Equal("0", emptyDays.Value);
            Assert.False(emptyDays.ZeroValue);
            Assert.Equal("0", emptyDays.OldValue);
            Assert.Equal(new[] { 1, 4 }, store.StructDef.GetField("days")!.DataRows);
            Assert.Equal("DC2=i2,i3,", store.InsDelRows[0]);
        }

        [Fact]
        public void SubmitValue_KeepsUnknownFieldsOnlyForTableIds()
        {
            FormDataStore store = CreateStore();

            store.SubmitValue("leavedaysid", 1, "77", "", 0, 0, 0);
            store.SubmitValue("unknown", 1, "x", "", 0, 0, 0);

            Assert.Equal("77", store.GetFieldValue("leavedaysid", 1));
            Assert.Equal(-1, store.GetFieldFirstIndex("unknown"));
        }

        [Fact]
        public void SetFieldValue_ClearsDatesUpTo1900AndRejectsInvalidDates()
        {
            FormDataStore store = CreateStore();

            store.SubmitValue("fromdate", 1, "01/01/1900", "", 0, 0, 0);
            Assert.Equal(string.Empty, store.GetFieldValue("fromdate", 1));

            store.SubmitValue("fromdate", 1, "15/03/2026", "", 0, 0, 0);
            Assert.Equal("15/03/2026", store.GetFieldValue("fromdate", 1));

            Assert.Throws<FormatException>(() => store.SubmitValue("fromdate", 1, "31/02/2026", "", 0, 0, 0));
        }

        [Fact]
        public async Task DeleteRow_MarksTheRowAndItsSubGridRowsAndTellsTheMap()
        {
            var mdMap = new Mock<IFormDataStoreMDMap>();
            FormDataStore store = await WithPrimaryTable(CreateStore(mdMap: mdMap.Object));
            store.SetFieldValue("days", "n", "leavedays", "1", "", 1, 0, 0, 2, 501, false);
            store.SetFieldValue("days", "n", "leavedays", "2", "", 2, 0, 0, 2, 502, false);
            store.SetFieldValue("days", "n", "leavedays", "3", "", 3, 0, 0, 2, 503, false);
            store.SetFieldValue("slot", "c", "leaveslots", "AM", "", 1, 0, 0, 3, 601, false);
            store.SetParentRowNo("slot", 1, 2);
            store.InsDelRows.Clear();

            await store.DeleteRowAsync(2, 2);

            Assert.Equal("1", store.GetFieldValue("days", 1));
            Assert.Equal("3", store.GetFieldValue("days", 2));
            FieldRec deleted = store.FieldList.Single(rec => rec.Value == "2");
            Assert.Equal(-1, deleted.RowNo);
            Assert.Equal(2, deleted.OldRow);
            FieldRec slot = store.FieldList.Single(rec => rec.FieldName == "slot");
            Assert.Equal(-1, slot.RowNo);
            Assert.Equal(2, slot.OldParentRow);
            mdMap.Verify(m => m.DeleteRowAsync("lvreq", 2, 2), Times.Once);
            mdMap.Verify(m => m.DeleteRowAsync("lvreq", 3, 2), Times.Once);
            Assert.Equal(new[] { "DC2=d2,", "DC3=d1," }, store.InsDelRows.Items);
            // Only the deleted row's own record id is recorded, not those of its sub-grid rows.
            Assert.Equal(new[] { "DC2=502," }, store.SubgridDelRecidList.Items);
        }

        [Fact]
        public async Task DeleteRow_WithInit_RecordsTheWholeFrame()
        {
            FormDataStore store = await WithPrimaryTable(CreateStore());
            store.SetFieldValue("days", "n", "leavedays", "1", "", 1, 0, 0, 2, 0, false);
            store.InsDelRows.Clear();

            await store.DeleteRowAsync(2, 1, init: true);
            await store.DeleteRowAsync(2, 1, init: true);

            Assert.Equal(new[] { "DC2=d*," }, store.InsDelRows.Items);
        }

        [Fact]
        public void InsertFrameRow_MovesRowsAndPopupParents()
        {
            FormDataStore store = CreateStore();
            store.SetFieldValue("days", "n", "leavedays", "1", "", 1, 0, 0, 2, 0, false);
            store.SetFieldValue("days", "n", "leavedays", "2", "", 2, 0, 0, 2, 0, false);
            store.SetFieldValue("slot", "c", "leaveslots", "AM", "", 1, 0, 0, 3, 0, false);
            store.SetParentRowNo("slot", 1, 2);

            store.InsertFrameRow(2, 2);

            Assert.Equal("2", store.GetFieldValue("days", 3));
            Assert.Equal(3, store.FieldList.Single(rec => rec.FieldName == "slot").ParentRowNo);
            Assert.Equal(new[] { 0, 1 }, store.StructDef.GetField("days")!.DataRows);
        }

        [Fact]
        public void SortFieldListLoad_OrdersByFrameRowAndFieldOrder()
        {
            FormDataStore store = CreateStore();
            store.SetFieldValue("remark", "c", "leavedays", "r2", "", 2, 0, 0, 2, 0, false);
            store.SetFieldValue("days", "n", "leavedays", "2", "", 2, 0, 0, 2, 0, false);
            store.SetFieldValue("docno", "c", "leave", "LV", "", 1, 0, 0, 1, 0, false);
            store.SetFieldValue("days", "n", "leavedays", "1", "", 1, 0, 0, 2, 0, false);

            DelphiList.QuickSort(store.FieldList, FormDataStore.SortFieldListLoad);

            Assert.Equal(new[] { "docno", "days", "days", "remark" }, store.FieldList.Select(rec => rec.FieldName));
            Assert.Equal(new[] { 1, 1, 2, 2 }, store.FieldList.Select(rec => rec.RowNo));
        }

        [Fact]
        public void RecordIdList_ReadsTheFixedWidthEntries()
        {
            FormDataStore store = CreateStore();
            store.RecordIdList.Add("2  " + "3    " + "1234567890123  " + "leavedays");

            store.SetParentDocId("leavedays", 3);

            Assert.Equal(1234567890123, store.GetParentDocId(2, 3));
            Assert.Equal(1234567890123, store.GetParentDocId(3, 1));
            Assert.Equal(3, store.GetParentRowNo(2, 1234567890123));
            Assert.Equal(0, store.GetParentDocId(4, 1));
        }

        [Fact]
        public void SetCurrencyDec_AppliesDecimalsAndRejectsTooMany()
        {
            FormDataStore store = CreateStore();
            var refreshed = new List<string>();
            store.RefreshCurrencyFld = field => refreshed.Add(field.FieldName);

            store.SubmitValue("axpcurrencydec", 1, "2,amount", "", 0, 0, 0); // not a form field: dropped
            Assert.Empty(refreshed);

            store.SetFieldValue("axpcurrencydec", "c", "leave", "1,amount", "", 1, 0, 0, 1, 0, false);

            Assert.Equal(1, store.StructDef.GetField("amount")!.Dec);
            Assert.Equal(new[] { "amount" }, refreshed);
            var ex = Assert.Throws<InvalidOperationException>(() => store.SetCurrencyDec("3,amount", 1));
            Assert.StartsWith("amount field should not have decimal value", ex.Message);
            Assert.Throws<InvalidOperationException>(() => store.SetCurrencyDec("x,amount", 1));
        }

        [Fact]
        public void GetBreakupCumilation_SumsLiveSubGridRows()
        {
            FormDataStore store = CreateStore();
            store.SetFieldValue("hours", "n", "leaveslots", "1.5", "", 1, 0, 0, 3, 0, false);
            store.SetFieldValue("hours", "n", "leaveslots", "2", "", 2, 0, 0, 3, 0, false);
            store.SetFieldValue("hours", "c", "leaveslots", "", "", 3, 0, 0, 3, 0, false);
            store.SetFieldValue("hours", "n", "leaveslots", "9", "", 4, 0, 0, 3, 0, false);
            foreach (int row in new[] { 1, 2, 3 })
            {
                store.SetParentRowNo("hours", row, 1);
            }

            store.FieldList.Single(rec => rec.RowNo == 4).ParentRowNo = 2;

            Assert.Equal(3.5m, store.GetBreakupCumilation(3, 1, "HOURS"));
            Assert.Equal("0", store.GetFieldValue("hours", 3));
        }

        [Fact]
        public void RowMaps_InsertDeleteAndTranslate()
        {
            FormDataStore store = CreateStore();
            store.AddRowRec(2, 0, 1, 1, 0);
            store.AddRowRec(2, 1, 2, 2, 0);
            store.InsertRowRec(2, 1, 5, 5, 0);

            Assert.Equal(5, store.Sg2Pg(2, 1));
            Assert.Equal(3, store.Sg2Pg(2, 2));
            Assert.Equal(2, store.Sd2Sg(2, 3));

            store.DeleteRowRec(2, 1);

            Assert.Equal(2, store.Sg2Pg(2, 1));
            Assert.Equal(-1, store.Sg2Pg(2, 2));
            Assert.Equal(2, store.GetSubRowCount(2, 0));
        }

        [Fact]
        public void GetFieldData_ServesPseudoFieldsAndFallsBackToRowOne()
        {
            FormDataStore store = CreateStore();
            store.NewTrans = true;
            store.SetFieldValue("docno", "c", "leave", "LV-1", "", 1, 0, 0, 1, 0, false);
            var data = new FieldData();

            store.GetFieldData("__autodec", 1, data);
            Assert.Equal(("-1", "0", "n"), (data.Value, data.OldValue, data.DataType));

            store.GetFieldData("docno", 4, data);
            Assert.Equal(("LV-1", "LEAVE"), (data.Value, data.Table));
        }
    }
}
