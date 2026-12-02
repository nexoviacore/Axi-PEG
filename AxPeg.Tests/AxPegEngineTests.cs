using System.Data;
using AxPeg.Lib.Interfaces;
using AxPeg.Repositories.Interfaces;
using AxPeg.Services.Peg;
using Moq;
using Xunit;

namespace AxPeg.Tests
{
    /// <summary>
    /// Smoke tests for the uAxPEG 1.pas port. They pin the control flow and the SQL
    /// effects against a fake repository; parity evidence still comes from the harness.
    /// </summary>
    public class AxPegEngineTests
    {
        private static readonly string[] DefinitionColumns =
        {
            "ProcessName", "TaskName", "TaskType", "IndexNo", "SubIndexNo", "TaskDescription", "ProcessOwner", "Transid",
            "KeyField", "processownerflg", "assigntoflg", "AssignToActor", "AssignToRole", "MapField", "formfieldname",
            "assignto", "skiplevelcnd", "approvecmt", "rejectcmt", "returncmt", "escalation", "reminder",
            "usebusinessdatelogic", "useridentificationfilter", "useridentificationfilter_of", "mapfield_group",
            "ExecOnApprove", "DisplayIcon", "DisplayTitle", "DIsplaySubTitle", "DisplayButtons", "DIsplayContent",
            "returnable", "allowsend", "allowsendflg", "sendtoactor", "initiator_approval", "displaymcontent",
            "isoptional", "autoapprove", "approvereasons", "defapptext", "returnreasons", "defrettext",
            "rejectreasons", "defregtext", "tasknotification", "orphan_autoapproval", "Applicability",
            "groupwithprior", "parenttaskname", "NextTask",
        };

        private readonly List<string> _executed = new();
        private Func<string, DataTable?> _respond = _ => null;

        private AxPegEngine CreateEngine(string dbType = "postgre")
        {
            var db = new Mock<IStoreDataRepository>();
            db.Setup(d => d.GetDbTypeAsync()).ReturnsAsync(dbType);
            db.Setup(d => d.ExecuteQueryAsync(It.IsAny<string>()))
                .ReturnsAsync((string sql) => _respond(sql) ?? new DataTable());
            db.Setup(d => d.ExecuteNonQueryAsync(It.IsAny<string>()))
                .Callback((string sql) => _executed.Add(sql))
                .ReturnsAsync(1);

            var runtime = new Mock<IAxRuntime>();
            runtime.Setup(r => r.GenerateIdAsync()).ReturnsAsync("1001");
            runtime.Setup(r => r.GetDateTimeStampString()).Returns("20261202143005123");

            return new AxPegEngine(db.Object, runtime.Object, Mock.Of<IPegTaskActions>(), Mock.Of<IPegNotificationPublisher>(), Mock.Of<IPegAmendmentStore>());
        }

        private static DataTable Definitions(params Dictionary<string, string>[] rows)
        {
            var table = new DataTable();
            foreach (string column in DefinitionColumns)
            {
                table.Columns.Add(column);
            }

            foreach (Dictionary<string, string> values in rows)
            {
                DataRow row = table.NewRow();
                foreach (string column in DefinitionColumns)
                {
                    row[column] = string.Empty;
                }

                row["ProcessName"] = "Leave";
                row["Transid"] = "lvreq";
                row["KeyField"] = "docno";
                foreach (KeyValuePair<string, string> pair in values)
                {
                    row[pair.Key] = pair.Value;
                }

                table.Rows.Add(row);
            }

            return table;
        }

        private static Dictionary<string, string> Row(string taskType, string taskName = "", string indexNo = "2", string applicability = "") =>
            new() { ["TaskType"] = taskType, ["TaskName"] = taskName, ["IndexNo"] = indexNo, ["Applicability"] = applicability };

        private static PegContext Context(Func<string, string>? evaluate = null) => new()
        {
            TransType = "lvreq",
            UserName = "alice",
            PrimaryTable = "leavereq",
            LastSavedRecordId = 5,
            GetFieldValue = (name, _) => name == "docno" ? "LV-1" : string.Empty,
            EvaluateExpression = evaluate,
        };

