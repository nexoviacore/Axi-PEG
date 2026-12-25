using AxPeg.Services.Interfaces;
using System.Data;
using AxPeg.Lib.Interfaces;
using AxPeg.Repositories.Interfaces;
using AxPeg.Services.Storage;
using Moq;
using Xunit;

namespace AxPeg.Tests
{
    /// <summary>
    /// Smoke tests for the uStoredata 2.pas port, group 2: LoadTrans, LoadTransForWeb and the
    /// queries behind them. The repository answers each load query from in-memory tables.
    /// </summary>
    public class FormDataStoreLoadTests
    {
        private readonly List<string> _queries = new();
        private readonly Mock<IAxPegRepository> _db = new();
        private readonly Dictionary<string, DataTable> _tables = new();

        /// <summary>
        /// A leave form in definition order: frame 1 (leave: docno, fromdate, amount, empid as a
        /// source key on employee), frame 2 (grid leavedays: days, remark, and oldremark with no
        /// table) and frame 3 (popup sub-grid of frame 2, leaveslots: slot).
        /// </summary>
        private static StructDef LeaveForm()
        {
            var def = new StructDef { TransId = "lvreq", Tables = "leave,leavedays,leaveslots" };
            def.Flds.Add(new StructField { FieldName = "docno", FrameNo = 1, TableName = "leave", DataType = "c", OrderNo = 1 });
            def.Flds.Add(new StructField { FieldName = "fromdate", FrameNo = 1, TableName = "leave", DataType = "d", OrderNo = 2 });
            def.Flds.Add(new StructField { FieldName = "amount", FrameNo = 1, TableName = "leave", DataType = "n", Dec = 2, OrderNo = 3 });
            def.Flds.Add(new StructField { FieldName = "empid", FrameNo = 1, TableName = "leave", DataType = "c", SourceKey = true, SourceTable = "employee", SourceField = "empname", OrderNo = 4 });
            def.Flds.Add(new StructField { FieldName = "days", FrameNo = 2, TableName = "leavedays", DataType = "n", AsGrid = true, OrderNo = 5 });
            def.Flds.Add(new StructField { FieldName = "remark", FrameNo = 2, TableName = "leavedays", DataType = "c", AsGrid = true, OrderNo = 6, ModeOfEntry = "calculate", CExp = "days*2" });
            def.Flds.Add(new StructField { FieldName = "oldremark", FrameNo = 2, TableName = "", DataType = "c", AsGrid = true, OrderNo = 7 });
            def.Flds.Add(new StructField { FieldName = "slot", FrameNo = 3, TableName = "leaveslots", DataType = "c", AsGrid = true, OrderNo = 8 });
            def.Frames.Add(new StructFrame { FrameNo = 1, TableName = "leave", StartIndex = 0, FieldCount = 4 });
            def.Frames.Add(new StructFrame { FrameNo = 2, TableName = "leavedays", StartIndex = 4, FieldCount = 3 });
            def.Frames.Add(new StructFrame { FrameNo = 3, TableName = "leaveslots", StartIndex = 7, FieldCount = 1, Popup = true, PopParent = 2 });
            return def;
        }

        private static DataTable Table(string[] columns, params object?[][] rows)
        {
            var table = new DataTable();
            foreach (string column in columns)
            {
                table.Columns.Add(column, typeof(object));
            }

            foreach (object?[] row in rows)
            {
                table.Rows.Add(row.Select(value => value ?? DBNull.Value).ToArray());
            }

            return table;
        }

