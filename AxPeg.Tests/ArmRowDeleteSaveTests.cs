using System.Data;
using System.Reflection;
using System.Runtime.CompilerServices;
using ARMCommon.Helpers;
using ARMCommon.Interface;
using AxParserApp;
using AxPeg.Lib.Interfaces;
using AxPeg.Repositories.Interfaces;
using AxPeg.Services.FormRuntime;
using AxPeg.Services.Peg;
using AxPeg.Services.Storage;
using AxStructDef.Models;
using AxValidate;
using Moq;
using Xunit;
using ArmStructDef = AxStructDef.StructDef;

namespace AxPeg.Tests
{
    /// <summary>
    /// Grid rows deleted on a form session and saved, with the real ARM StructDef and Validate
    /// and AxAmend's ReStoreFieldList.
    /// </summary>
    public class ArmRowDeleteSaveTests
    {
        private readonly List<string> _sql = new();
        private readonly Mock<IAxPegRepository> _db = new();
        private int _nextId = 900;

        private static readonly string[] Items = { "a", "b", "c", "d" };

        private async Task<ArmFormSession> Loaded(int rows)
        {
            var trace = new Mock<IARMLogTraceService>().Object;
            var arm = new ArmStructDef { TraceService = trace };
            arm.Struct.TransId = "gm";
            arm.Frames.Add(new TFrame { FrameNo = 1, TableName = "hdr", StartIndex = 0, FieldCount = 1 });
            arm.Frames.Add(new TFrame { FrameNo = 2, TableName = "line", AsGrid = true, StartIndex = 1, FieldCount = 3 });
            foreach ((string name, int dc, string type) in new[] { ("stext", 1, "c"), ("item", 2, "c"), ("qty", 2, "n"), ("note", 2, "c") })
            {
                arm.Flds.Add(new TField
                {
                    FieldName = name,
                    FrameNo = dc,
                    AsGrid = dc == 2,
                    DataType = type,
                    Tablename = dc == 1 ? "hdr" : "line",
                    SaveValue = true, Width = 100, Empty = true,
                });
            }

            var utils = new Utils();
            utils._dbHelper = new Mock<IDbHelper>().Object;
            var parser = new AxParser(utils, arm);
            arm.AxParser = parser;
            var validate = new Validate(utils, trace) { _sdef = arm, _common = utils, _parser = parser };
            Assert.True(await validate.InitValidateAsync("gm"));

            var runtime = new Mock<IAxRuntime>();
            runtime.Setup(r => r.GenerateIdAsync()).ReturnsAsync(() => (_nextId++).ToString());
            _db.Setup(d => d.GetDbTypeAsync()).ReturnsAsync("postgre");
            _db.Setup(d => d.ExecuteQueryAsync(It.IsAny<string>())).ReturnsAsync((string sql) =>
            {
                string lower = sql.ToLowerInvariant();
                var table = new DataTable();
                string[] columns = lower.Contains("from hdr where hdrid=") ? new[] { "hdrid", "stext" }
                    : lower.Contains("from line where lineid=") ? new[] { "lineid", "hdrid", "item", "qty", "note", "linerow" }
                    : Array.Empty<string>();
                foreach (string column in columns)
                {
                    table.Columns.Add(column, typeof(object));
                }

                return table;
            });
            _db.Setup(d => d.ExecuteNonQueryAsync(It.IsAny<string>())).Callback((string sql) => _sql.Add(sql)).ReturnsAsync(1);

            var store = new FormDataStore(_db.Object, runtime.Object, ArmStructDefMapper.ToStoreStructDef(arm, "gm"), "gm") { UserName = "u" };
            store.SetParentFrames();
            await store.SetPrimaryTableNameAsync("hdr");
            var session = new ArmFormSession("gm", arm, parser, validate, store, _db.Object);
            Submit(session, "stext", 1, "h", 100);
            for (int row = 1; row <= rows; row++)
            {
                SubmitRow(session, row, row);
            }

            store.SetRecid(100);
            return session;
        }

        private static void Submit(ArmFormSession session, string field, int row, string value, double recordId) =>
            session.SubmitValue(field, row, value, value, 0, 0, recordId);

        /// <summary>The values of loaded row n (record id 100 + n) at a row.</summary>
        private static void SubmitRow(ArmFormSession session, int row, int n)
        {
            Submit(session, "item", row, Items[n - 1], 100 + n);
            Submit(session, "qty", row, (n * 10).ToString(), 100 + n);
            Submit(session, "note", row, "n" + n, 100 + n);
        }