        private IEnumerable<string> ActiveTaskInserts() => _executed.Where(sql => sql.StartsWith("INSERT INTO AxActiveTasks ", StringComparison.Ordinal));

        [Fact]
        public async Task EVALProcessSet_TakesElseBranch_WhenIfConditionIsFalse()
        {
            AxPegEngine engine = CreateEngine();
            DataTable rows = Definitions(
                Row("if", applicability: "cond1"),
                Row("approve", "ManagerApproval"),
                Row("else"),
                Row("approve", "HRApproval"),
                Row("end"));
            PegContext ctx = Context(expr => expr == "cond1" ? "f" : string.Empty);
            ctx.IsFirstMake = false;
            ctx.PEGGlobalKeyValue = "LV-1";

            await engine.EVALProcessSetAsync(ctx, rows.Rows.Cast<DataRow>().ToList(), 0);

            string insert = Assert.Single(ActiveTaskInserts());
            Assert.Contains("'HRApproval'", insert);
        }

        [Fact]
        public async Task EVALProcessSet_StopsBeforeAnyWrite_WhenFirstMakeConditionIsFalse()
        {
            AxPegEngine engine = CreateEngine();
            DataTable rows = Definitions(Row("make", "Request", "1", "cond"), Row("approve", "ManagerApproval"));
            PegContext ctx = Context(_ => "f");

            await engine.EVALProcessSetAsync(ctx, rows.Rows.Cast<DataRow>().ToList(), 0);

            Assert.Empty(_executed);
        }

        [Fact]
        public async Task UpdateWFstatusInPrimaryTable_MapsStatusToAppDesc()
        {
            AxPegEngine engine = CreateEngine();

            await engine.UpdateWFstatusInPrimaryTableAsync(Context(), "2", "0", "Returned");

            Assert.Equal("update leavereq set app_level=2,app_desc=3,app_slevel=0 where leavereqid=5", Assert.Single(_executed));
        }

        [Fact]
        public async Task CancelPEGActiveTasks_RecordsCancelledStatusForEachOpenTask()
        {
            AxPegEngine engine = CreateEngine();
            _respond = sql =>
            {
                if (sql.Contains("lower(tasktype)='make'"))
                {
                    return Definitions(Row("make", "Request", "1"));
                }

                if (sql.StartsWith("Select KeyField", StringComparison.Ordinal))
                {
                    var keyField = new DataTable();
                    keyField.Columns.Add("KeyField");
                    keyField.Rows.Add("docno");
                    return keyField;
                }

                if (sql.Contains("DISTINCT ON"))
                {
                    DataTable open = Definitions(Row("approve", "ManagerApproval"));
                    open.Columns.Add("TaskId");
                    open.Rows[0]["TaskId"] = "T-9";
                    return open;
                }

                return null;
            };
            PegContext ctx = Context();
            ctx.CancelRemarks = "duplicate";
            ctx.CancelledBy = "alice";
            ctx.CancelledOn = "2026-12-02";

            await engine.CancelPEGActiveTasksAsync(ctx);

            string insert = Assert.Single(_executed);
            Assert.StartsWith("INSERT INTO AxActiveTaskStatus ", insert);
            Assert.Contains("'T-9'", insert);
            Assert.Contains("'cancelled'", insert);
            Assert.Contains("'duplicate'", insert);
        }

        [Fact]
        public async Task GetNextTask_V1_RaisesWhenNextTaskExpressionNamesMissingTask()
        {
            AxPegEngine engine = CreateEngine();
            _respond = sql => sql.Contains("from AxProcessDef where")
                ? Definitions(new Dictionary<string, string> { ["TaskType"] = "make", ["TaskName"] = "Request", ["IndexNo"] = "1", ["NextTask"] = "expr" })
                : null;

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                engine.GetNextTaskAsync(Context(_ => "Missing"), "Request", "Leave", "lvreq"));

            Assert.Equal("Task Missing not found.", ex.Message);
        }

        [Theory]
        [InlineData("1")]
        [InlineData("12.5")]
        public void Num_AcceptsNumbers(string value) => Assert.Equal(value, PegLegacy.Num(value));