        private void SeedLeave(bool withHeader = true)
        {
            _tables["where leaveid=0"] = Table(new[] { "leaveid" });
            _tables["from LEAVE a"] = withHeader
                ? Table(new[] { "leaveid", "SourceId", "cancel", "cancelremarks", "docno", "fromdate", "amount", "empid" },
                    new object?[] { 101m, 0m, "F", null, "LV-1", new DateTime(2026, 1, 5), 12.5m, 7m })
                : Table(new[] { "leaveid", "SourceId", "cancel", "cancelremarks", "docno", "fromdate", "amount", "empid" });
            _tables["from LEAVEDAYS a"] = Table(new[] { "leavedaysid", "days", "remark", "leavedaysrow" },
                new object?[] { 201m, 1m, "first", 1 },
                new object?[] { 202m, 0.5m, "second", 2 });
            _tables["from LEAVESLOTS a"] = Table(new[] { "leaveslotsid", "ParentRecordId", "slot", "leaveslotsrow" },
                new object?[] { 301m, 202m, "AM", 1 });
            _tables["from EMPLOYEE"] = Table(new[] { "EMPNAME" }, new object?[] { "Asha" });
            _tables["from TRACKFIELDS"] = Table(new[] { "fieldname" }, new object?[] { "DOCNO" }, new object?[] { "Amount" });
        }

        private async Task<FormDataStore> CreateStore(StructDef? def = null)
        {
            _db.Setup(d => d.GetDbTypeAsync()).ReturnsAsync("postgre");
            _db.Setup(d => d.ExecuteQueryAsync(It.IsAny<string>()))
                .Callback((string sql) => _queries.Add(sql))
                .ReturnsAsync((string sql) => _tables.FirstOrDefault(t => sql.Contains(t.Key)).Value ?? new DataTable());
            var store = new FormDataStore(_db.Object, Mock.Of<IAxRuntime>(), def ?? LeaveForm(), "lvreq");
            store.SetParentFrames();
            await store.SetPrimaryTableNameAsync("leave");
            _queries.Clear();
            return store;
        }

        [Fact]
        public async Task LoadTrans_BuildsTheLoadQueriesFromTheDefinition()
        {
            SeedLeave();
            FormDataStore store = await CreateStore();

            await store.LoadTransAsync(101);

            Assert.Equal(new[]
            {
                "Select a.leaveid, a.SourceId , a.cancel, a.cancelremarks , a.docno, a.fromdate, a.amount, a.empid from LEAVE a where a.leaveid = 101",
                "Select EMPNAME from EMPLOYEE Where EMPLOYEEid = 7",
                "Select a.leavedaysid, a.days, a.remark,a.leavedaysrow from LEAVEDAYS a where a.leaveid = 101 Order by leavedaysrow",
                "Select a.leaveslotsid, a.ParentRecordId, a.slot,a.leaveslotsrow from LEAVESLOTS a where a.leaveid = 101 Order by leaveslotsrow",
            }, _queries);
        }

        [Fact]
        public async Task LoadTrans_LoadsValuesRowsRecordIdsAndParentRows()
        {
            SeedLeave();
            StructDef def = LeaveForm();
            FormDataStore store = await CreateStore(def);

            await store.LoadTransAsync(101);

            Assert.Equal("LV-1", store.GetFieldValue("docno", 1));
            Assert.Equal("05/01/2026", store.GetFieldValue("fromdate", 1));
            Assert.Equal("12.5", store.GetFieldValue("amount", 1));
            Assert.Equal("Asha", store.GetFieldValue("empid", 1));
            Assert.Equal(7, store.LastIdValue);
            Assert.Equal("0.5", store.GetFieldValue("days", 2));
            Assert.Equal("second", store.GetFieldValue("oldremark", 2));
            Assert.Equal(2, store.GetFieldRec("slot", 1)!.ParentRowNo);
            Assert.Equal(new[] { 1, 2, 1 }, store.RowCountList);
            Assert.Equal(202, store.GetRecordId(2, 2));
            Assert.Equal(1, store.GetParentRowNo(3, 301));
            Assert.All(def.Frames, frame => Assert.True(frame.HasDataRows));
            Assert.Equal("F", store.ChildDoc);
            Assert.False(store.Cancelled);
            Assert.Equal(101, store.LastSavedRecordId);

            // The definition order is back, and FieldList is in load order.
            Assert.Equal("oldremark", def.Flds[6].FieldName);
            Assert.Equal(new[] { 1, 1, 1, 1, 2, 2, 2, 2, 2, 2, 3 }, store.FieldList.Select(rec => rec.FrameNo));
            Assert.All(def.Flds, fld => Assert.All(fld.DataRows, k => Assert.Same(fld, store.FieldList[k].Fld)));
        }

