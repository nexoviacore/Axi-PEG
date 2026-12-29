using System.Data;
using System.Text.Json.Nodes;
using AxPeg.Lib.Interfaces;
using AxPeg.Repositories.Interfaces;
using AxPeg.Services.Peg;
using AxPeg.Services.Peg.Actions;
using Moq;
using Xunit;

namespace AxPeg.Tests
{
    /// <summary>DoBulkAxApprove runs AxApprove once per task on one context.</summary>
    public class BulkApproveRecordTests
    {
        private static DataTable Table(string columns, params string[][] rows)
        {
            var table = new DataTable();
            foreach (string column in columns.Split(','))
            {
                table.Columns.Add(column);
            }

            foreach (string[] row in rows)
            {
                table.Rows.Add(row.Cast<object>().ToArray());
            }

            return table;
        }

        private static DataTable Respond(string sql)
        {
            if (sql.StartsWith("select RecordId from AxActiveTaskStatus"))
            {
                return Table("RecordId", new[] { sql.Contains("'D2'") || sql.Contains("'T2'") ? "2" : "1" });
            }

            if (sql.StartsWith("Select eventdatetime from AxActiveTasks"))
            {
                return Table("eventdatetime", new[] { "20261226100000000" });
            }

            return sql.StartsWith("Select * from AxActiveTasks where  TaskId in")
                ? Table("TaskId,ProcessName,Transid,TaskName,KeyField,Keyvalue",
                    new[] { "T1", "Leave", "lvreq", "Approve1", "docno", "D1" },
                    new[] { "T2", "Leave", "lvreq", "Approve1", "docno", "D2" })
                : new DataTable();
        }

        [Fact]
        public async Task EachTask_LoadsItsOwnRecord()
        {
            var db = new Mock<IAxPegRepository>();
            db.Setup(d => d.GetDbTypeAsync()).ReturnsAsync("postgre");
            db.Setup(d => d.ExecuteQueryAsync(It.IsAny<string>())).ReturnsAsync((string sql) => Respond(sql));
            db.Setup(d => d.ExecuteNonQueryAsync(It.IsAny<string>())).ReturnsAsync(1);
            var session = new Mock<IPegFormSession>();
            session.SetupGet(s => s.TransId).Returns("lvreq");
            session.Setup(s => s.LoadDataAsync(It.IsAny<double>())).Returns(Task.CompletedTask);
            var forms = new Mock<IPegFormRuntime>();
            forms.Setup(f => f.LoadStructAsync(It.IsAny<PegActionsContext>(), "lvreq"))
                .ReturnsAsync(new PegStructInfo("lvreq", "lvreq", new[] { new PegFormField("days", 1, false) }));
            forms.Setup(f => f.CreateSessionAsync(It.IsAny<PegActionsContext>(), "lvreq")).ReturnsAsync(session.Object);
            var runtime = Mock.Of<IAxRuntime>(r => r.GetDateTimeStampString() == "20261226120000000" && r.GenerateIdAsync() == Task.FromResult("1001"));
            var engine = new AxPegActionsEngine(db.Object, runtime, forms.Object, new PendingPegActionsMessaging(), new PendingPegAmendRuntime());

            await engine.DoBulkAxApproveAsync(new PegActionsContext { AppName = "app", SessionUserName = "amit" }, new JsonObject
            {
                ["axapprove"] = new JsonObject { ["axpapp"] = "app", ["username"] = "amit", ["taskid"] = "T1,T2" },
            });

            session.Verify(s => s.LoadDataAsync(1), Times.Once);
            session.Verify(s => s.LoadDataAsync(2), Times.Once);
        }
    }
}
