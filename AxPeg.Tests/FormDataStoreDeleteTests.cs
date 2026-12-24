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
    /// Smoke tests for the uStoredata 2.pas port, group 4: DeleteTrans, CancelTrans and the
    /// change history. Queries are answered from in-memory tables (a key mapped to null makes
    /// the query fail) and every statement is recorded.
    /// </summary>
    public class FormDataStoreDeleteTests
    {
        private readonly List<string> _sql = new();
        private readonly Mock<IAxPegRepository> _db = new();
        private readonly Dictionary<string, Func<DataTable>?> _tables = new();

        /// <summary>A leave form: frame 1 (leave: docno, remarks, amount) and frame 2 (grid leavedays: days).</summary>
        private static StructDef LeaveForm()
        {
            var def = new StructDef { TransId = "lvreq", Tables = "leave,leavedays", DelControl = "canDelete" };
            def.Flds.Add(new StructField { FieldName = "docno", Caption = "Doc No", FrameNo = 1, TableName = "leave", DataType = "c", OrderNo = 1 });
            def.Flds.Add(new StructField { FieldName = "remarks", Caption = "Remarks", FrameNo = 1, TableName = "leave", DataType = "t", OrderNo = 2 });
            def.Flds.Add(new StructField { FieldName = "amount", Caption = "Amount", FrameNo = 1, TableName = "leave", DataType = "n", OrderNo = 3 });
            def.Flds.Add(new StructField { FieldName = "days", Caption = "Days", FrameNo = 2, TableName = "leavedays", DataType = "n", AsGrid = true, OrderNo = 4 });
            def.Frames.Add(new StructFrame { FrameNo = 1, TableName = "leave", StartIndex = 0, FieldCount = 3 });
            def.Frames.Add(new StructFrame { FrameNo = 2, TableName = "leavedays", StartIndex = 3, FieldCount = 1 });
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

        private async Task<FormDataStore> CreateStore()
        {
            _tables.TryAdd("from leave where leaveid=", () => Table(new[] { "leaveid", "docno", "remarks", "amount" }));
            var runtime = new Mock<IAxRuntime>();
            _db.Setup(d => d.GetDbTypeAsync()).ReturnsAsync("postgre");
            _db.Setup(d => d.ExecuteQueryAsync(It.IsAny<string>()))
                .Callback((string sql) => _sql.Add(sql))
                .ReturnsAsync((string sql) =>
                {
                    string lower = sql.ToLowerInvariant();
                    KeyValuePair<string, Func<DataTable>?> match = _tables.FirstOrDefault(t => lower.Contains(t.Key));
                    if (match.Key != null && match.Value == null)
                    {
                        throw new InvalidOperationException("column \"cancel\" does not exist");
                    }

                    return match.Value?.Invoke() ?? new DataTable();
                });
            _db.Setup(d => d.ExecuteNonQueryAsync(It.IsAny<string>()))
                .Callback((string sql) => _sql.Add(sql))
                .ReturnsAsync(1);
            var store = new FormDataStore(_db.Object, runtime.Object, LeaveForm(), "lvreq") { UserName = "asha" };
            store.SetParentFrames();
            await store.SetPrimaryTableNameAsync("leave");
            store.SetFieldValue("docno", "c", "leave", "LV0003", "LV0003", 1, 0, 0, 1, 101, false);
            store.SetFieldValue("remarks", "t", "leave", "line one\r\nline two", "old", 1, 0, 0, 1, 101, false);
            store.SetFieldValue("amount", "n", "leave", "1000.00", "1000", 1, 0, 0, 1, 101, false);
            store.SetFieldValue("days", "n", "leavedays", "2", "1", 1, 0, 0, 2, 501, false);
            store.SetRecid(101);
            _sql.Clear();
            return store;
        }

        private string[] Writes() => _sql.Where(sql => !sql.StartsWith("select", StringComparison.OrdinalIgnoreCase)).ToArray();

        [Fact]
        public async Task DeleteTrans_DeletesEachTableOnceByThePrimaryId()
        {
            FormDataStore store = await CreateStore();

            await store.DeleteTransAsync(0);

            Assert.Equal(new[]
            {
                "DELETE FROM leavedays WHERE leaveid=101",
                "DELETE FROM leave WHERE leaveid=101",
            }, Writes());
            Assert.True(store.Deleted);
            Assert.False(store.NewTrans);
        }

        [Fact]
        public async Task DeleteTrans_ValidatesTheDeleteControlAndExport()
        {
            FormDataStore store = await CreateStore();
            store.DataValidate = true;

            var error = await Assert.ThrowsAsync<FormDataStoreException>(() => store.DeleteTransAsync(101));
            Assert.Equal("Invalid control field", error.Message);
            Assert.Equal("Invalid value in delete control field", store.CanDeleteTrans());

            store.SetFieldValue("canDelete", "c", "", "f", "", 1, 0, 0, 1, 0, false);
            error = await Assert.ThrowsAsync<FormDataStoreException>(() => store.DeleteTransAsync(101));
            Assert.Equal("Deleting this document is not allowed.", error.Message);

            store.GetFieldRec("canDelete", 1)!.Value = "Leave already availed";
            error = await Assert.ThrowsAsync<FormDataStoreException>(() => store.DeleteTransAsync(101));
            Assert.Equal("Leave already availed", error.Message);
            Assert.Equal("Leave already availed", store.CanDeleteTrans());

            store.GetFieldRec("canDelete", 1)!.Value = "T";
            store.SetFieldValue("axp_parentcontrol", "n", "", "2", "", 1, 0, 0, 1, 0, false);
            error = await Assert.ThrowsAsync<FormDataStoreException>(() => store.DeleteTransAsync(101));
            Assert.Equal("Transaction has been exported. Cannot Delete/Cancel.", error.Message);
            Assert.Empty(Writes());
        }

        [Fact]
        public async Task CancelTrans_MarksEachTableCancelledAndSkipsATableWithoutCancelColumns()
        {
            _tables["select cancel,cancelremarks,username,modifiedon from leavedays"] = null;
            FormDataStore store = await CreateStore();
            store.ModifiedOn = "05/03/2026";

            await store.CancelTransAsync("duplicate");

            Assert.Equal(new[]
            {
                "UPDATE leave SET cancel = 'T', cancelremarks = 'duplicate', username = 'asha', modifiedon = '05/03/2026' WHERE leaveid=101",
            }, Writes());
            Assert.True(store.CancelledTrans);
            Assert.Equal("duplicate", store.CancelRemarks);
            Assert.Equal("asha", store.SUserName);
        }

        [Fact]
        public async Task CancelTrans_FailsWhenNoTableWasCancelled()
        {
            _tables["select cancel,cancelremarks,username,modifiedon from"] = null;
            FormDataStore store = await CreateStore();

            var error = await Assert.ThrowsAsync<FormDataStoreException>(() => store.CancelTransAsync("duplicate"));

            Assert.Equal("Error in cancellation. \rcolumn \"cancel\" does not exist", error.Message);
            Assert.False(store.CancelledTrans);
        }

        [Fact]
        public async Task CancelTrans_IsRefusedWhilePegTasksAreActive()
        {
            FormDataStore store = await CreateStore();
            store.StructDef.IsPegAttached = true;
            var peg = new Mock<IAxPegEngine>();
            peg.Setup(p => p.IsPegActiveTaskExistsAsync(It.IsAny<AxPeg.Services.Peg.PegContext>(), It.IsAny<string>())).ReturnsAsync(true);
            store.AxPeg = peg.Object;

            var error = await Assert.ThrowsAsync<FormDataStoreException>(() => store.CancelTransAsync("duplicate"));
            Assert.StartsWith("Cancelling this transaction is not allowed.This transaction is attached to PEG", error.Message);

            store.AxPeg = null;
            Assert.True(await store.CanCancelTransactionAsync());
        }

        [Fact]
        public async Task MakeList_RecordsChangedTrackedFieldsAndSaveHistoryToTableWritesTheMemo()
        {
            FormDataStore store = await CreateStore();
            store.TrackChanges = true;
            store.StructDef.TrackAllFields = true;
            _tables["select max(modno)"] = () => Table(new[] { "cnt" }, new object?[] { "2" });

            await store.MakeListAsync(false);

            // amount 1000.00 equals 1000, docno is unchanged.
            Assert.Equal(new[] { "<d>" }, store.TrackList.Take(1));
            Assert.EndsWith(",asha", store.TrackList[1]);
            Assert.Equal(new[]
            {
                "<f>", "Remarks,0,f", "<o>", "old", "<n>", "line one", "line two",
                "<f>", "Days,1,f", "<o>", "1", "<n>", "2",
            }, store.TrackList.Skip(2));

            _tables["select * from lvreqhistory where recordid=101"] = () => Table(new[] { "recordid" }, new object?[] { 101 });
            _tables["select changedvalue from lvreqhistory"] = () => Table(new[] { "ChangedValue" }, new object?[] { "<d>\r\nearlier" });
            await store.SaveHistoryToTableAsync(false);

            string[] writes = Writes();
            Assert.Equal("UPDATE lvreqhistory SET recordid = 101, modno = '3', transdeleted = 'F' WHERE recordid=101", writes[0]);
            Assert.StartsWith("UPDATE lvreqhistory SET ChangedValue = '<d>\r\n", writes[1]);
            Assert.EndsWith("line two\r\n<f>\r\nDays,1,f\r\n<o>\r\n1\r\n<n>\r\n2\r\n<d>\r\nearlier\r\n' WHERE recordid=101", writes[1]);
        }

        [Fact]
        public async Task PrepareHistoryDetails_WritesOneRowPerChangedTrackedField()
        {
            FormDataStore store = await CreateStore();
            store.TrackChanges = true;
            store.TrackFieldsList.Add("days");
            store.TrackFieldsList.Add("amount");

            await store.PrepareHistoryDetailsAsync(false);

            string row = Assert.Single(Writes());
            Assert.StartsWith("INSERT INTO lvreqhistory (MODIFIEDDATE, recordid, USERNAME, fieldname, modno, frameno, parentrow, tablerecid, idvalue, oldidvalue, newtrans, canceltrans, cancelremarks, rowno, newvalue, delflag, oldvalue, transdeleted) VALUES (", row);
            Assert.EndsWith(", 101, 'asha', 'days', '1', 2, 0, 501, 0, 0, 'f', 'f', '', 1, '2', 'f', '1', 'F')", row);
        }

        [Fact]
        public async Task CancelRemarks_GoToTheMemoWhenTheHistoryHasNoFieldRows()
        {
            FormDataStore store = await CreateStore();
            store.TrackChanges = true;

            await store.SaveCancelRemarksToHistotyTableAsync(true, "duplicate");

            Assert.Equal(new[] { "<d>", store.TrackList[1], "<cr>", "duplicate" }, store.TrackList);
            string[] writes = Writes();
            Assert.Equal("INSERT INTO lvreqhistory (recordid, modno, transdeleted) VALUES (101, '1', 'T')", writes[0]);
            Assert.EndsWith(",asha\r\n<cr>\r\nduplicate\r\n' WHERE recordid=101", writes[1]);
        }

        [Fact]
        public async Task IsTransChanged_ComparesValuesOfTheSameNameAndRow()
        {
            FormDataStore store = await CreateStore();
            Assert.False(store.IsTransChanged());
            Assert.True(store.IsTransRecord("LEAVEDAYS", 501));
            Assert.False(store.IsTransRecord("leave", 501));
        }

        [Fact]
        public void TextLinesAndMemoLiteral_FollowTStringListAndOracleLimits()
        {
            Assert.Empty(FormDataStore.TextLines(string.Empty));
            Assert.Equal(new[] { "a", "", "b" }, FormDataStore.TextLines("a\r\n\nb\r\n"));
            Assert.Equal(new[] { "a", "b" }, FormDataStore.TextLines("a\rb"));

            string memo = FormDataStore.MemoLiteral("oracle", new string('x', 2500));
            Assert.Equal(3, memo.Split(" || ").Length);
            Assert.StartsWith("TO_CLOB('xxx", memo);
            Assert.Equal("'it''s'", FormDataStore.MemoLiteral("postgre", "it's"));
        }
    }
}
