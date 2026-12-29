using System.Data;
using System.Text.Json.Nodes;
using ARMCommon.Interface;
using ARMCommon.Model;
using AxExtend.Interface;
using AxPeg.Lib.Interfaces;
using AxPeg.Repositories;
using AxPeg.Repositories.Interfaces;
using AxPeg.Services.FormRuntime;
using AxPeg.Services.Peg;
using AxPeg.Services.Peg.Actions;
using AxPeg.Services.PegRest;
using Moq;
using Xunit;

namespace AxPeg.Tests
{
    /// <summary>AxPegRepository.InTransaction and the usable-transaction probe.</summary>
    public class RepositoryTransactionTests
    {
        private readonly Mock<IDbHelper> _db = new();
        private readonly Mock<IAxExtend> _axExtend = new();
        private readonly AxPegRepository _repository;
        private string _error = string.Empty;

        public RepositoryTransactionTests()
        {
            _db.Setup(d => d.ExecuteNonQueryAsync(It.IsAny<string>(), It.IsAny<string[]>(), It.IsAny<DbType[]>(), It.IsAny<object[]>()))
                .ReturnsAsync(() => new NonQueryResult { error = _error });
            _db.Setup(d => d.ExecuteSQLAsync(It.IsAny<string>(), It.IsAny<string[]>(), It.IsAny<DbType[]>(), It.IsAny<object[]>()))
                .ReturnsAsync(() => new SQLResult { error = _error });
            _db.Setup(d => d.GetDBType()).Returns("POSTGRE");
            _axExtend.Setup(a => a.GetDB()).ReturnsAsync(_db.Object);
            _repository = new AxPegRepository(_axExtend.Object, Mock.Of<IARMLogTraceService>());
        }

