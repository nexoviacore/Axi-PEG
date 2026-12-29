using System.Data;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using ARMCommon.Interface;
using AxPeg.Lib.Interfaces;
using AxPeg.Repositories.Interfaces;
using AxPeg.Services.Peg;
using AxPeg.Services.Peg.Actions;
using AxPeg.Services.PegRest;
using Microsoft.Extensions.Configuration;
using Moq;
using Xunit;

namespace AxPeg.Tests
{
    /// <summary>Template mails against the transactions of the REST actions.</summary>
    public class MailTransactionTests
    {
        private readonly List<string> _log = new();
        private readonly Mock<IAxPegRepository> _db = new();
        private readonly AxPegActionsEngine _actions;
        private readonly AsbPegRestEngine _engine;
        private Func<string, bool> _failOn = _ => false;
        private bool _open;
        private bool _commitFails;
        private string[] _bulkTasks = { "T1" };
        private bool _sameUserTask;

        public MailTransactionTests()
        {
            _db.Setup(d => d.OpenConnectionAsync(It.IsAny<string>())).ReturnsAsync(true);
            _db.Setup(d => d.GetDbTypeAsync()).ReturnsAsync("postgre");
            _db.SetupGet(d => d.InTransaction).Returns(() => _open);
            _db.Setup(d => d.BeginTransactionAsync()).Callback(() => { _open = true; _log.Add("begin"); }).Returns(Task.CompletedTask);
            _db.Setup(d => d.CommitTransactionAsync()).Returns(() =>
            {
                _open = false;
                _log.Add("commit");
                return _commitFails ? Task.FromException(new InvalidOperationException("commit failed")) : Task.CompletedTask;
            });
            _db.Setup(d => d.RollbackTransactionAsync()).Callback(() => { _open = false; _log.Add("rollback"); }).Returns(Task.CompletedTask);
            _db.Setup(d => d.ExecuteQueryAsync(It.IsAny<string>())).ReturnsAsync((string sql) => Respond(sql));
            _db.Setup(d => d.ExecuteNonQueryAsync(It.IsAny<string>()))
                .ReturnsAsync((string sql) => _failOn(sql) ? throw new InvalidOperationException("write failed") : 1);

            var runtime = new Mock<IAxRuntime>();
            runtime.Setup(r => r.GenerateIdAsync()).ReturnsAsync("1001");
            runtime.Setup(r => r.GetDateTimeStampString()).Returns("20261226143005123");

            var session = new Mock<IPegFormSession>();
            session.SetupGet(s => s.TransId).Returns("lvreq");
            session.Setup(s => s.ValidateAndSaveAsync(It.IsAny<bool>(), It.IsAny<bool>())).ReturnsAsync("{}");
            var forms = new Mock<IPegFormRuntime>();
            forms.Setup(f => f.LoadStructAsync(It.IsAny<PegActionsContext>(), "lvreq"))
                .ReturnsAsync(new PegStructInfo("lvreq", "lvreq", new[] { new PegFormField("days", 1, false) }));
            forms.Setup(f => f.CreateSessionAsync(It.IsAny<PegActionsContext>(), "lvreq")).ReturnsAsync(session.Object);

            var messaging = new Mock<IPegActionsMessaging>();
            messaging.SetupGet(m => m.MailEnabled).Returns(true);
            messaging.Setup(m => m.NotificationTemplateAsync(It.IsAny<PegNotification>())).ReturnsAsync("tpl");
            messaging.Setup(m => m.PublishMessageAsync(It.IsAny<PegActionsContext>(), It.IsAny<PegNotification>()))
                .Callback(() => _log.Add("publish")).Returns(Task.CompletedTask);
            messaging.Setup(m => m.SendMailAsync(It.IsAny<PegActionsContext>(), It.IsAny<XElement>()))
                .Callback(() => _log.Add(_open ? "mail inside transaction" : "mail")).ReturnsAsync("Success");

            var login = new Mock<IAsbSession>();
            login.Setup(s => s.ValidateSessionForMobAsync(It.IsAny<PegRestContext>(), true)).ReturnsAsync(string.Empty);

            var amend = new PendingPegAmendRuntime();
            _actions = new AxPegActionsEngine(_db.Object, runtime.Object, forms.Object, messaging.Object, amend);
            _engine = new AsbPegRestEngine(_db.Object, runtime.Object, _actions, login.Object, null!, null!, forms.Object, amend);
        }

        private static DataTable Table(string columns, params string[][] rows)
        {
            var table = new DataTable();
            foreach (string column in columns.Split(','))
            {
                table.Columns.Add(column);
            }

            foreach (string[] values in rows)
            {
                DataRow row = table.NewRow();
                for (int i = 0; i < values.Length; i++)
                {
                    row[i] = values[i];
                }

                table.Rows.Add(row);
            }

            return table;
        }

