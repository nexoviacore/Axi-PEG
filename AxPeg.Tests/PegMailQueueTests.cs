using System.Net;
using System.Text.Json.Nodes;
using System.Xml.Linq;
using ARMCommon.Interface;
using ARMCommon.Model;
using AxPeg.Lib.Interfaces;
using AxPeg.Services.Peg.Actions;
using Microsoft.Extensions.Configuration;
using Moq;
using Xunit;

namespace AxPeg.Tests
{
    /// <summary>The mail queue: the message OTPService reads, the SMTP settings in Redis and failure handling.</summary>
    public class PegMailQueueTests
    {
        private const string Password = "dummy-smtp-password";
        private const string Url = "http://arm.example.com/api/v1/ARMPushToQueue";
        private const string Queue = "axpeg_email";

        private sealed class FakeHandler : HttpMessageHandler
        {
            public List<string> Bodies { get; } = new();
            public Func<CancellationToken, Task<HttpResponseMessage>> Respond { get; set; } =
                _ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK));
            public Action OnSend { get; set; } = () => { };

            protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            {
                OnSend();
                Bodies.Add(await request.Content!.ReadAsStringAsync(cancellationToken));
                return await Respond(cancellationToken);
            }
        }

        private readonly FakeHandler _handler = new();
        private readonly Mock<IAppSettingsService> _settings = new();
        private readonly Mock<IRedisCacheService> _redis = new();
        private readonly List<string> _log = new();
        private string _key = string.Empty;
        private string _value = string.Empty;
        private int? _expiry;

        public PegMailQueueTests()
        {
            _settings.Setup(s => s.GetEmailSettings("app"))
                .Returns(new EmailSettings { Host = "smtp.example.com", Port = 587, User = "test@example.com", Pwd = Password });
            _settings.Setup(s => s.GetRedisSettings("app"))
                .Returns(new RedisSettings { Host = "redis.example.com", Port = 6379, DecryptedPwd = "r" });
            _redis.Setup(r => r.StringSetAsync("app", It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int?>()))
                .Callback((string _, string key, string value, int? expiry) =>
                {
                    (_key, _value, _expiry) = (key, value, expiry);
                    _log.Add("set");
                })
                .ReturnsAsync(true);
            _settings.Setup(s => s.GetInternalResources("app")).Returns(new InternalResources { AxRMQAPIURL = Url });
            _handler.OnSend = () => _log.Add("post");
        }

        private PegMailQueue Mailer(string queue = Queue)
        {
            var factory = new Mock<IHttpClientFactory>();
            factory.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient(_handler, disposeHandler: false));
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { [PegMailQueue.QueueSetting] = queue }).Build();
            return new PegMailQueue(new ArmQueueClient(factory.Object), _settings.Object, _redis.Object, configuration);
        }

        private static XElement Mail(string to = "a@example.com", string cc = "", string bcc = "", string subject = "Hello",
            string body = "Body", string attach = "") =>
            new("root", new XElement("mailto", to), new XElement("cc", cc), new XElement("bcc", bcc),
                new XElement("subject", subject), new XElement("body", body), new XElement("attach", attach));

        /// <summary>The message inside queuedata, a string as ARM and OTPService expect.</summary>
        private JsonNode Message(int index) => JsonNode.Parse(JsonNode.Parse(_handler.Bodies[index])!["queuedata"]!.GetValue<string>())!;

        private string[] To(int index) => Message(index)["email"]!["to"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray();

        [Fact]
        public async Task Message_HasTheShapeOtpServiceReads()
        {
            Assert.Equal("Success", await Mailer().SendAsync("app", Mail(body: "<p>Say \"hi\"</p>", attach: "f__x.pdf")));

            Assert.Equal(Queue, JsonNode.Parse(_handler.Bodies[0])!["queuename"]!.GetValue<string>());
            JsonNode message = Message(0);
            Assert.Equal(new[] { "email", "redis" }, message.AsObject().Select(p => p.Key));
            Assert.Equal(new[] { "a@example.com" }, To(0));
            Assert.Equal("Hello", message["email"]!["subject"]!.GetValue<string>());
            Assert.Equal("<p>Say \"hi\"</p>", Assert.Single(message["email"]!["body"]!.AsArray())!.GetValue<string>());
            Assert.Equal("redis.example.com", message["redis"]!["redisserver"]!.GetValue<string>());
            Assert.Equal("6379", message["redis"]!["redisport"]!.GetValue<string>());
            Assert.Equal("r", message["redis"]!["redispwd"]!.GetValue<string>());
            Assert.Equal(_key, message["redis"]!["emailconfigkey"]!.GetValue<string>());
        }

        [Fact]
        public async Task SmtpSettings_GoToRedisOnly_AndStayForTheConsumer()
        {
            await Mailer().SendAsync("app", Mail());

            JsonNode config = JsonNode.Parse(_value)!;
            Assert.Equal("smtp.example.com", config["host"]!.GetValue<string>());
            Assert.Equal("587", config["port"]!.GetValue<string>()); // a string, as the hub deserializes it
            Assert.Equal("test@example.com", config["user"]!.GetValue<string>());
            Assert.Equal(Password, config["pwd"]!.GetValue<string>());
            Assert.DoesNotContain(Password, _handler.Bodies[0]);
            Assert.Equal("ARM-app-AxPegMail", _key);
            Assert.Equal(7 * 24 * 60 * 60, _expiry);
            Assert.Equal(new[] { "set", "post" }, _log);
            _redis.Verify(r => r.KeyDeleteAsync(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
        }

        [Fact]
        public async Task Cc_IsMergedIntoToAndDeduplicated()
        {
            await Mailer().SendAsync("app", Mail(to: "a@example.com; b@example.com", cc: "B@example.com,c@example.com,a@example.com"));

            Assert.Single(_handler.Bodies);
            Assert.Equal(new[] { "a@example.com", "b@example.com", "c@example.com" }, To(0));
        }

        [Fact]
        public async Task EachBcc_GetsItsOwnPost_AndIsNotInTheMainOne()
        {
            await Mailer().SendAsync("app", Mail(bcc: "x@example.com,y@example.com,A@example.com"));

            Assert.Equal(3, _handler.Bodies.Count);
            Assert.Equal(new[] { "a@example.com" }, To(0));
            Assert.Equal(new[] { "x@example.com" }, To(1));
            Assert.Equal(new[] { "y@example.com" }, To(2));
            Assert.DoesNotContain("x@example.com", _handler.Bodies[0]);
            Assert.DoesNotContain("y@example.com", _handler.Bodies[0]);
            Assert.Equal(new[] { "set", "post", "post", "post" }, _log);
        }

        [Fact]
        public async Task BccOnly_IsSent()
        {
            Assert.Equal("Success", await Mailer().SendAsync("app", Mail(to: "", bcc: "x@example.com")));
            Assert.Equal(new[] { "x@example.com" }, To(0));
        }

        [Fact]
        public async Task InvalidAddresses_AreSkipped()
        {
            await Mailer().SendAsync("app", Mail(to: "amit, a@example.com, b@nodot, c d@example.com"));

            Assert.Equal(new[] { "a@example.com" }, To(0));
        }

        [Theory]
        [InlineData("", "Hello", "Body")]
        [InlineData("not-an-address", "Hello", "Body")]
        [InlineData("a@example.com", "", "Body")]
        [InlineData("a@example.com", "   ", "Body")]
        [InlineData("a@example.com", "Hello", " ")]
        public async Task WithoutRecipientSubjectOrBody_NothingIsSent(string to, string subject, string body)
        {
            Assert.Equal(string.Empty, await Mailer().SendAsync("app", Mail(to: to, subject: subject, body: body)));
            Assert.Empty(_log);
        }

        [Fact]
        public async Task MissingEmailSettings_NothingIsSent()
        {
            _settings.Setup(s => s.GetEmailSettings("app")).Returns((EmailSettings?)null);

            Assert.Equal(string.Empty, await Mailer().SendAsync("app", Mail()));
            Assert.Empty(_log);
        }

        [Theory]
        [InlineData("")]
        [InlineData("   ")]
        public async Task EmptyQueueName_IsOff(string queue)
        {
            PegMailQueue mailer = Mailer(queue);

            Assert.False(mailer.Enabled);
            Assert.Equal(string.Empty, await mailer.SendAsync("app", Mail()));
            Assert.Empty(_log);
        }

        [Fact]
        public async Task KeyNotWritten_NothingIsPosted()
        {
            _redis.Setup(r => r.StringSetAsync("app", It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int?>())).ReturnsAsync(false);

            Assert.Equal(string.Empty, await Mailer().SendAsync("app", Mail()));
            Assert.Empty(_handler.Bodies);
        }

        [Fact]
        public async Task RedisFailure_DoesNotThrow()
        {
            _redis.Setup(r => r.StringSetAsync("app", It.IsAny<string>(), It.IsAny<string>(), It.IsAny<int?>()))
                .ThrowsAsync(new InvalidOperationException("redis down"));

            Assert.Equal(string.Empty, await Mailer().SendAsync("app", Mail()));
            Assert.Empty(_handler.Bodies);
        }

        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task QueueFailure_ReturnsEmpty(bool unreachable)
        {
            _handler.Respond = _ => unreachable
                ? throw new HttpRequestException("connection refused")
                : Task.FromResult(new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("QUEUEDATAINSERTIONFAILED") });

            Assert.Equal(string.Empty, await Mailer().SendAsync("app", Mail()));
            Assert.Equal(new[] { "set", "post" }, _log);
        }

        [Fact]
        public async Task MissingQueueApiUrl_ReturnsEmpty()
        {
            _settings.Setup(s => s.GetInternalResources("app")).Returns((InternalResources?)null);

            Assert.Equal(string.Empty, await Mailer().SendAsync("app", Mail()));
            Assert.Empty(_handler.Bodies);
        }

        [Fact]
        public async Task OneFailedCopy_StillSendsTheOthers_AndReturnsEmpty()
        {
            int calls = 0;
            _handler.Respond = _ => Task.FromResult(new HttpResponseMessage(++calls == 1 ? HttpStatusCode.BadRequest : HttpStatusCode.OK));

            Assert.Equal(string.Empty, await Mailer().SendAsync("app", Mail(bcc: "x@example.com")));
            Assert.Equal(new[] { "set", "post", "post" }, _log);
        }
    }
}
