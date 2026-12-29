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
    /// <summary>When a record saved by another service may start PEG (the StoreTrans rules).</summary>
    public class PegStartRuleTests
    {
        private readonly Mock<IAxPegRepository> _db = new();
        private readonly Mock<IAxPegEngine> _peg = new();
        private int _tasks;

        private FormDataStore Store(bool pegAttached = true, bool amendment = false, string hold = "")
        {
            _db.Setup(d => d.GetDbTypeAsync()).ReturnsAsync("postgre");
            _db.Setup(d => d.GetDataRowCountAsync("AxActiveTasks", "*", "lower(transid) = 'lvreq' and recordid = 101", ""))
                .ReturnsAsync(() => _tasks);
            _db.Setup(d => d.GetDataRowCountAsync("axprocessdefv2 p", "*", It.Is<string>(w => w.Contains("p.transid) = 'lvreq'")), ""))
                .ReturnsAsync(pegAttached ? 1 : 0);
            _db.Setup(d => d.GetDataRowCountAsync(It.Is<string>(t => t.Contains("axpdef_peg_processmaster")), "*", It.IsAny<string>(), ""))
                .ReturnsAsync(amendment ? 1 : 0);
            _peg.Setup(p => p.CheckAxProcessDefAsync(It.IsAny<PegContext>())).Callback(() => _tasks++).Returns(Task.CompletedTask);

            var def = new StructDef { TransId = "lvreq", Tables = "leave" }; // its own flags are not read
            def.Flds.Add(new StructField { FieldName = "Axp_ProcessHold", FrameNo = 1, TableName = "leave", DataType = "c", OrderNo = 1 });
            def.Frames.Add(new StructFrame { FrameNo = 1, TableName = "leave", StartIndex = 0, FieldCount = 1 });
            var store = new FormDataStore(_db.Object, Mock.Of<IAxRuntime>(), def, "lvreq")
            {
                UserName = "alice",
                AxPeg = _peg.Object,
                LastSavedRecordId = 101,
            };
            if (hold != string.Empty)
            {
                store.SubmitValue("Axp_ProcessHold", 1, hold, string.Empty, 0, 0, 101);
            }

            return store;
        }

        private void Engine(Times times) => _peg.Verify(p => p.CheckAxProcessDefAsync(It.IsAny<PegContext>()), times);

        [Fact]
        public async Task ANewRecord_StartsWithItsTransactionAndUser()
        {
            Assert.Equal(PegStartStatus.Started, await Store().StartPegForSavedRecordAsync(newRecord: true));

            _peg.Verify(p => p.CheckAxProcessDefAsync(It.Is<PegContext>(c =>
                c.TransType == "lvreq" && c.LastSavedRecordId == 101 && c.UserName == "alice")), Times.Once);
        }

        [Fact]
        public async Task ASecondStartOfTheSameRecord_IsNotRun()
        {
            await Store().StartPegForSavedRecordAsync(newRecord: true);

            Assert.Equal(PegStartStatus.AlreadyStarted, await Store().StartPegForSavedRecordAsync(newRecord: true));
            Engine(Times.Once());
        }

        [Fact]
        public async Task ANewRecordNoProcessAppliesTo_IsNotApplicable()
        {
            FormDataStore store = Store();
            _peg.Setup(p => p.CheckAxProcessDefAsync(It.IsAny<PegContext>())).Returns(Task.CompletedTask);

            Assert.Equal(PegStartStatus.NotApplicable, await store.StartPegForSavedRecordAsync(newRecord: true));
        }

        [Theory]
        [InlineData(true, PegStartStatus.Resumed)]
        [InlineData(false, PegStartStatus.NotApplicable)]
        public async Task AnEdit_ResumesOnlyAReturnedOrWithdrawnRecord(bool returned, PegStartStatus expected)
        {
            _tasks = 3;
            _peg.Setup(p => p.HasPegActiveTasksAsync(It.IsAny<PegContext>())).ReturnsAsync(returned);

            Assert.Equal(expected, await Store().StartPegForSavedRecordAsync(newRecord: false));
            Engine(returned ? Times.Once() : Times.Never());
        }

        [Fact]
        public async Task AnEditOfAnAmendmentForm_DoesNotStart()
        {
            _peg.Setup(p => p.HasPegActiveTasksAsync(It.IsAny<PegContext>())).ReturnsAsync(true);

            Assert.Equal(PegStartStatus.NotApplicable, await Store(amendment: true).StartPegForSavedRecordAsync(newRecord: false));
            Engine(Times.Never());
        }

        [Fact]
        public async Task ProcessHold_1_HoldsANewRecord()
        {
            Assert.Equal(PegStartStatus.OnHold, await Store(hold: "1").StartPegForSavedRecordAsync(newRecord: true));
            Engine(Times.Never());
        }

        [Theory]
        [InlineData(0, PegStartStatus.Started)]
        [InlineData(2, PegStartStatus.AlreadyStarted)]
        public async Task ProcessHold_2_ReleasesAnEditOnlyWhenNoProcessExists(int existing, PegStartStatus expected)
        {
            _tasks = existing;

            Assert.Equal(expected, await Store(hold: "2").StartPegForSavedRecordAsync(newRecord: false));
        }

        [Fact]
        public async Task AFormWithoutPeg_DoesNotStart()
        {
            Assert.Equal(PegStartStatus.NotApplicable, await Store(pegAttached: false).StartPegForSavedRecordAsync(newRecord: true));
            Engine(Times.Never());
        }
    }

    /// <summary>The transaction and answers of AxPegInitiate.</summary>
    public class AxPegInitiateTests
    {
        public interface IStartForm : IPegFormSession, IPegStartSession
        {
        }

        private readonly List<string> _log = new();
        private readonly Mock<IAxPegRepository> _db = new();
        private readonly Mock<IStartForm> _form = new();
        private readonly PegContext _peg = new();
        private readonly AsbPegRestEngine _engine;

        public AxPegInitiateTests()
        {
            _db.Setup(d => d.OpenConnectionAsync(It.IsAny<string>())).ReturnsAsync(true);
            _db.Setup(d => d.BeginTransactionAsync()).Callback(() => _log.Add("begin")).Returns(Task.CompletedTask);
            _db.Setup(d => d.CommitTransactionAsync()).Callback(() => _log.Add("commit")).Returns(Task.CompletedTask);
            _db.Setup(d => d.RollbackTransactionAsync()).Callback(() => _log.Add("rollback")).Returns(Task.CompletedTask);

            _form.SetupGet(f => f.PegContext).Returns(_peg);
            _form.Setup(f => f.StartPegAsync(It.IsAny<IAxPegEngine>(), "app", 101, It.IsAny<bool>()))
                .Callback(() => _log.Add("start")).ReturnsAsync(PegStartStatus.Started);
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

        private Task<JsonObject?> Run(string action = "create", string recordId = "101") =>
            _engine.AxPegInitiateAsync(new JsonObject
            {
                ["axpeginitiate"] = new JsonObject
                {
                    ["axpapp"] = "app", ["username"] = "alice", ["password"] = "test",
                    ["transid"] = "lvreq", ["recordid"] = recordId, ["action"] = action,
                },
            });

        [Theory]
        [InlineData("create", true)]
        [InlineData("edit", false)]
        public async Task AStart_IsCommittedThenPublished(string action, bool newRecord)
        {
            JsonObject? result = await Run(action);

            Assert.True("started" == (string?)result?["pegstatus"], result?.ToJsonString());
            Assert.Equal(new[] { "begin", "start", "commit", "publish" }, _log);
            _form.Verify(f => f.StartPegAsync(It.IsAny<IAxPegEngine>(), "app", 101, newRecord), Times.Once);
        }

        [Fact]
        public async Task AnErrorTheEngineSwallowed_IsRolledBackAndAnswered()
        {
            _peg.NoteStartError(new InvalidOperationException("insert failed"));

            await AssertFailed("insert failed");
        }

        [Fact]
        public async Task AnAbortedTransaction_IsRolledBackAndAnswered()
        {
            _db.Setup(d => d.EnsureTransactionUsableAsync()).ThrowsAsync(new InvalidOperationException("aborted"));

            await AssertFailed("aborted");
        }

        private async Task AssertFailed(string message)
        {
            JsonObject? result = await Run();

            Assert.Equal("failed", (string?)result!["pegstatus"]);
            Assert.Contains(message, (string?)result["error"]!["msg"]);
            Assert.Equal(new[] { "begin", "start", "rollback" }, _log);
        }

        [Theory]
        [InlineData("delete", "101")]
        [InlineData("create", "")]
        [InlineData("create", "0")]
        [InlineData("create", "101 or 1=1")]
        public async Task ABadRequest_IsRefusedBeforeTheDatabase(string action, string recordId)
        {
            JsonObject? result = await Run(action, recordId);

            Assert.Equal("failed", (string?)result!["status"]);
            Assert.Empty(_log);
        }
    }

    /// <summary>The engine keeps the first error it swallows, for the host that owns the transaction.</summary>
    public class PegStartErrorTests
    {
        [Fact]
        public async Task CheckAxProcessDef_NotesAFailedTaskWrite()
        {
            var db = new Mock<IAxPegRepository>();
            db.Setup(d => d.GetDbTypeAsync()).ReturnsAsync("postgre");
            db.Setup(d => d.ExecuteQueryAsync(It.IsAny<string>())).ReturnsAsync((string sql) =>
            {
                var table = new DataTable();
                if (sql.Contains("axprocessdefv2", StringComparison.OrdinalIgnoreCase) && !sql.Contains("ppm"))
                {
                    table.Columns.Add("ProcessName");
                    table.Rows.Add("Leave");
                }
                else if (sql.Contains("ppm"))
                {
                    throw new InvalidOperationException("definition query failed");
                }

                return table;
            });
            var engine = new AxPegEngine(db.Object, Mock.Of<IAxRuntime>(), Mock.Of<IPegTaskActions>(),
                Mock.Of<IPegNotificationPublisher>(), Mock.Of<IPegAmendmentStore>());
            var ctx = new PegContext { TransType = "lvreq", LastSavedRecordId = 101 };

            await engine.CheckAxProcessDefAsync(ctx);

            Assert.Equal("definition query failed", ctx.StartError?.Message);
        }
    }
}
