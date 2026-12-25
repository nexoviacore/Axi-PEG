using System.Data;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using AxPeg.Lib.Interfaces;
using AxPeg.Repositories.Interfaces;
using AxPeg.Services.Peg;
using AxPeg.Services.Peg.Actions;
using Moq;
using Xunit;

namespace AxPeg.Tests
{
    /// <summary>
    /// Smoke tests for the uAxPEGActions 1.pas port: request validation, the generated
    /// payloads, the save payload and XML, and the seams. Parity evidence still comes from the harness.
    /// </summary>
    public class AxPegActionsEngineTests
    {
        private readonly List<string> _queries = new();
        private readonly List<string> _executed = new();
        private Func<string, DataTable?> _respond = _ => null;
        private readonly Mock<IPegFormRuntime> _forms = new();

        private AxPegActionsEngine CreateEngine(IPegFormRuntime? forms = null)
        {
            var db = new Mock<IAxPegRepository>();
            db.Setup(d => d.GetDbTypeAsync()).ReturnsAsync("postgre");
            db.Setup(d => d.ExecuteQueryAsync(It.IsAny<string>()))
                .Callback((string sql) => _queries.Add(sql))
                .ReturnsAsync((string sql) => _respond(sql) ?? new DataTable());
            db.Setup(d => d.ExecuteNonQueryAsync(It.IsAny<string>()))
                .Callback((string sql) => _executed.Add(sql))
                .ReturnsAsync(1);

            var runtime = new Mock<IAxRuntime>();
            runtime.Setup(r => r.GenerateIdAsync()).ReturnsAsync("1001");
            runtime.Setup(r => r.GetDateTimeStampString()).Returns("20261202143005123");

            return new AxPegActionsEngine(db.Object, runtime.Object, forms ?? _forms.Object,
                new PendingPegActionsMessaging(), new PendingPegAmendRuntime());
        }

        private static DataTable Table(params (string Column, string Value)[] row)
        {
            var table = new DataTable();
            foreach ((string column, _) in row)
            {
                table.Columns.Add(column);
            }

            table.Rows.Add(row.Select(pair => (object)pair.Value).ToArray());
            return table;
        }

        private static JsonObject ApproveRequest(string userName = "amit") => new()
        {
            ["axapprove"] = new JsonObject
            {
                ["axpapp"] = "trainee",
                ["username"] = userName,
                ["transid"] = "lvreq",
                ["taskid"] = "T1",
                ["taskname"] = "Approve1",
                ["processname"] = "Leave",
                ["keyfield"] = "docno",
                ["keyvalue"] = "D1",
                ["status"] = "approved",
            },
        };

        [Fact]
        public async Task AxApprove_MissingUsername_RaisesPascalMessageAndClearsQueueing()
        {
            var ctx = new PegActionsContext();

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => CreateEngine().AxApproveAsync(ctx, ApproveRequest(userName: "")));

            Assert.Equal("Username not specified in the AxApprove service request.", ex.Message);
            Assert.False(ctx.AddPublishRMQObjToList);
            Assert.Empty(_executed);
        }

        [Fact]
        public async Task AxReject_MissingTaskId_RaisesFailedJson()
        {
            var request = new JsonObject
            {
                ["axreject"] = new JsonObject { ["username"] = "amit", ["transid"] = "lvreq" },
            };

            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() => CreateEngine().AxRejectAsync(new PegActionsContext(), request));