        [Theory]
        [InlineData("1 or 1=1")]
        [InlineData("1; drop table axusers")]
        [InlineData("")]
        public void Num_RejectsNonNumericInput(string value) => Assert.Throws<FormatException>(() => PegLegacy.Num(value));

        [Fact]
        public void Q_DoublesEmbeddedQuotes() => Assert.Equal("'O''Brien'", PegLegacy.Q("O'Brien"));

        [Fact]
        public void ReplaceValueInString_ReplacesExistingValue() =>
            Assert.Equal("a=1,static.ax__don=NEW,b=2", PegLegacy.ReplaceValueInString("a=1,static.ax__don=OLD,b=2", "static.ax__don", "NEW"));

        [Fact]
        public void ReplaceValueInString_PrependsMissingValue() =>
            Assert.Equal("static.ax__don=NEW,a=1", PegLegacy.ReplaceValueInString("a=1", "static.ax__don", "NEW"));

        [Fact]
        public void ConvertTimestampToDateTime_UsesDelphiFormats() =>
            Assert.Equal("02/12/2026 14:30:05", PegLegacy.ConvertTimestampToDateTime("20261202143005123", "dd/mm/yyyy", "hh:nn:ss"));

        [Fact]
        public void GetNthString_ReturnsEmptyBeyondLastToken()
        {
            Assert.Equal("b", PegLegacy.GetNthString("a,b", 2));
            Assert.Equal(string.Empty, PegLegacy.GetNthString("a,b", 3));
            Assert.Equal("title", PegLegacy.GetNthString("icon$#$title", 2, "$#$"));
        }
            [Fact]
        public void DeleteAndAddValue_MovesReplacementToFront() =>
            Assert.Equal("you,bob,carol", PegLegacy.DeleteAndAddValue("bob,alice,carol", "alice", "you"));

        [Fact]
        public void SplitString_KeepsTrailingEmptyColumnOnlyForTilde()
        {
            Assert.Equal(new[] { "a", "b", "" }, PegLegacy.SplitString("a~b~", "~"));
            Assert.Equal(new[] { "a", "b" }, PegLegacy.SplitString("a$$b$$", "$$"));
        }

        [Fact]
        public void ConvertDataStringToJson_KeepsChangedFieldsAndNumbersDeletedRows()
        {
            string row1 = "amount~1~1~x~10~20~x~t~Amount~dc1~Header~edit~~";
            string unchanged = "remarks~1~1~x~a~a~x~f~Remarks~dc1~Header~edit~~";
            string deletedA = "qty~-1~2~x~5~~x~t~Qty~dc2~Lines~delete~2~";
            string deletedB = "qty~-1~3~x~6~~x~t~Qty~dc2~Lines~delete~2,3~";

            string json = AxPegEngine.ConvertDataStringToJson(string.Join("$$", row1, unchanged, deletedA, deletedB));

            Assert.Equal(
                "{\"amount_1\":{\"row\":\"1\",\"oldvalue\":\"10\",\"newvalue\":\"20\",\"fieldcaption\":\"Amount\",\"dcname\":\"dc1\",\"dccaption\":\"Header\",\"datamode\":\"edit\"}," +
                "\"qty_-1\":{\"row\":\"2\",\"oldvalue\":\"5\",\"newvalue\":\"\",\"fieldcaption\":\"Qty\",\"dcname\":\"dc2\",\"dccaption\":\"Lines\",\"datamode\":\"delete\"}," +
                "\"qty_-2\":{\"row\":\"3\",\"oldvalue\":\"6\",\"newvalue\":\"\",\"fieldcaption\":\"Qty\",\"dcname\":\"dc2\",\"dccaption\":\"Lines\",\"datamode\":\"delete\"}," +
                "\"axdeleterows\":{\"deletedrno\":\"2,3\",\"deleteddcno\":\"\"}}",
                json);
        }