        private const string TaskColumns = "TaskId,Transid,ProcessName,TaskName,TaskType,KeyValue,IndexNo,KeyField,"
            + "TaskDescription,SubIndexNo,ProcessOwner,POwnerFilter,processownerflg,allowsend,allowsendflg,sendtoactor,MapFieldValue,"
            + "approvalcomments,rejectcomments,returncomments,escalation,reminder,usebusinessdatelogic,useridentificationfilter,"
            + "useridentificationfilter_of,mapfield_group,ExecOnApprove,RecordId,DisplayIcon,DisplayTitle,DisplaySubTitle,DisplayButtons,"
            + "DisplayContent,displaymcontent,returnable,initiator_approval,isoptional,autoapprove,approvereasons,defapptext,"
            + "returnreasons,defrettext,rejectreasons,defregtext,fromuser,priorindex,priortaskname,priorusername,initiator,initonbehalf,ToUser";

        private static string[] TaskRow(string taskId) =>
            new[] { taskId, "lvreq", "leave", "approve", "approve", "D-" + taskId, "1", "docno" };

        private DataTable Respond(string sql)
        {
            if (sql.Contains("from AxNotificationDef"))
            {
                return Table("name,enableemail,notifyto,emailaddr,emailsubject,emailtext",
                    new[] { "tpl", "Yes", "Others", "to@example.com", "s", "b" });
            }

            if (sql.StartsWith("Select eventdatetime from AxActiveTasks"))
            {
                return Table("eventdatetime", new[] { "20261226100000000" });
            }

            if (sql.StartsWith("Select * from AxActiveTasks where  TaskId in"))
            {
                return Table(TaskColumns, _bulkTasks.Select(TaskRow).ToArray());
            }

            if (sql.StartsWith("SELECT a.* FROM AxActiveTasks"))
            {
                // The open task of the same user, found once.
                bool found = _sameUserTask;
                _sameUserTask = false;
                return found ? Table(TaskColumns, TaskRow("9")) : new DataTable();
            }

            if (sql.StartsWith("Select * from AxActiveTasks where  TaskId"))
            {
                return Table(TaskColumns, TaskRow("5"));
            }

            return new DataTable();
        }

        private Task<JsonObject?> Run(string service, bool bulk = false)
        {
            var section = new JsonObject
            {
                ["axpapp"] = "app", ["username"] = "amit", ["password"] = "test", ["transid"] = "lvreq",
                ["taskid"] = bulk ? string.Join(",", _bulkTasks) : "5", ["taskname"] = "approve", ["processname"] = "leave",
                ["sendtouser"] = "ravi", ["keyfield"] = "docno", ["keyvalue"] = "D1", ["status"] = "approved",
                ["userdata"] = new JsonObject { ["lvreq.days"] = "3" },
            };
            if (bulk)
            {
                section["bulkapprove"] = "true";
                section.Remove("userdata");
            }

            var request = new JsonObject { [service] = section };
            return service switch
            {
                "axsend" => _engine.AxSendAsync(request),
                "axreject" => _engine.AxRejectAsync(request),
                _ => _engine.AxApproveAsync(request),
            };
        }

        private static void Succeeded(JsonObject? result) =>
            Assert.True("success" == (string?)result?["status"], result?.ToJsonString());

        [Fact]
        public async Task Send_MailsAfterTheCommit()
        {
            Succeeded(await Run("axsend"));

            Assert.Equal(new[] { "begin", "commit", "publish", "mail" }, _log);
        }

        [Theory]
        [InlineData("axapprove")]
        [InlineData("axreject")]
        public async Task TaskAction_MailsAfterTheCommit(string service)
        {
            Succeeded(await Run(service));

            Assert.Equal(new[] { "begin", "commit", "publish", "mail" }, _log);
        }

        [Fact]
        public async Task AutoForward_HoldsItsMailUntilTheCommit()
        {
            _sameUserTask = true;

            Succeeded(await Run("axapprove"));

            int commit = _log.IndexOf("commit");
            Assert.Contains("publish", _log.Take(commit)); // the inner AxApprove publishes inside the transaction
            Assert.DoesNotContain("mail inside transaction", _log);
            Assert.True(_log.IndexOf("mail") > commit, string.Join(",", _log));
        }

        [Fact]
        public async Task BulkApprove_SendsTheHeldMailsOnceEachAfterTheCommit()
        {
            _bulkTasks = new[] { "T1", "T2" };

            Succeeded(await Run("axapprove", bulk: true));

            Assert.Equal(new[] { "begin", "publish", "publish", "publish", "commit", "mail", "mail" }, _log);
        }

