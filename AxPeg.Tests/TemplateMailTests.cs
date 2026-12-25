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
    /// <summary>The e-mail of a notification template (AxPegActionsEngine.TemplateMail).</summary>
    public class TemplateMailTests
    {
        private readonly Mock<IAxPegRepository> _db = new();
        private readonly Mock<IPegActionsMessaging> _messaging = new();
        private readonly Mock<IPegFormRuntime> _forms = new();
        private readonly Mock<IPegFormSession> _form = new();
        private readonly List<string> _sql = new();
        private readonly List<string> _log = new();
        private readonly List<XElement> _mails = new();
        private readonly Dictionary<string, string> _template = new()
        {
            ["name"] = "tpl",
            ["enableemail"] = "Yes",
            ["notifyto"] = "Initiator",
            ["emailsubject"] = "Leave :docno",
            ["emailtext"] = "Days: :days",
        };
        private readonly Dictionary<string, string> _emails = new()
        {
            ["amit"] = "amit@example.com",
            ["sara"] = "sara@example.com",
            ["boss"] = "boss@example.com",
            ["nomail"] = "",
        };

        private readonly AxPegActionsEngine _engine;
        private readonly PegActionsContext _ctx;

        public TemplateMailTests()
        {
            _db.Setup(d => d.GetDbTypeAsync()).ReturnsAsync("postgre");
            _db.Setup(d => d.ExecuteQueryAsync(It.IsAny<string>())).ReturnsAsync((string sql) => Respond(sql));
            _db.Setup(d => d.ExecuteNonQueryAsync(It.IsAny<string>())).ReturnsAsync(1);

            _messaging.SetupGet(m => m.MailEnabled).Returns(true);
            _messaging.Setup(m => m.NotificationTemplateAsync(It.IsAny<PegNotification>())).ReturnsAsync("Tpl");
            _messaging.Setup(m => m.PublishMessageAsync(It.IsAny<PegActionsContext>(), It.IsAny<PegNotification>()))
                .Callback((PegActionsContext _, PegNotification n) => _log.Add("publish " + n.TaskId)).Returns(Task.CompletedTask);
            _messaging.Setup(m => m.SendMailAsync(It.IsAny<PegActionsContext>(), It.IsAny<XElement>()))
                .Callback((PegActionsContext _, XElement mail) =>
                {
                    _mails.Add(mail);
                    _log.Add("mail");
                })
                .ReturnsAsync("Success");

            _form.Setup(f => f.GetFieldValue("docno", 1)).Returns("D1");
            _form.Setup(f => f.GetFieldValue("days", 1)).Returns("3");
            _form.Setup(f => f.GetFieldValue("approver", 1)).Returns("sara");
            _form.Setup(f => f.GetFieldValue("extmail", 1)).Returns("ext@example.com");

            _engine = new AxPegActionsEngine(_db.Object, Mock.Of<IAxRuntime>(r => r.GetDateTimeStampString() == "20261226120000000" && r.GenerateIdAsync() == Task.FromResult("1001")), _forms.Object, _messaging.Object, new PendingPegAmendRuntime());
            _ctx = new PegActionsContext { Form = _form.Object, AxRecordId = "5", AppName = "app" };
        }

        private static DataTable Table(IDictionary<string, string> row)
        {
            var table = new DataTable();
            foreach (string column in row.Keys)
            {
                table.Columns.Add(column);
            }

            table.Rows.Add(row.Values.Cast<object>().ToArray());
            return table;
        }

        private DataTable Respond(string sql)
        {
            _sql.Add(sql);
            if (sql.Contains("from AxNotificationDef"))
            {
                return _template.Count == 0 ? new DataTable() : Table(_template);
            }

            if (sql.Contains("select initiator, fromuser from AxActiveTasks"))
            {
                return Table(new Dictionary<string, string> { ["initiator"] = "amit", ["fromuser"] = "sara" });
            }

            if (sql.Contains("select reportingto"))
            {
                return Table(new Dictionary<string, string> { ["reportingto"] = "boss" });
            }

            if (sql.StartsWith("select email from axusers"))
            {
                string user = sql.Split('\'')[1];
                return _emails.TryGetValue(user, out string? email)
                    ? Table(new Dictionary<string, string> { ["email"] = email })
                    : new DataTable();
            }

            return new DataTable();
        }

        private static PegNotification Notification(string taskId = "T1") =>
            new(taskId, "lvreq", "Leave", "Approve1", "docno", "D1", false, false, true, false, false, true, "5", "AxApprove");

        private Task Send() => _engine.SendTemplateMailAsync(_ctx, Notification());

        private string Part(string name) => Assert.Single(_mails).Element(name)!.Value;

        [Theory]
        [InlineData("Initiator", "amit@example.com")]
        [InlineData("creator", "amit@example.com")]
        [InlineData("Sender", "sara@example.com")]
        [InlineData("Reporting manager", "boss@example.com")]
        [InlineData("From field", "sara@example.com,ext@example.com")]
        [InlineData("Others", "other@example.com,amit@example.com")]
        [InlineData("Initiator, Sender", "amit@example.com,sara@example.com")]
        [InlineData("Unknown kind", "")]
        public async Task RecipientKinds(string kinds, string expected)
        {
            _template["notifyto"] = kinds;
            _template["fromfieldname"] = "approver,extmail";
            _template["emailaddr"] = "other@example.com; amit";

            await Send();

            Assert.Equal(expected, Part("mailto"));
        }

        [Fact]
        public async Task CcAndBcc_UseTheirOwnColumns()
        {
            _template["notifyto_cc"] = "From field";
            _template["fromfieldname_cc"] = "approver";
            _template["notifyto_bcc"] = "Others";
            _template["emailaddr_bcc"] = "hidden@example.com";

            await Send();

            Assert.Equal("amit@example.com", Part("mailto"));
            Assert.Equal("sara@example.com", Part("cc"));
            Assert.Equal("hidden@example.com", Part("bcc"));
        }

        [Fact]
        public async Task UserWithoutEmail_IsSkipped()
        {
            _template["notifyto"] = "Others";
            _template["emailaddr"] = "nomail,ghost,sara";

            await Send();

            Assert.Equal("sara@example.com", Part("mailto"));
        }

        [Fact]
        public async Task FieldParameters_AreFilledInSubjectAndBody()
        {
            await Send();

            Assert.Equal("Leave D1", Part("subject"));
            Assert.Equal("Days: 3", Part("body"));
            Assert.Contains(_sql, s => s.Contains("lower(Name)='tpl'"));
        }

        [Theory]
        [InlineData("No")]
        [InlineData("")]
        [InlineData("F")]
        public async Task EmailNotEnabled_SendsNothing(string flag)
        {
            _template["enableemail"] = flag;

            await Send();

            Assert.Empty(_mails);
        }

        [Fact]
        public async Task EmailEnabledAsT_Sends()
        {
            _template["enableemail"] = "T";

            await Send();

            Assert.Single(_mails);
        }

        [Fact]
        public async Task MissingTemplate_SendsNothing()
        {
            _template.Clear();

            await Send();

            Assert.Empty(_mails);
        }

        [Fact]
        public async Task NoTemplateName_DoesNotReadTheDefinition()
        {
            _messaging.Setup(m => m.NotificationTemplateAsync(It.IsAny<PegNotification>())).ReturnsAsync(string.Empty);

            await Send();

            Assert.Empty(_sql);
            Assert.Empty(_mails);
        }

        [Fact]
        public async Task MissingColumns_AreTolerated()
        {
            // The default template has no emailattachment, cc, bcc, fromfieldname or emailaddr columns.
            await Send();

            Assert.Equal(string.Empty, Part("attach"));
            Assert.Equal(string.Empty, Part("cc"));
            Assert.Equal(string.Empty, Part("bcc"));
        }

        [Fact]
        public async Task MailDisabled_DoesNotLookUpTheTemplate()
        {
            _messaging.SetupGet(m => m.MailEnabled).Returns(false);

            await Send();

            _messaging.Verify(m => m.NotificationTemplateAsync(It.IsAny<PegNotification>()), Times.Never);
            Assert.Empty(_sql);
        }

        [Fact]
        public async Task SendFailure_DoesNotEscape()
        {
            _messaging.Setup(m => m.SendMailAsync(It.IsAny<PegActionsContext>(), It.IsAny<XElement>()))
                .ThrowsAsync(new InvalidOperationException("boom"));

            Assert.Null(await Record.ExceptionAsync(Send));
        }

        [Fact]
        public async Task SqlFailure_DoesNotEscape()
        {
            _db.Setup(d => d.ExecuteQueryAsync(It.IsAny<string>())).ThrowsAsync(new InvalidOperationException("boom"));

            Assert.Null(await Record.ExceptionAsync(Send));
            Assert.Empty(_mails);
        }

        private Task Publish(string taskId) =>
            _engine.PublishMessageToRMQAsync(_ctx, taskId, "lvreq", "Leave", "Approve1", "docno", "D1", false, false, true, false);

        [Fact]
        public async Task ImmediateNotification_IsMailedAfterThePublish()
        {
            await Publish("T1");

            Assert.Equal(new[] { "publish T1", "mail" }, _log);
        }

        [Fact]
        public async Task QueuedNotifications_SendOneMailEach_AfterTheirPublish()
        {
            _ctx.AddPublishRMQObjToList = true;
            await Publish("T1");
            await Publish("T2");
            Assert.Empty(_log);

            await _engine.PushMessagesToRMQAsync(_ctx);

            Assert.Equal(new[] { "publish T1", "mail", "publish T2", "mail" }, _log);
        }

        [Fact]
        public async Task HeldNotifications_SendNoMail()
        {
            _ctx.AddPublishRMQObjToList = true;
            _ctx.HoldQueuedNotifications = true;
            await Publish("T1");

            await _engine.PushMessagesToRMQAsync(_ctx);

            Assert.Empty(_log);
            Assert.Single(_ctx.PendingNotifications);
        }

        [Fact]
        public async Task InATransaction_TheMailIsHeld_UntilSendHeldMails()
        {
            _db.SetupGet(d => d.InTransaction).Returns(true);

            await Publish("T1");
            Assert.Equal(new[] { "publish T1" }, _log);
            Assert.Single(_ctx.MailOutbox.Held);

            await _engine.SendHeldMailsAsync(_ctx);
            await _engine.SendHeldMailsAsync(_ctx);

            Assert.Equal(new[] { "publish T1", "mail" }, _log);
            Assert.Equal("Days: 3", Part("body"));
        }

        [Fact]
        public async Task AChildContextsHeldMail_IsSentThroughTheParent()
        {
            _db.SetupGet(d => d.InTransaction).Returns(true);
            PegActionsContext child = AxPegActionsEngine.ChildContext(_ctx, "lvreq", null);
            child.Form = _form.Object;
            child.AxRecordId = "5";

            await _engine.PublishMessageToRMQAsync(child, "T1", "lvreq", "Leave", "Approve1", "docno", "D1", false, false, true, false);
            Assert.Empty(_mails);
            await _engine.SendHeldMailsAsync(_ctx);

            Assert.Single(_mails);
        }

        /// <summary>
        /// DoBulkAxApprove runs AxApprove once per task on one context. The earlier publishes are
        /// repeated (as in the Pascal), but each mail goes once and from its own record.
        /// </summary>
        [Fact]
        public async Task BulkApprove_MailsEachNotificationOnce_FromItsOwnRecord()
        {
            double loaded = 0;
            var session = new Mock<IPegFormSession>();
            session.SetupGet(s => s.TransId).Returns("lvreq");
            session.Setup(s => s.LoadDataAsync(It.IsAny<double>())).Callback((double id) => loaded = id).Returns(Task.CompletedTask);
            session.Setup(s => s.GetFieldValue("docno", 1)).Returns(() => "D" + loaded);
            session.Setup(s => s.GetFieldValue("days", 1)).Returns(() => loaded == 1 ? "3" : "7");
            _forms.Setup(f => f.LoadStructAsync(It.IsAny<PegActionsContext>(), "lvreq"))
                .ReturnsAsync(new PegStructInfo("lvreq", "lvreq", new[] { new PegFormField("days", 1, false) }));
            _forms.Setup(f => f.CreateSessionAsync(It.IsAny<PegActionsContext>(), "lvreq")).ReturnsAsync(session.Object);
            _db.Setup(d => d.ExecuteQueryAsync(It.IsAny<string>())).ReturnsAsync((string sql) =>
            {
                if (sql.StartsWith("select RecordId from AxActiveTaskStatus"))
                {
                    return Table(new Dictionary<string, string> { ["RecordId"] = sql.Contains("'D2'") || sql.Contains("'T2'") ? "2" : "1" });
                }

                if (sql.StartsWith("Select eventdatetime from AxActiveTasks"))
                {
                    return Table(new Dictionary<string, string> { ["eventdatetime"] = "20261226100000000" });
                }

                if (!sql.StartsWith("Select * from AxActiveTasks where  TaskId in"))
                {
                    return Respond(sql);
                }

                var table = new DataTable();
                foreach (string column in new[] { "TaskId", "ProcessName", "Transid", "TaskName", "KeyField", "Keyvalue" })
                {
                    table.Columns.Add(column);
                }

                table.Rows.Add("T1", "Leave", "lvreq", "Approve1", "docno", "D1");
                table.Rows.Add("T2", "Leave", "lvreq", "Approve1", "docno", "D2");
                return table;
            });
            var ctx = new PegActionsContext { AppName = "app", SessionUserName = "amit" };
            var request = new JsonObject
            {
                ["axapprove"] = new JsonObject { ["axpapp"] = "app", ["username"] = "amit", ["taskid"] = "T1,T2" },
            };

            await _engine.DoBulkAxApproveAsync(ctx, request);

            Assert.Equal(new[] { "publish T1", "mail", "publish T1", "publish T2", "mail" }, _log);
            session.Verify(s => s.LoadDataAsync(1), Times.Once);
            session.Verify(s => s.LoadDataAsync(2), Times.Once);
            Assert.Equal(new[] { "Leave D1", "Leave D2" }, _mails.Select(m => m.Element("subject")!.Value));
            Assert.Equal(new[] { "Days: 3", "Days: 7" }, _mails.Select(m => m.Element("body")!.Value));
        }
    }
}