        [Fact]
        public async Task LoadTrans_WithoutAPrimaryRowRaises()
        {
            SeedLeave(withHeader: false);
            FormDataStore store = await CreateStore();

            var error = await Assert.ThrowsAsync<FormDataStoreException>(() => store.LoadTransAsync(101));

            Assert.Equal("Data stored in leave is improper. Cannot load transaction", error.Message);
            Assert.Equal("docno", store.StructDef.Flds[0].FieldName);
            Assert.Equal("oldremark", store.StructDef.Flds[6].FieldName);
        }

        [Fact]
        public async Task LoadTrans_RejectsAnInjectedSchemaInTheCompanyField()
        {
            SeedLeave();
            StructDef def = LeaveForm();
            def.Flds[3].CField = "docno";
            _tables["from LEAVE a"].Rows[0]["docno"] = "x; drop table leave";
            FormDataStore store = await CreateStore(def);

            var error = await Assert.ThrowsAsync<FormDataStoreException>(() => store.LoadTransAsync(101));

            Assert.StartsWith("Unable to load. SQL : Select EMPNAME from x; drop table leave.EMPLOYEE", error.Message);
            Assert.DoesNotContain(_queries, sql => sql.Contains("drop table"));
        }

        [Fact]
        public async Task LoadTransForWeb_ReadsEachTableOnceAndRecordsCalculatedFrames()
        {
            SeedLeave();
            FormDataStore store = await CreateStore();

            await store.LoadTransForWebAsync(101);

            Assert.Equal(3, _queries.Count(sql => sql.StartsWith("Select a.", StringComparison.Ordinal)));
            Assert.Equal("first", store.GetFieldValue("remark", 1));
            Assert.Null(store.GetFieldRec("oldremark", 1));
            Assert.Equal(new[] { "2" }, store.NoSaveFldDcs);
            Assert.Equal(1, store.RowCountForWeb(2));
            Assert.Empty(store.RowCountList);
        }

        [Fact]
        public async Task LoadChildTrans_ReadsBySourceIdAndMapThenResetsTheMap()
        {
            SeedLeave();
            FormDataStore store = await CreateStore();
            store.ChildTrans = true;

            await store.LoadChildTransAsync("lvmap", 55);

            Assert.EndsWith("from LEAVE a where a.SourceId = 55 and a.mapname = 'lvmap'", _queries[0]);
            Assert.Equal(101, store.RecId);
            Assert.Equal(string.Empty, store.MapName);
            Assert.Equal(55, store.PublicSourceId);
            Assert.Equal(0, store.SourceId);
        }

        [Fact]
        public async Task LoadTrackDetails_ReadsTrackedFieldsOnlyWhenTracking()
        {
            SeedLeave();
            FormDataStore store = await CreateStore();

            await store.LoadTrackDetailsAsync();
            Assert.Empty(_queries);

            store.TrackChanges = true;
            await store.LoadTrackDetailsAsync();

            Assert.Equal("Select * from TRACKFIELDS where lower(transid)='lvreq'", _queries.Single());
            Assert.Equal(new[] { "docno", "amount" }, store.TrackFieldsList);
        }

        [Fact]
        public async Task LoadTrans_AsksThePegHooksForAttachedAndAmendableForms()
        {
            SeedLeave();
            StructDef def = LeaveForm();
            def.IsPegAttached = true;
            def.IsAmendmentEnabled = true;
            FormDataStore store = await CreateStore(def);
            bool amendFetched = false;
            var peg = new Mock<IAxPegEngine>();
            peg.Setup(p => p.FetchAmendForLoadDataAsync(It.IsAny<AxPeg.Services.Peg.PegContext>())).Callback(() => amendFetched = true).Returns(Task.CompletedTask);
            peg.Setup(p => p.IsPegTaskInitiatedAsync(It.IsAny<AxPeg.Services.Peg.PegContext>())).ReturnsAsync(true);
            store.AxPeg = peg.Object;

            await store.LoadTransAsync(101);

            Assert.True(amendFetched);
            Assert.True(store.AxPegReadOnlyTrans);
        }
    }
}