            Assert.Equal("{\"status\":\"failed\",\"msg\":\"TaskId not specified in the AxReject service request.\"}", ex.Message);
        }

        [Fact]
        public async Task AxForward_MissingAxpapp_ReturnsErrorJsonWithoutTouchingTheDatabase()
        {
            JsonObject result = await CreateEngine().AxForwardAsync(new PegActionsContext(), new JsonObject { ["axforward"] = new JsonObject() });

            Assert.Equal("failed", result["error"]!["status"]!.GetValue<string>());
            Assert.Equal("application(axpapp) not specified in the AxForward service request.", result["error"]!["msg"]!.GetValue<string>());
            Assert.Empty(_queries);
        }

        [Fact]
        public async Task AxReturn_MissingPassword_ReturnsFailedJson()
        {
            var request = new JsonObject { ["axreturn"] = new JsonObject { ["axpapp"] = "trainee", ["username"] = "amit" } };

            JsonObject result = await CreateEngine().AxReturnAsync(new PegActionsContext(), request);

            Assert.Equal("Password not specified in the AxReturn service request.", result["msg"]!.GetValue<string>());
        }

        [Fact]
        public async Task AxApprove_WithoutFormRuntime_FailsBeforeAnyWrite()
        {
            var ctx = new PegActionsContext();

            await Assert.ThrowsAsync<NotSupportedException>(() => CreateEngine(new PendingPegFormRuntime()).AxApproveAsync(ctx, ApproveRequest()));

            Assert.Empty(_executed);
            Assert.Equal("T1", ctx.GlobTaskId);
        }

        [Fact]
        public async Task DoAutoForwardForSameUser_SwallowsTheNestedApprovalFailure()
        {
            _respond = sql => sql.Contains("fromuser = a.touser")
                ? Table(("TaskId", "T2"), ("Transid", "lvreq"), ("ProcessName", "Leave"), ("TaskName", "Approve2"),
                    ("KeyField", "docno"), ("Keyvalue", "D1"), ("TaskType", "approve"))
                : sql.StartsWith("Select * from AxActiveTasks")
                    ? Table(("TaskId", "T1"), ("Transid", "lvreq"), ("ProcessName", "Leave"), ("Keyvalue", "D1"))
                    : null;
            var ctx = new PegActionsContext { SessionUserName = "amit", AppName = "trainee" };

            await CreateEngine(new PendingPegFormRuntime()).DoAutoForwardForSameUserAsync(ctx, "T1");

            Assert.Contains(_queries, sql => sql.Contains("a.processname = 'Leave'") && sql.Contains("a.keyvalue = 'D1'"));
            Assert.Empty(_executed);
            Assert.Equal("The task was automatically forwarded.", ctx.GlobStatusText);
        }

        [Fact]
        public async Task PreparePayload_CarriesAmendmentRecordAndBulkTexts()
        {
            _respond = sql => sql.Contains("from AxActiveTaskStatus") ? Table(("RecordId", "555")) : null;
            var ctx = new PegActionsContext
            {
                AppName = "trainee", SessionUserName = "amit", IsAmendment = true, IsPEGAttached = false,
                AxBulkStatusText = "bulk", GlobStatusReason = "why",
            };

            JsonObject payload = await CreateEngine().PreparePEGAxPEGActionsRequestPayloadAsync(ctx, "axapprove", "approved",
                "lvreq", "T1", "Leave", "Approve1", "docno", "D1", "u2");

            var inner = payload["axapprove"]!.AsObject();
            Assert.Equal(new[] { "axapprove", "globalvars", "uservars" }, payload.Select(p => p.Key));
            Assert.Equal("trainee", inner["axpapp"]!.GetValue<string>());
            Assert.Equal("amit", inner["username"]!.GetValue<string>());
            Assert.Equal("true", inner["isamendment"]!.GetValue<string>());
            Assert.Equal("555", inner["recordid"]!.GetValue<string>());
            Assert.False(inner.ContainsKey("ispeg"));
            Assert.Equal("bulk", inner["statustext"]!.GetValue<string>());
            Assert.Equal("why", inner["statusreason"]!.GetValue<string>());
            Assert.Equal("u2", inner["sendtouser"]!.GetValue<string>());
            Assert.Equal("bulk", ctx.GlobStatusText);
        }

        [Fact]
        public async Task GetBulkTaskDataset_QuotesEachTaskId()
        {
            await CreateEngine().GetBulkTaskDatasetAsync("T1,T2') or ('1'='1", "amit");

            Assert.Contains("TaskId in ('T1','T2'') or (''1''=''1')", _queries.Single());
        }

        [Fact]
        public void HasTstructData_RewritesDottedKeysAndDetectsFormFields()
        {
            var ctx = new PegActionsContext
            {
                Struct = new PegStructInfo("lvreq", "leave", new[] { new PegFormField("days", 1, false) }),
            };
            var data = new JsonObject { ["dc1.days"] = "3", ["remarks"] = "ok", ["dc1.other"] = "x" };

            bool result = AxPegActionsEngine.HasTstructData(ctx, data, "lvreq");

            Assert.True(result);
            Assert.Equal(new[] { "remarks", "days", "other" }, data.Select(p => p.Key));
            Assert.Equal("3", data["days"]!.GetValue<string>());
        }

        [Fact]
        public void UpdatedRecIDinJSON_SetsRecordIdAndRowText()
        {
            var input = new JsonObject { ["username"] = "amit", ["recordid"] = "0", ["changedrows"] = new JsonObject() };
            JsonObject payload = AxPegActionsEngine.GetSaveFormPayLoad(input, "lvreq",
                "[ {\"axp_recid1\": [  { \"rowno\": \"001\", \"text\": \"0\", \"columns\":{\"days\":\"3\"}}]}]");

            JsonObject updated = AxPegActionsEngine.UpdatedRecIDinJSON(payload, "lvreq", "777")!;

            var saveData = updated["savedata"]!.AsObject();
            Assert.Equal("777", saveData["recordid"]!.GetValue<string>());
            Assert.Equal("777", saveData["recdata"]![0]!["axp_recid1"]![0]!["text"]!.GetValue<string>());
            Assert.Equal("lvreq", saveData["transid"]!.GetValue<string>());
        }

        [Fact]
        public void ConvertJSONToXMLDoc_BuildsTheTransactionDocument()
        {
            var input = new JsonObject
            {
                ["axpapp"] = "trainee", ["username"] = "amit", ["recordid"] = "0",
                ["changedrows"] = new JsonObject { ["dc1"] = "1" },
            };
            JsonObject payload = AxPegActionsEngine.GetSaveFormPayLoad(input, "lvreq",
                "[ {\"axp_recid1\": [  { \"rowno\": \"001\", \"text\": \"0\", \"columns\":{\"days\":\"3&gt;2\",\"leavetype\":{\"text\":\"CL\",\"id\":\"9\"}}}]}]");

            XDocument xml = AxPegActionsEngine.ConvertJSONToXMLDoc(payload, savingData: true);

            XElement root = xml.Root!;
            Assert.Equal("transaction", root.Name.LocalName);
            Assert.Equal("trainee", root.Attribute("axpapp")!.Value);
            Assert.Equal(string.Empty, root.Attribute("changedrows")!.Value);
            XElement data = root.Element("data")!;
            Assert.Equal("lvreq", data.Attribute("transid")!.Value);
            Assert.Equal("001", data.Element("axp_recid1")!.Attribute("rowno")!.Value);
            Assert.Equal("3>2", data.Element("days")!.Value);
            Assert.Equal("CL", data.Element("leavetype")!.Value);
            Assert.Equal("9", data.Element("leavetype")!.Attribute("id")!.Value);
            Assert.Equal("1", root.Element("changedrows")!.Element("dc1")!.Value);
            Assert.NotNull(root.Element("axprops"));
        }

        [Fact]
        public async Task SaveForm_LoadsTheMakeRecordAndSavesFormData()
        {
            _respond = sql => sql.Contains("from AxActiveTaskStatus") ? Table(("RecordId", "42")) : null;
            var session = new Mock<IPegFormSession>();
            session.SetupGet(s => s.TransId).Returns("lvreq");
            session.Setup(s => s.ValidateAndSaveAsync(false, false)).ReturnsAsync("{\"saved\":true}");
            _forms.Setup(f => f.CreateSessionAsync(It.IsAny<PegActionsContext>(), "lvreq")).ReturnsAsync(session.Object);
            var ctx = new PegActionsContext { Request = ApproveRequest(), HasTstructData = true, ServiceName = "AxApprove" };
            JsonObject payload = AxPegActionsEngine.GetSaveFormPayLoad(new JsonObject { ["recordid"] = "0", ["changedrows"] = new JsonObject() },
                "lvreq", "[ {\"axp_recid1\": [  { \"rowno\": \"001\", \"text\": \"0\", \"columns\":{\"days\":\"3\"}}]}]");

            string result = await CreateEngine().SaveFormAsync(ctx, payload, "lvreq", "axapprove");

            Assert.Equal("{\"saved\":true}", result);
            Assert.Same(session.Object, ctx.Form);
            Assert.Same(session.Object, ctx.HostFormSession);
            Assert.Equal("D1", ctx.GlobKeyValue);
            Assert.Equal("AxApprove", ctx.ServiceName);
            session.Verify(s => s.RegisterVar("docno", 'c', "D1"));
            session.Verify(s => s.LoadDataAsync(42));
            session.Verify(s => s.SubmitAsync(It.Is<XDocument>(x => x.Root!.Element("data")!.Attribute("recordid")!.Value == "42"), true));
        }

        [Fact]
        public async Task SaveForm_WithoutFormFields_OnlyRegistersValues()
        {
            var session = new Mock<IPegFormSession>();
            session.SetupGet(s => s.TransId).Returns("LVREQ");
            var ctx = new PegActionsContext { Request = ApproveRequest(), HostFormSession = session.Object };
            JsonObject payload = AxPegActionsEngine.GetSaveFormPayLoad(new JsonObject { ["recordid"] = "0", ["changedrows"] = new JsonObject() },
                "lvreq", "[]");

            string result = await CreateEngine().SaveFormAsync(ctx, payload, "lvreq", "axapprove");

            Assert.Contains("Form data not found", result);
            _forms.Verify(f => f.CreateSessionAsync(It.IsAny<PegActionsContext>(), It.IsAny<string>()), Times.Never);
            session.Verify(s => s.SubmitAsync(It.IsAny<XDocument>(), false));
            session.Verify(s => s.ValidateAndSaveAsync(It.IsAny<bool>(), It.IsAny<bool>()), Times.Never);
        }

        [Theory]
        [InlineData("1", "DOC-12", "\",\"DOC\":\"12\"")]
        [InlineData("2", "[a]b", "a,")]
        [InlineData("3", "a\"b", "a\\\"b")]
        [InlineData("4", "1234567middle12345678", "middle")]
        public void ChangeFormatForSplitresult_MatchesPascal(string param, string input, string expected) =>
            Assert.Equal(expected, AxPegActionsEngine.ChangeFormatForSplitresult(input, param));

        [Fact]
        public void MakeValidJsonString_DoublesTheLineBreakEscapes()
        {
            Assert.Equal("a\\\\\\\\r\\\\\\\\nb^^dq", AxPegActionsEngine.MakeValidJsonString(" a\r\nb\" "));
        }
    }
}
