using System.Data;
using System.Text.Json.Nodes;
using AxPeg.Lib.Interfaces;
using AxPeg.Repositories.Interfaces;
using AxPeg.Services.Interfaces;
using AxPeg.Services.Peg;
using AxPeg.Services.Peg.Actions;
using AxPeg.Services.PegRest;
using AxPeg.Services.Storage;
using Moq;
using Xunit;

namespace AxPeg.Tests
{
    /// <summary>When an edit may be held as an amendment, and what a hold must leave behind.</summary>
    public class AmendHoldRuleTests
    {
        private readonly Mock<IAxPegRepository> _db = new();
        private readonly Mock<IAxPegEngine> _peg = new();
        private int _tasks;

        private FormDataStore Store(bool amendment = true, bool normalProcess = false, string value = "new", string oldValue = "old")
        {
            _db.Setup(d => d.GetDbTypeAsync()).ReturnsAsync("postgre");
            _db.Setup(d => d.GetDataRowCountAsync("axprocessdefv2 p", "*", It.IsAny<string>(), "")).ReturnsAsync(1);
            _db.Setup(d => d.GetDataRowCountAsync(It.Is<string>(t => t.Contains(" join axpdef_peg_processmaster") && !t.Contains("left join")), "*", It.IsAny<string>(), ""))
                .ReturnsAsync(amendment ? 1 : 0);
            _db.Setup(d => d.GetDataRowCountAsync(It.Is<string>(t => t.Contains("left join axpdef_peg_processmaster")), "*", It.IsAny<string>(), ""))
                .ReturnsAsync(normalProcess ? 1 : 0);
            _db.Setup(d => d.GetDataRowCountAsync("AxActiveTasks", "*", It.Is<string>(w => w.Contains("lower(keyvalue) = 'k1'") && w.Contains("<> 'make'")), ""))
                .ReturnsAsync(() => _tasks);
            var keys = new DataTable();
            keys.Columns.Add("keyfield");
            keys.Rows.Add("code");
            _db.Setup(d => d.ExecuteQueryAsync(It.IsAny<string>())).ReturnsAsync(keys);
            _peg.Setup(p => p.SaveAmendAsync(It.IsAny<PegContext>())).Callback(() => _tasks++).Returns(Task.CompletedTask);

            var def = new StructDef { TransId = "lvreq", Tables = "leave" };
            def.Flds.Add(new StructField { FieldName = "code", FrameNo = 1, TableName = "leave", DataType = "c", OrderNo = 1 });
            def.Flds.Add(new StructField { FieldName = "reason", Caption = "Reason", FrameNo = 1, TableName = "leave", DataType = "c", OrderNo = 2 });
            def.Frames.Add(new StructFrame { FrameNo = 1, TableName = "leave", StartIndex = 0, FieldCount = 2 });
            var store = new FormDataStore(_db.Object, Mock.Of<IAxRuntime>(), def, "lvreq")
            {
                UserName = "alice",
                AxPeg = _peg.Object,
                LastSavedRecordId = 101,
            };
            store.SubmitValue("code", 1, "K1", "K1", 0, 0, 101);
            store.SubmitValue("reason", 1, value, oldValue, 0, 0, 101);
            return store;
        }

        private void Held(Times times) => _peg.Verify(p => p.SaveAmendAsync(It.IsAny<PegContext>()), times);

        [Fact]
        public async Task AnEdit_IsHeldWithTheStoreDataAndUser()
        {
            FormDataStore store = Store();

            await store.HoldEditAsync(await store.CheckEditCanBeHeldAsync());

            Assert.True(store.AxDataAmended);
            _peg.Verify(p => p.SaveAmendAsync(It.Is<PegContext>(c => c.FormDataStoreObject == store && c.UserName == "alice"
                && c.LastSavedRecordId == 101 && c.IsAmendmentEnabled)), Times.Once);
        }

        [Fact]
        public async Task ARecordAxpertOpensReadOnly_IsRefused()
        {
            _peg.Setup(p => p.FetchAmendForLoadDataAsync(It.IsAny<PegContext>()))
                .Callback((PegContext c) => c.AxPegReadOnlyTrans = true).Returns(Task.CompletedTask);

            var error = await Assert.ThrowsAsync<FormDataStoreException>(() => Store().CheckEditCanBeHeldAsync());
            Assert.Contains("waiting for approval", error.Message);
        }

        [Theory]
        [InlineData(false, false, "no active amendment process")]
        [InlineData(true, true, "both an approval and an amendment")]
        public async Task AFormThatCannotHold_IsRefused(bool amendment, bool normalProcess, string message)
        {
            var error = await Assert.ThrowsAsync<FormDataStoreException>(() => Store(amendment, normalProcess).CheckEditCanBeHeldAsync());
            Assert.Contains(message, error.Message);
        }

        [Theory]
        [InlineData("a~b")]
        [InlineData("a\"b")]
        [InlineData("a\r\nb")]
        [InlineData("a\tb")]
        [InlineData("a$$")]
        public async Task AValueTheStoredListCannotKeep_IsRefusedByCaption(string value)
        {
            foreach (FormDataStore store in new[] { Store(value: value), Store(oldValue: value) })
            {
                var error = await Assert.ThrowsAsync<FormDataStoreException>(() => store.HoldEditAsync("code"));
                Assert.StartsWith("Reason:", error.Message);
            }

            Held(Times.Never());
        }