        /// <summary>
        /// Runs ReStoreFieldList on the amendment list of these deletes (and an added row): a
        /// deleted row's entries have row -1 and its row number after the earlier deletes.
        /// </summary>
        private static async Task Restore(ArmFormSession session, int rows, int[] deleted, string? added = null)
        {
            var left = Enumerable.Range(1, rows).ToList();
            var oldRow = new Dictionary<int, int>();
            foreach (int n in deleted)
            {
                oldRow[n] = left.IndexOf(n) + 1;
                left.Remove(n);
            }

            var ctx = new AxAmendContext { FormDataStore = session.Store, DBCall = session };
            foreach (var rec in session.Store.FieldList)
            {
                int n = (int)rec.RecordId - 100;
                int row = rec.FrameNo == 1 ? 1 : deleted.Contains(n) ? -1 : left.IndexOf(n) + 1;
                ctx.FieldList.Add(Entry(rec.FieldName, row, row == -1 ? oldRow[n] : row, rec.RecordId, rec.Value));
            }

            if (added != null)
            {
                ctx.FieldList.Add(Entry("item", left.Count + 1, 0, 0, added));
                ctx.FieldList.Add(Entry("qty", left.Count + 1, 0, 0, "99"));
            }

            var amend = (AxAmend)RuntimeHelpers.GetUninitializedObject(typeof(AxAmend));
            MethodInfo restore = typeof(AxAmend).GetMethod("ReStoreFieldListAsync", BindingFlags.NonPublic | BindingFlags.Instance)!;
            await (Task)restore.Invoke(amend, new object[] { ctx })!;
        }

        private static string Entry(string field, int row, int oldRow, double recordId, string value) =>
            $"{field}~{row}~{oldRow}~{recordId}~{value}~{value}~f~f~{field}~dc2~DC~e~~~0~0$$";

        [Theory]
        [InlineData(4, new[] { 1 }, null)]
        [InlineData(4, new[] { 2 }, null)]
        [InlineData(4, new[] { 4 }, null)]
        [InlineData(4, new[] { 2, 3 }, null)]
        [InlineData(4, new[] { 1, 4 }, null)]
        [InlineData(1, new[] { 1 }, null)]
        [InlineData(3, new[] { 1, 2, 3 }, null)]
        [InlineData(4, new[] { 2 }, "new")]
        [InlineData(1, new[] { 1 }, "new")]
        public async Task DeletedRows_AreDeletedAndNoOtherRowIsAdded(int rows, int[] deleted, string? added)
        {
            ArmFormSession session = await Loaded(rows);
            await Restore(session, rows, deleted, added);
            _sql.Clear();

            await session.ValidateAndSaveAsync(false, false);

            Assert.Equal(deleted.Select(n => $"DELETE FROM LINE WHERE LINEid={100 + n}").OrderBy(s => s),
                _sql.Where(s => s.StartsWith("DELETE FROM LINE", StringComparison.OrdinalIgnoreCase)).OrderBy(s => s),
                StringComparer.OrdinalIgnoreCase);
            List<string> inserts = _sql.Where(s => s.StartsWith("INSERT INTO LINE ", StringComparison.OrdinalIgnoreCase)).ToList();
            Assert.Equal(added == null ? 0 : 1, inserts.Count);
            if (added != null)
            {
                Assert.Contains($"'{added}'", inserts[0]);
            }

            List<int> kept = Enumerable.Range(1, rows).Except(deleted).ToList();
            List<string> updates = _sql.Where(s => s.StartsWith("UPDATE LINE ", StringComparison.OrdinalIgnoreCase)).ToList();
            Assert.Equal(kept.Count, updates.Count);
            for (int i = 0; i < kept.Count; i++)
            {
                string update = updates.Single(s => s.EndsWith($"={100 + kept[i]}", StringComparison.Ordinal));
                Assert.Contains($"'{Items[kept[i] - 1]}'", update);
                Assert.Contains($"'n{kept[i]}'", update);
                Assert.Matches($"(?i)linerow = {i + 1}\\b", update);
            }

            Assert.Equal(kept.Count + (added == null ? 0 : 1), session.Store.GetRowCount(2));
        }

        [Fact]
        public async Task MarkedRows_KeepTheirActionsAcrossDeletes()
        {
            ArmFormSession session = await Loaded(4);
            var arm = (ArmStructDef)typeof(ArmFormSession).GetField("_arm", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(session)!;
            arm.SetGridRowAction(2, 2, "delete");
            arm.SetGridRowAction(2, 4, "delete");

            await session.DeleteRowAsync(2, 4);

            Assert.Equal(3, arm.GetRowCount(2));
            Assert.Equal("delete", arm.GetRowAction(2, 2));
            await session.DeleteRowAsync(2, 2);
            Assert.Equal(2, arm.GetRowCount(2));
            Assert.Equal(new[] { "a", "c" }, new[] { arm.GetFieldValue("item", 1), arm.GetFieldValue("item", 2) });
            Assert.Equal(new long[] { 101, 103 }, new[] { arm.GetRecordId(2, 1), arm.GetRecordId(2, 2) });
        }
    }
}