        [Fact]
        public async Task CreatePEGorAmendDataJSON_PutsTaskFieldsConfigsThenAmendData()
        {
            AxPegEngine engine = CreateEngine();
            _respond = sql =>
            {
                if (!sql.StartsWith("select returnable", StringComparison.Ordinal))
                {
                    return null;
                }

                var configs = new DataTable();
                foreach (string column in new[] { "returnable", "action_buttons", "taskbuttons", "showbuttons", "cmsg_appcheck", "cmsg_return", "cmsg_reject", "approve_forwardto", "return_to_priorindex" })
                {
                    configs.Columns.Add(column);
                }

                configs.Rows.Add("T", "", "", "", "", "", "", "", "F");
                return configs;
            };
            var task = new DataTable();
            foreach (string column in new[] { "transid", "taskid", "indexno", "taskname", "processname", "keyfield", "keyvalue", "tasktype", "displaytitle", "approvalcomments", "rejectcomments", "returncomments", "approvereasons", "defapptext", "returnreasons", "defrettext", "rejectreasons", "defregtext" })
            {
                task.Columns.Add(column);
            }

            task.Rows.Add("lvreq", "T-1", "2", "Manager \"A\"", "Leave", "docno", "LV-1", "approve", "", "", "", "", "", "", "", "", "", "");

            string json = await engine.CreatePEGorAmendDataJSONAsync(Context(), task.Rows.Cast<DataRow>().ToList(), "{ \"x\" : 1 }");

            Assert.StartsWith("{\"transid\":\"lvreq\",\"taskid\":\"T-1\",\"levelno\":\"2\",\"taskname\":\"Manager \\\"A\\\"\",", json);
            Assert.Contains("\"defregtext\":\"\",\"returnable\":\"T\",", json);
            Assert.EndsWith("\"return_to_priorindex\":\"F\",\"amenddata\":{\"x\":1}}", json);
        }

        [Fact]
        public async Task SaveAmend_RaisesAndResetsFlags_WhenAmendmentStoreIsNotMigrated()
        {
            var engine = new AxPegEngine(Mock.Of<IStoreDataRepository>(), Mock.Of<IAxRuntime>(), Mock.Of<IPegTaskActions>(),
                Mock.Of<IPegNotificationPublisher>(), new PendingPegAmendmentStore());
            PegContext ctx = Context();
            ctx.IsPegAttached = true;

            await Assert.ThrowsAsync<InvalidOperationException>(() => engine.SaveAmendAsync(ctx));

            Assert.False(ctx.IsAmendment);
            Assert.False(ctx.PEGAttachedForActions);
            Assert.Empty(_executed);
        }

        [Fact]
        public async Task IsPegTaskInitiated_IsReadOnly_WhenTaskIsPendingWithAnotherUser()
        {
            AxPegEngine engine = CreateEngine();
            _respond = sql =>
            {
                if (sql.StartsWith("Select KeyField", StringComparison.Ordinal))
                {
                    var keyField = new DataTable();
                    keyField.Columns.Add("KeyField");
                    keyField.Rows.Add("docno");
                    return keyField;
                }

                if (sql.Contains("SELECT DISTINCT a.processname"))
                {
                    var process = new DataTable();
                    process.Columns.Add("processname");
                    process.Rows.Add("Leave");
                    return process;
                }

                if (sql.StartsWith("SELECT a.*, ats.taskstatus", StringComparison.Ordinal))
                {
                    var open = new DataTable();
                    foreach (string column in new[] { "Processname", "Taskname", "tasktype", "touser", "Initiator", "transid", "priortaskname", "priorindex", "priorusername", "EventDateTime", "taskstatus", "statustext", "actuser" })
                    {
                        open.Columns.Add(column);
                    }

                    open.Rows.Add("Leave", "ManagerApproval", "approve", "bob", "carol", "lvreq", "Request", "1", "carol", "20261202143005123", "made", "", "carol");
                    return open;
                }

                return null;
            };
            PegContext ctx = Context();

            bool readOnly = await engine.IsPegTaskInitiatedAsync(ctx);

            Assert.True(readOnly);
            Assert.True(ctx.AxPegReadOnlyTrans);
            Assert.StartsWith("$#*#$false$##$", ctx.AxPegStatus);
            Assert.Equal("carol", ctx.CurrentPEGInitiator);
        }
    }
}