        [Fact]
        public async Task AHoldWithoutAnApprovalTask_IsRaised()
        {
            FormDataStore store = Store();
            _peg.Setup(p => p.SaveAmendAsync(It.IsAny<PegContext>())).Returns(Task.CompletedTask);

            var error = await Assert.ThrowsAsync<FormDataStoreException>(() => store.HoldEditAsync("code"));
            Assert.Contains("No approval task", error.Message);
        }
    }

    /// <summary>The transaction and answers of AxPegSaveAmend.</summary>
    public class AxPegSaveAmendTests
    {
        public interface IAmendForm : IPegFormSession, IPegAmendSession
        {
        }

        private readonly List<string> _log = new();
        private readonly Mock<IAxPegRepository> _db = new();
        private readonly Mock<IAmendForm> _form = new();
        private readonly PegContext _peg = new();
        private readonly AsbPegRestEngine _engine;
        private Dictionary<string, Dictionary<string, Dictionary<string, string>>>? _held;

        public AxPegSaveAmendTests()
        {
            _db.Setup(d => d.OpenConnectionAsync(It.IsAny<string>())).ReturnsAsync(true);
            _db.Setup(d => d.BeginTransactionAsync()).Callback(() => _log.Add("begin")).Returns(Task.CompletedTask);
            _db.Setup(d => d.CommitTransactionAsync()).Callback(() => _log.Add("commit")).Returns(Task.CompletedTask);
            _db.Setup(d => d.RollbackTransactionAsync()).Callback(() => _log.Add("rollback")).Returns(Task.CompletedTask);

            _form.As<IPegAmendSession>().SetupGet(f => f.PegContext).Returns(_peg);
            _form.As<IPegAmendSession>().Setup(f => f.HoldEditAsync(It.IsAny<IAxPegEngine>(), "app", 101, It.IsAny<Dictionary<string, Dictionary<string, Dictionary<string, string>>>>()))
                .Callback((IAxPegEngine _, string _, double _, Dictionary<string, Dictionary<string, Dictionary<string, string>>> data) =>
                {
                    _log.Add("hold");
                    _held = data;
                }).Returns(Task.CompletedTask);
            var forms = new Mock<IPegFormRuntime>();
            forms.Setup(f => f.CreateSessionAsync(It.IsAny<PegActionsContext>(), "lvreq")).ReturnsAsync(_form.Object);

            var login = new Mock<IAsbSession>();
            login.Setup(s => s.ValidateSessionForMobAsync(It.IsAny<PegRestContext>(), true)).ReturnsAsync(string.Empty);
            var peg = new Mock<IAxPegEngine>();
            peg.Setup(p => p.PushMessagesToRMQAsync(_peg)).Callback(() => _log.Add("publish")).Returns(Task.CompletedTask);

            var amend = new PendingPegAmendRuntime();
            var actions = new AxPegActionsEngine(_db.Object, Mock.Of<IAxRuntime>(), forms.Object, Mock.Of<IPegActionsMessaging>(), amend);
            _engine = new AsbPegRestEngine(_db.Object, Mock.Of<IAxRuntime>(), actions, login.Object, null!, null!, forms.Object, amend, peg.Object);
        }

        private const string Edit = """{"dc1":{"row1":{"axrow_action":"edit","axp_recid":"101","reason":"x","note":null}}}""";

        private Task<JsonObject?> Run(string recordId = "101", string data = Edit) =>
            _engine.AxPegSaveAmendAsync(new JsonObject
            {
                ["axpegsaveamend"] = new JsonObject
                {
                    ["axpapp"] = "app", ["username"] = "alice", ["password"] = "test",
                    ["transid"] = "lvreq", ["recordid"] = recordId, ["submitdata"] = JsonNode.Parse(data),
                },
            });

        [Fact]
        public async Task AHold_IsCommittedThenPublished()
        {
            JsonObject? result = await Run();

            Assert.True("amended" == (string?)result?["pegstatus"], result?.ToJsonString());
            Assert.Equal(new[] { "begin", "hold", "commit", "publish" }, _log);
            Assert.Equal("x", _held!["dc1"]["row1"]["reason"]);
            Assert.Equal(string.Empty, _held["dc1"]["row1"]["note"]);
        }

        [Fact]
        public async Task ASwallowedError_IsRolledBackAndAnswered()
        {
            _peg.NoteStartError(new InvalidOperationException("insert failed"));

            JsonObject? result = await Run();

            Assert.Equal("failed", (string?)result!["pegstatus"]);
            Assert.Contains("insert failed", (string?)result["error"]!["msg"]);
            Assert.Equal(new[] { "begin", "hold", "rollback" }, _log);
        }

        [Theory]
        [InlineData("", Edit)]
        [InlineData("0", Edit)]
        [InlineData("101 or 1=1", Edit)]
        [InlineData("101", "{}")]
        public async Task ABadRequest_IsRefusedBeforeTheDatabase(string recordId, string data)
        {
            JsonObject? result = await Run(recordId, data);

            Assert.Equal("failed", (string?)result!["status"]);
            Assert.Empty(_log);
        }
    }
}