        [Fact]
        public async Task RolledBackAction_DropsTheHeldMail()
        {
            _bulkTasks = new[] { "T1", "T2" };
            _failOn = sql => sql.Contains("D-T2");

            JsonObject? result = await Run("axapprove", bulk: true);

            Assert.Contains("write failed", result!.ToJsonString());
            Assert.Equal(new[] { "begin", "publish", "rollback" }, _log);
        }

        [Theory]
        [InlineData("axapprove", false)]
        [InlineData("axreject", false)]
        [InlineData("axapprove", true)]
        public async Task FailedCommit_SendsNoMail_AndTheResponseIsUnchanged(string service, bool bulk)
        {
            _commitFails = true;

            Succeeded(await Run(service, bulk));

            Assert.Contains("commit", _log);
            Assert.DoesNotContain(_log, entry => entry.StartsWith("mail"));
        }

        [Fact]
        public async Task FailedCommit_OfSend_SendsNoMail()
        {
            _commitFails = true;

            JsonObject? result = await Run("axsend");

            Assert.Contains("commit failed", result!.ToJsonString());
            Assert.DoesNotContain(_log, entry => entry.StartsWith("mail"));
        }

        /// <summary>TAxPEG reaches the actions through PegTaskActions, inside a transaction (CanInitiate: auto approval).</summary>
        [Fact]
        public async Task MailHeldUnderPegTaskActions_IsSentAfterTheCommit()
        {
            _sameUserTask = true;
            var taskActions = new PegTaskActions(_actions);
            var ctx = new PegContext { AppName = "app", UserName = "amit", TransType = "lvreq" };
            await _db.Object.BeginTransactionAsync();

            await taskActions.DoAutoForwardForSameUserAsync(ctx, "5");
            Assert.Equal(new[] { "begin", "publish" }, _log);
            await _db.Object.CommitTransactionAsync();
            await taskActions.SendHeldMailsAsync(ctx);
            await taskActions.SendHeldMailsAsync(ctx);

            Assert.Equal(new[] { "begin", "publish", "commit", "mail" }, _log);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task CanInitiate_SendsHeldMailsOnlyAfterASuccessfulCommit(bool commitFails)
        {
            _commitFails = commitFails;
            var taskActions = new Mock<IPegTaskActions>();
            taskActions.Setup(a => a.SendHeldMailsAsync(It.IsAny<PegContext>()))
                .Callback(() => _log.Add("send held")).Returns(Task.CompletedTask);
            var engine = new AxPegEngine(_db.Object, Mock.Of<IAxRuntime>(), taskActions.Object,
                Mock.Of<IPegNotificationPublisher>(), Mock.Of<IPegAmendmentStore>());

            bool result = await engine.CanInitiateAsync("app", "leave", "approve", "2", "D1");

            Assert.Equal(!commitFails, result);
            Assert.Equal(commitFails ? new[] { "begin", "commit" } : new[] { "begin", "commit", "send held" }, _log);
        }
    }

    /// <summary>The delivery adapter's mail members.</summary>
    public class PublishToRmqMailTests
    {
        private readonly Mock<IAxPegRepository> _db = new();

        private PublishToRMQ Create(string queue)
        {
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                [PegMailQueue.QueueSetting] = queue,
            }).Build();
            var client = new ArmQueueClient(Mock.Of<IHttpClientFactory>());
            var mailer = new PegMailQueue(client, Mock.Of<IAppSettingsService>(),
                Mock.Of<IRedisCacheService>(), configuration);
            return new PublishToRMQ(client, Mock.Of<IAppSettingsService>(), _db.Object, mailer);
        }

        [Theory]
        [InlineData("", false)]
        [InlineData("axpeg_email", true)]
        public void MailEnabled_FollowsTheQueueSetting(string queue, bool expected) => Assert.Equal(expected, Create(queue).MailEnabled);

        [Theory]
        [InlineData(true, "AxReject", "TaskNotification")]
        [InlineData(false, "AxApprove", "PostNotify")]
        [InlineData(false, "AxReject", "PostNotify_reject")]
        [InlineData(false, "AxReturn", "PostNotify_return")]
        public async Task NotificationTemplate_ReadsTheColumnOfTheAction(bool taskNotification, string service, string column)
        {
            string sql = string.Empty;
            var table = new DataTable();
            table.Columns.Add(column);
            table.Rows.Add(" tpl ");
            _db.Setup(d => d.ExecuteQueryAsync(It.IsAny<string>())).Callback((string s) => sql = s).ReturnsAsync(table);

            string template = await Create("").NotificationTemplateAsync(
                new PegNotification("T1", "lvreq", "Leave", "Approve1", "docno", "D1", false, false, true, false, taskNotification, true, "5", service));

            Assert.Equal("tpl", template);
            Assert.StartsWith($"select {column} from axprocessdefv2 ", sql);
        }
    }
}
