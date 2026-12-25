using System.Data;
using AxPeg.Lib.Interfaces;
using AxPeg.Repositories.Interfaces;
using AxPeg.Services.Storage;
using Moq;
using Xunit;

namespace AxPeg.Tests
{
    /// <summary>
    /// Smoke tests for the uStoredata 2.pas port, group 5: outbound rows and site packets.
    /// Queries are answered from in-memory tables and every statement is recorded.
    /// </summary>
    public class FormDataStoreOutboundTests
    {
        private readonly List<string> _sql = new();
        private readonly Mock<IAxPegRepository> _db = new();
        private readonly Dictionary<string, Func<DataTable>> _tables = new();
        private string _dbType = "postgre";
        private bool _failWrites;

        private static StructDef SiteForm()
        {
            var def = new StructDef { TransId = "lvreq", Tables = "leave" };
            def.Flds.Add(new StructField { FieldName = "docno", FrameNo = 1, TableName = "leave", DataType = "c" });
            def.Flds.Add(new StructField { FieldName = "sendtosite", FrameNo = 1, DataType = "c" });
            def.Frames.Add(new StructFrame { FrameNo = 1, TableName = "leave", StartIndex = 0, FieldCount = 2 });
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

        private async Task<FormDataStore> CreateStore(FormDataStoreSettings? settings = null)
        {
            var runtime = new Mock<IAxRuntime>();
            _db.Setup(d => d.GetDbTypeAsync()).ReturnsAsync(() => _dbType);
            _db.Setup(d => d.ExecuteQueryAsync(It.IsAny<string>()))
                .Callback((string sql) => _sql.Add(sql))
                .ReturnsAsync((string sql) =>
                {
                    string lower = sql.ToLowerInvariant();
                    return _tables.FirstOrDefault(t => lower.Contains(t.Key)).Value?.Invoke() ?? new DataTable();
                });
            _db.Setup(d => d.ExecuteNonQueryAsync(It.IsAny<string>()))
                .Callback((string sql) => _sql.Add(sql))
                .ReturnsAsync((string sql) => _failWrites ? throw new InvalidOperationException("relation does not exist") : 1);
            StructDef def = SiteForm();
            def.SchemaName = "hr";
            var store = new FormDataStore(_db.Object, runtime.Object, def, "lvreq", settings) { UserName = "asha" };
            await store.SetPrimaryTableNameAsync("leave");
            store.SetRecid(101);
            _sql.Clear();
            return store;
        }

        [Fact]
        public async Task CompanyName_GetsTheSchemaSeparator()
        {
            FormDataStore store = await CreateStore();
            Assert.Equal("hr.", store.CompanyName);
            store.CompanyName = string.Empty;
            Assert.Equal(string.Empty, store.CompanyName);
        }

        [Fact]
        public async Task CheckInsertToOutbound_NeedsDataExchangeAndAnOutboundEntry()
        {
            FormDataStore store = await CreateStore();
            await store.InitOutboundAsync();
            Assert.False(store.IsInsertToOutbound);
            Assert.Empty(_sql);

            store.Settings.AxpDataExchange = true;
            _tables["from hr.axpexchange"] = () => Table(new[] { "transid" }, new object?[] { "lvreq" });
            await store.InitOutboundAsync();
            Assert.True(store.IsInsertToOutbound);
            Assert.Equal("select transid from hr.axpexchange where (transid = 'lvreq') and (adxinout = 'o')", Assert.Single(_sql));
        }

        [Fact]
        public async Task InsertInOutboundTable_AddsARowOrStampsTheUnsentOne()
        {
            FormDataStore store = await CreateStore();
            await store.InsertInOutboundTableAsync("lvreq", 101);
            Assert.Equal("insert into hr.outbound (transid, recordid, oaction, username, modifiedon, senton) values ('lvreq',101,NULL,'asha',NULL,NULL)", _sql[^1]);

            _dbType = "oracle";
            store = await CreateStore();
            await store.InsertInOutboundTableAsync("lvreq", 101);
            Assert.Equal("insert into hr.outbound (outboundid, transid, recordid, oaction, username, modifiedon, senton) values (hr.outbound_seq.nextval,'lvreq',101,NULL,'asha',NULL,NULL)", _sql[^1]);

            _tables["select outboundid from hr.outbound"] = () => Table(new[] { "outboundid" }, new object?[] { 7m });
            await store.InsertInOutboundTableAsync("lvreq", 101);
            Assert.Equal("select outboundid from hr.outbound where (transid = 'lvreq') and (recordid = 101) and (SentOn is NULL)", _sql[^2]);
            Assert.StartsWith("update hr.outbound set username = 'asha', modifiedon = '", _sql[^1]);
            Assert.EndsWith("' where outboundid = 7", _sql[^1]);

            _failWrites = true;
            await store.InsertInOutboundTableAsync("lvreq", 101);
        }

        [Fact]
        public async Task StoreTrans_WritesASitePacketPerTargetSiteExceptThisOne()
        {
            var settings = new FormDataStoreSettings { NowStringWithPriority = p => p + "20261202101500000", LenMaxSiteNo = 3 };
            FormDataStore store = await CreateStore(settings);
            store.SetSiteNo(1);
            store.SetFieldValue("docno", "c", "leave", "LV0003", "LV0003", 1, 0, 0, 1, 101, false);
            store.SetFieldValue("sendtosite", "c", "", "1,2,4", "", 1, 0, 0, 1, 0, false);
            store.SetFieldValue("ax_pktid", "c", "", "P9", "", 1, 0, 0, 1, 0, false);

            await store.StoreTransAsync();

            string[] packets = _sql.Where(sql => sql.Contains("endpkts", StringComparison.OrdinalIgnoreCase)).ToArray();
            Assert.Equal(new[]
            {
                "update sendpkts set status = 'abdn' where  ((status ='resend')  or (status is null)) and recordid = 101  and tosite = 2 and transid = 'lvreq'",
                "INSERT INTO SendPkts (pktdate, tosite, transid, username, action, totransid, recordid, pktid, pktpriority) VALUES ('9920261202101500000002', 2, 'lvreq', 'asha', 'm', 'lvreq', 101, 'P9', 99)",
                "update sendpkts set status = 'abdn' where  ((status ='resend')  or (status is null)) and recordid = 101  and tosite = 4 and transid = 'lvreq'",
                "INSERT INTO SendPkts (pktdate, tosite, transid, username, action, totransid, recordid, pktid, pktpriority) VALUES ('9920261202101500000004', 4, 'lvreq', 'asha', 'm', 'lvreq', 101, 'P9', 99)",
            }, packets);
            Assert.Equal("m", store.SyncAction);
        }

        [Fact]
        public async Task DeleteTrans_SendsToAllSitesAndNeedsThePacketDateHelpers()
        {
            FormDataStore store = await CreateStore();
            store.SetFieldValue("sendtosite", "c", "", "*3", "", 1, 0, 0, 1, 0, false);
            await Assert.ThrowsAsync<NotSupportedException>(() => store.DeleteTransAsync(101));

            store.Settings.NowStringWithPriority = p => p + "T";
            store.Settings.LenMaxSiteNo = 2;
            _sql.Clear();
            await store.DeleteTransAsync(101);

            string[] inserts = _sql.Where(sql => sql.StartsWith("INSERT INTO SendPkts", StringComparison.Ordinal)).ToArray();
            Assert.Equal(3, inserts.Length);
            Assert.Contains("'99T01', 1, 'lvreq', 'asha', 'd'", inserts[0]);
            Assert.Equal("d", store.SyncAction);
        }

        [Fact]
        public async Task ShowProgress_ReportsToTheProgressPanel()
        {
            FormDataStore store = await CreateStore();
            var shown = new List<string>();
            store.ProgressBar = shown.Add;
            store.ShowProgress("Storing row no. 2");
            Assert.Equal(new[] { "Storing row no. 2" }, shown);
        }
    }
}
