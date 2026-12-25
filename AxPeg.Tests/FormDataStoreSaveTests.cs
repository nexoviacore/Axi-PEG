using System.Data;
using AxPeg.Lib.Interfaces;
using AxPeg.Repositories.Interfaces;
using AxPeg.Services.Storage;
using Moq;
using Xunit;

namespace AxPeg.Tests
{
    /// <summary>
    /// Smoke tests for the uStoredata 2.pas port, group 3: StoreTrans, auto numbers, tree
    /// links and image helpers. Queries are answered from in-memory tables and every
    /// statement is recorded.
    /// </summary>
    public class FormDataStoreSaveTests
    {
        private readonly List<string> _sql = new();
        private readonly Mock<IAxPegRepository> _db = new();
        private readonly Dictionary<string, Func<DataTable>> _tables = new();
        private int _nextId = 1001;

        /// <summary>A leave form: frame 1 (leave: docno auto-numbered, remarks) and frame 2 (grid leavedays: days).</summary>
        private static StructDef LeaveForm()
        {
            var def = new StructDef { TransId = "lvreq", Tables = "leave,leavedays", HasAutoGenFields = true };
            def.Flds.Add(new StructField { FieldName = "docno", FrameNo = 1, TableName = "leave", DataType = "c", OrderNo = 1 });
            def.Flds.Add(new StructField { FieldName = "remarks", FrameNo = 1, TableName = "leave", DataType = "c", OrderNo = 2 });
            def.Flds.Add(new StructField { FieldName = "days", FrameNo = 2, TableName = "leavedays", DataType = "n", AsGrid = true, OrderNo = 3 });
            def.Frames.Add(new StructFrame { FrameNo = 1, TableName = "leave", StartIndex = 0, FieldCount = 2 });
            def.Frames.Add(new StructFrame { FrameNo = 2, TableName = "leavedays", StartIndex = 2, FieldCount = 1 });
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

        private void SeedTables()
        {
            _tables["from leave where leaveid="] = () => Table(new[] { "leaveid", "docno", "remarks", "CreatedBy", "UserName", "cancel" });
            _tables["from leavedays where leavedaysid="] = () => Table(new[] { "leavedaysid", "leaveid", "days", "leavedaysrow" });
            _tables["order by activesequence desc"] = () => Table(new[] { "prefix", "prefixfield", "fieldname" }, new object?[] { "LV", null, "DOCNO" });
            _tables["from usersequence"] = () => Table(new[] { "prefix" });
            _tables["and activesequence = 't'"] = () => Table(new[] { "lastno", "prefixfield", "prefix", "noofdigits" }, new object?[] { 7m, null, "LV", 4m });
        }

        private async Task<FormDataStore> CreateStore(StructDef? def = null)
        {
            var runtime = new Mock<IAxRuntime>();
            runtime.Setup(r => r.GenerateIdAsync()).ReturnsAsync(() => (_nextId++).ToString());
            _db.Setup(d => d.GetDbTypeAsync()).ReturnsAsync("postgre");
            _db.Setup(d => d.ExecuteQueryAsync(It.IsAny<string>()))
                .Callback((string sql) => _sql.Add(sql))
                .ReturnsAsync((string sql) =>
                {
                    string lower = sql.ToLowerInvariant();
                    return _tables.FirstOrDefault(t => lower.Contains(t.Key)).Value?.Invoke() ?? new DataTable();
                });
            _db.Setup(d => d.ExecuteNonQueryAsync(It.IsAny<string>()))
                .Callback((string sql) => _sql.Add(sql))
                .ReturnsAsync(1);
            var store = new FormDataStore(_db.Object, runtime.Object, def ?? LeaveForm(), "lvreq") { UserName = "asha" };
            store.SetParentFrames();
            await store.SetPrimaryTableNameAsync("leave");
            _sql.Clear();
            return store;
        }

        [Fact]
        public async Task StoreTrans_InsertsANewTransactionWithAutoNumberAndGridRows()
        {
            SeedTables();
            FormDataStore store = await CreateStore();
            store.NewTrans = true;
            store.SubmitValue("docno", 1, "", "", 0, 0, 0);
            store.SubmitValue("remarks", 1, "family", "", 0, 0, 0);
            store.SubmitValue("days", 1, "2", "", 0, 0, 0);
            store.SubmitValue("days", 2, "0.5", "", 0, 0, 0);

            await store.StoreTransAsync();

            string[] writes = _sql.Where(sql => !sql.StartsWith("select", StringComparison.OrdinalIgnoreCase)).ToArray();
            Assert.Equal(new[]
            {
                "update Sequence set lastno = 8 where lower(TRANSTYPE) = 'lvreq' and lower(FIELDNAME) = 'docno'  and ACTIVESEQUENCE = 'T'",
                "INSERT INTO LEAVE (LEAVEid, cancel, createdby, username, remarks, docno) VALUES (1001, 'F', 'asha', 'asha', 'family', 'LV0007')",
                "INSERT INTO LEAVEDAYS (LEAVEDAYSid, leaveid, days, LEAVEDAYSrow) VALUES (1002, 1001, 2, 1)",
                "INSERT INTO LEAVEDAYS (LEAVEDAYSid, leaveid, days, LEAVEDAYSrow) VALUES (1003, 1001, 0.5, 2)",
            }, writes);
            Assert.Contains(_sql, sql => sql.EndsWith("and ACTIVESEQUENCE = 'T' for update", StringComparison.Ordinal));
            Assert.Contains("select docno from LEAVE where docno = 'LV0007' and LEAVEid <> 1001", _sql);
            Assert.Equal("LV0007", store.GetFieldValue("docno", 1));
            Assert.Equal(1001, store.LastSavedRecordId);
            Assert.Equal(1003, store.GetParentDocId(2, 2));
            Assert.Equal("asha", store.CreatedBy);

            store.EndSave();
            Assert.Equal(0, store.LastSavedRecordId);
            Assert.Equal(1002, store.GetFieldRec("days", 1)!.RecordId);
            Assert.Equal("LV0007", store.GetFieldRec("docno", 1)!.OldValue);
        }

        [Fact]
        public async Task StoreTrans_UpdatesAnExistingTransactionAndDeletesRemovedRows()
        {
            SeedTables();
            FormDataStore store = await CreateStore();
            store.SetFieldValue("docno", "c", "leave", "LV0003", "LV0003", 1, 0, 0, 1, 101, false);
            store.SetFieldValue("remarks", "c", "leave", "changed", "old", 1, 0, 0, 1, 101, false);
            store.SetFieldValue("days", "n", "leavedays", "1", "1", 1, 0, 0, 2, 501, false);
            store.SetFieldValue("days", "n", "leavedays", "3", "3", 2, 0, 0, 2, 502, false);
            store.SetRecid(101);
            store.Settings.IsService = false;
            await store.DeleteRowAsync(2, 2);

            await store.StoreTransAsync();

            string[] writes = _sql.Where(sql => !sql.StartsWith("select", StringComparison.OrdinalIgnoreCase)).ToArray();
            Assert.Equal(new[]
            {
                "DELETE FROM LEAVEDAYS WHERE LEAVEDAYSid=502",
                "UPDATE LEAVE SET username = 'asha', remarks = 'changed', docno = 'LV0003' WHERE LEAVEid=101",
                "UPDATE LEAVEDAYS SET days = 1, LEAVEDAYSrow = 1 WHERE LEAVEDAYSid=501",
            }, writes);
            Assert.False(store.NewTrans);
        }

        [Fact]
        public async Task StoreTrans_ValidatesApprovalAndTheControlField()
        {
            SeedTables();
            FormDataStore store = await CreateStore();
            store.SetFieldValue("canSave", "c", "", "Leave balance is not enough", "", 1, 0, 0, 1, 0, false);
            store.DataValidate = true;
            store.ControlField = "canSave";

            var error = await Assert.ThrowsAsync<FormDataStoreException>(() => store.StoreTransAsync());
            Assert.Equal("Leave balance is not enough", error.Message);

            store.Approval = 3;
            store.ApprovalNo = 1;
            error = await Assert.ThrowsAsync<FormDataStoreException>(() => store.StoreTransAsync());
            Assert.Equal("Transaction has been approved by higher authority. Cannot change", error.Message);
            Assert.DoesNotContain(_sql, sql => sql.StartsWith("INSERT", StringComparison.Ordinal) || sql.StartsWith("UPDATE", StringComparison.Ordinal));
        }

        [Fact]
        public async Task CheckAutoGen_RenumbersAnAlreadyUsedNumber()
        {
            SeedTables();
            int lastNo = 7;
            _tables["and activesequence = 't'"] = () => Table(new[] { "lastno", "prefixfield", "prefix", "noofdigits" }, new object?[] { lastNo++, null, "LV", 4 });
            _tables["select docno from leave where docno = 'lv0007'"] = () => Table(new[] { "docno" }, new object?[] { "LV0007" });
            FormDataStore store = await CreateStore();
            store.NewTrans = true;
            store.SubmitValue("docno", 1, "", "", 0, 0, 0);

            await store.StoreTransAsync();

            Assert.Equal("LV0008", store.GetFieldValue("docno", 1));
            Assert.Contains(_sql, sql => sql.StartsWith("INSERT INTO LEAVE (", StringComparison.Ordinal) && sql.Contains("'LV0008'"));
        }

        [Fact]
        public async Task GetPrefixFieldValue_AddsASequenceRowForANewDynamicPrefix()
        {
            SeedTables();
            StructDef def = LeaveForm();
            def.Flds.Add(new StructField { FieldName = "dept", FrameNo = 1, TableName = "leave", DataType = "c", OrderNo = 4 });
            FormDataStore store = await CreateStore(def);
            store.SetFieldValue("dept", "c", "leave", "HR", "", 1, 0, 0, 1, 0, false);
            string refreshed = string.Empty;
            store.RefreshAutoGen = (field, value) => { refreshed = field + "=" + value; return string.Empty; };

            string number = await store.GetPrefixFieldValueAsync("docno", ":dept,1,3", "lvreq", false, 4);

            Assert.Equal("HR001", number);
            Assert.Equal("docno=HR001", refreshed);
            Assert.Contains("insert into Sequence(sequenceid, prefix,transtype,fieldname,activesequence,description,prefixfield,lastno,noofdigits) values(1001,'HR','lvreq','docno','F','~dynamic prefix','''',2,3)", _sql);
        }

        [Fact]
        public async Task GetPrefixFieldValue_ReadsAnExistingPrefixUnderTheRowLock()
        {
            SeedTables();
            _tables["lower(prefix)='hr'"] = () => Table(new[] { "LASTNO", "PREFIX", "NOOFDIGITS" }, new object?[] { 12m, "HR", 3m });
            FormDataStore store = await CreateStore();

            string number = await store.GetPrefixFieldValueAsync("docno", ":HR", "lvreq", false, 4);

            Assert.Equal("HR012", number);
            Assert.Contains(_sql, sql => sql.EndsWith("lower(prefix)='hr' for update", StringComparison.Ordinal));
            Assert.Contains("update Sequence set lastno = 13 where lower(TRANSTYPE) = 'lvreq' and lower(FIELDNAME) = 'docno' and lower(prefix)='hr'", _sql);
        }

        [Fact]
        public async Task TreeLinks_AddTheRecordUnderEveryAncestorOfItsParent()
        {
            _tables["where child=7"] = () => Table(new[] { "parent" }, new object?[] { 1m }, new object?[] { 3m });
            FormDataStore store = await CreateStore();

            await store.AddTreeLinkAsync("depttree", 9, 7);
            await store.DelTreeLinkAsync("depttree", 9);

            Assert.Equal(new[]
            {
                "select * from depttree where child=7",
                "INSERT INTO depttree (parent, child) VALUES (1, 9)",
                "INSERT INTO depttree (parent, child) VALUES (3, 9)",
                "delete from depttree where child=9",
            }, _sql);
        }

        [Fact]
        public void ImageAndNoAutoGenHelpers_KeepThePascalQuirks()
        {
            Assert.Equal("a.jpg,b.jpg", FormDataStore.GetString(" a.jpg,b.jpg "));
            Assert.Equal(1, FormDataStore.CountNumberOfAt("@x,1(a)"));
            Assert.Equal(0, FormDataStore.CountNumberOfAt("abc@"));
            Assert.Equal("rest", FormDataStore.GetString("@t,5(a.jpg) rest"));
        }
    }
}