        [Fact]
        public async Task InTransaction_FollowsBeginCommitAndRollback()
        {
            Assert.False(_repository.InTransaction);
            await _repository.BeginTransactionAsync();
            Assert.True(_repository.InTransaction);
            await _repository.CommitTransactionAsync();
            Assert.False(_repository.InTransaction);
            await _repository.BeginTransactionAsync();
            await _repository.RollbackTransactionAsync();
            Assert.False(_repository.InTransaction);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task InTransaction_IsClearedByAFailedCommitOrRollback(bool commit)
        {
            await _repository.BeginTransactionAsync();
            _error = "connection lost";

            await Assert.ThrowsAnyAsync<Exception>(() => commit
                ? _repository.CommitTransactionAsync()
                : _repository.RollbackTransactionAsync());

            Assert.False(_repository.InTransaction);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task InTransaction_IsClearedByOpenAndClose(bool open)
        {
            await _repository.BeginTransactionAsync();

            if (open)
            {
                await _repository.OpenConnectionAsync("app");
            }
            else
            {
                await _repository.CloseConnectionAsync();
            }

            Assert.False(_repository.InTransaction);
        }

        [Fact]
        public async Task EnsureTransactionUsable_RaisesOnAnAbortedPostgresTransaction()
        {
            await _repository.EnsureTransactionUsableAsync();
            _error = "25P02: current transaction is aborted";

            await Assert.ThrowsAnyAsync<Exception>(() => _repository.EnsureTransactionUsableAsync());
        }
    }

    /// <summary>The transaction of a form save (ArmFormSession.SaveInTransactionAsync).</summary>
    public class SaveTransactionTests
    {
        private readonly List<string> _log = new();
        private readonly Mock<IAxPegRepository> _db = new();

        public SaveTransactionTests()
        {
            _db.Setup(d => d.BeginTransactionAsync()).Callback(() => _log.Add("begin")).Returns(Task.CompletedTask);
            _db.Setup(d => d.CommitTransactionAsync()).Callback(() => _log.Add("commit")).Returns(Task.CompletedTask);
            _db.Setup(d => d.RollbackTransactionAsync()).Callback(() => _log.Add("rollback")).Returns(Task.CompletedTask);
            _db.Setup(d => d.EnsureTransactionUsableAsync()).Callback(() => _log.Add("check")).Returns(Task.CompletedTask);
        }

        private Task<string> Save(bool joinOpen, Exception? failure = null) =>
            ArmFormSession.SaveInTransactionAsync(_db.Object, "lvreq", () =>
            {
                _log.Add("save");
                return failure == null ? Task.FromResult("saved") : Task.FromException<string>(failure);
            }, joinOpen);

        [Fact]
        public async Task WithoutATransaction_TheSaveGetsItsOwn()
        {
            Assert.Equal("saved", await Save(joinOpen: true));
            Assert.Equal(new[] { "begin", "save", "check", "commit" }, _log);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task AnOpenTransaction_IsJoined(bool fails)
        {
            _db.SetupGet(d => d.InTransaction).Returns(true);
            var failure = fails ? new InvalidOperationException("boom") : null;

            Exception? raised = await Record.ExceptionAsync(() => Save(joinOpen: true, failure));

            Assert.Same(failure, raised);
            Assert.Equal(new[] { "save" }, _log);
        }

        [Fact]
        public async Task AFailedSave_IsRolledBackAndKeepsItsError()
        {
            _db.Setup(d => d.RollbackTransactionAsync()).Callback(() => _log.Add("rollback"))
                .ThrowsAsync(new TimeoutException());
            var failure = new InvalidOperationException("boom");

            Exception? raised = await Record.ExceptionAsync(() => Save(joinOpen: true, failure));

            Assert.Same(failure, raised);
            Assert.Equal(new[] { "begin", "save", "rollback" }, _log);
        }

        [Fact]
        public async Task TheRestSave_AlwaysStartsAndCommits()
        {
            _db.SetupGet(d => d.InTransaction).Returns(true);

            await Save(joinOpen: false);

            Assert.Equal(new[] { "begin", "save", "commit" }, _log);
        }
    }

    /// <summary>The REST transaction of AxSend and AxWithdraw.</summary>
    public class SendWithdrawTransactionTests
    {
        private readonly List<string> _log = new();
        private readonly Mock<IAxPegRepository> _db = new();
        private readonly AsbPegRestEngine _engine;
        private Func<string, bool> _failOn = _ => false;

        public SendWithdrawTransactionTests()
        {
            _db.Setup(d => d.OpenConnectionAsync(It.IsAny<string>())).ReturnsAsync(true);
            _db.Setup(d => d.GetDbTypeAsync()).ReturnsAsync("postgre");
            _db.Setup(d => d.BeginTransactionAsync()).Callback(() => _log.Add("begin")).Returns(Task.CompletedTask);
            _db.Setup(d => d.CommitTransactionAsync()).Callback(() => _log.Add("commit")).Returns(Task.CompletedTask);
            _db.Setup(d => d.RollbackTransactionAsync()).Callback(() => _log.Add("rollback")).Returns(Task.CompletedTask);
            _db.Setup(d => d.ExecuteQueryAsync(It.IsAny<string>()))
                .ReturnsAsync((string sql) => Respond(sql));
            _db.Setup(d => d.ExecuteNonQueryAsync(It.IsAny<string>()))
                .ReturnsAsync((string sql) => _failOn(sql) ? throw new InvalidOperationException("write failed") : 1);

            var runtime = new Mock<IAxRuntime>();
            runtime.Setup(r => r.GenerateIdAsync()).ReturnsAsync("1001");
            runtime.Setup(r => r.GetDateTimeStampString()).Returns("20261223143005123");

            var session = new Mock<IPegFormSession>();
            session.SetupGet(s => s.TransId).Returns("lvreq");
            session.Setup(s => s.ValidateAndSaveAsync(It.IsAny<bool>(), It.IsAny<bool>()))
                .Callback(() => _log.Add("save")).ReturnsAsync("{}");
            var forms = new Mock<IPegFormRuntime>();
            forms.Setup(f => f.LoadStructAsync(It.IsAny<PegActionsContext>(), "lvreq"))
                .ReturnsAsync(new PegStructInfo("lvreq", "lvreq", new[] { new PegFormField("days", 1, false) }));
            forms.Setup(f => f.CreateSessionAsync(It.IsAny<PegActionsContext>(), "lvreq")).ReturnsAsync(session.Object);

            var messaging = new Mock<IPegActionsMessaging>();
            messaging.Setup(m => m.PublishMessageAsync(It.IsAny<PegActionsContext>(), It.IsAny<PegNotification>()))
                .Callback(() => _log.Add("publish")).Returns(Task.CompletedTask);

            var login = new Mock<IAsbSession>();
            login.Setup(s => s.ValidateSessionForMobAsync(It.IsAny<PegRestContext>(), true)).ReturnsAsync(string.Empty);

            var amend = new PendingPegAmendRuntime();
            var actions = new AxPegActionsEngine(_db.Object, runtime.Object, forms.Object, messaging.Object, amend);
            _engine = new AsbPegRestEngine(_db.Object, runtime.Object, actions, login.Object,
                null!, null!, forms.Object, amend, Mock.Of<AxPeg.Services.Interfaces.IAxPegEngine>());
        }

        private static DataTable Respond(string sql)
        {
            var table = new DataTable();
            if (!sql.Contains("from AxActiveTasks where  TaskId", StringComparison.OrdinalIgnoreCase)
                && !sql.StartsWith("SELECT a.* FROM AxActiveTasks", StringComparison.Ordinal))
            {
                return table;
            }

            string columns = "TaskId,Transid,ProcessName,TaskName,TaskType,TaskDescription,IndexNo,SubIndexNo,ProcessOwner,"
                + "POwnerFilter,processownerflg,allowsend,allowsendflg,sendtoactor,MapFieldValue,approvalcomments,rejectcomments,"
                + "returncomments,escalation,reminder,usebusinessdatelogic,useridentificationfilter,useridentificationfilter_of,"
                + "mapfield_group,KeyField,ExecOnApprove,KeyValue,RecordId,DisplayIcon,DisplayTitle,DisplaySubTitle,DisplayButtons,"
                + "DisplayContent,displaymcontent,returnable,initiator_approval,isoptional,autoapprove,approvereasons,defapptext,"
                + "returnreasons,defrettext,rejectreasons,defregtext,fromuser,priorindex,priortaskname,priorusername,initiator,"
                + "initonbehalf,ToUser";
            foreach (string column in columns.Split(','))
            {
                table.Columns.Add(column);
            }

            DataRow row = table.NewRow();
            row["TaskId"] = "5";
            row["Transid"] = "lvreq";
            row["ProcessName"] = "leave";
            row["TaskName"] = "approve";
            row["TaskType"] = "approve";
            row["KeyValue"] = "D1";
            row["IndexNo"] = "1";
            table.Rows.Add(row);
            return table;
        }

        private Task<JsonObject?> Run(string service)
        {
            var section = new JsonObject
            {
                ["axpapp"] = "app",
                ["username"] = "amit",
                ["password"] = "test",
                ["transid"] = "lvreq",
                ["taskid"] = "5",
                ["sendtouser"] = "ravi",
                ["keyfield"] = "docno",
                ["keyvalue"] = "D1",
                ["status"] = "withdrawn",
                ["userdata"] = new JsonObject { ["lvreq.days"] = "3" },
            };
            var request = new JsonObject { [service] = section };
            return service == "axsend" ? _engine.AxSendAsync(request) : _engine.AxWithdrawAsync(request);
        }

        [Fact]
        public async Task Send_CommitsOnceAndPublishesAfterTheCommit()
        {
            JsonObject? result = await Run("axsend");

            Assert.True("success" == (string?)result?["status"], result?.ToJsonString());
            Assert.Equal(new[] { "begin", "save", "commit", "publish" }, _log);
        }

        [Fact]
        public async Task Withdraw_CommitsOnce()
        {
            JsonObject? result = await Run("axwithdraw");

            Assert.True("success" == (string?)result?["status"], result?.ToJsonString());
            Assert.Equal(new[] { "begin", "commit" }, _log);
        }

        [Theory]
        [InlineData("axsend", "AxActiveTasks")]
        [InlineData("axwithdraw", "AxActiveTaskStatus")]
        public async Task AFailedTaskWrite_RollsBackAndAnswersAnError(string service, string table)
        {
            _failOn = sql => sql.Contains(table + " (", StringComparison.OrdinalIgnoreCase)
                || sql.Contains(table + "(", StringComparison.OrdinalIgnoreCase);

            JsonObject? result = await Run(service);

            Assert.Contains("write failed", (string?)result!["error"]!["msg"]);
            Assert.DoesNotContain("commit", _log);
            Assert.DoesNotContain("publish", _log);
            Assert.Equal("rollback", _log[^1]);
        }

        [Theory]
        [InlineData("axsend")]
        [InlineData("axwithdraw")]
        public async Task AnAbortedTransaction_IsNotAnsweredAsSuccess(string service)
        {
            _db.Setup(d => d.EnsureTransactionUsableAsync()).ThrowsAsync(new InvalidOperationException("aborted"));

            JsonObject? result = await Run(service);

            Assert.Contains("aborted", (string?)result!["error"]!["msg"]);
            Assert.DoesNotContain("commit", _log);
            Assert.DoesNotContain("publish", _log);
            Assert.Equal("rollback", _log[^1]);
        }
    }
}
