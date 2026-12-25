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
    /// <summary>The AxMessageHub client: request shape, the temporary Redis key and failure handling.</summary>
    public class AxMessageHubMailerTests
    {
        private const string Password = "dummy-smtp-password";
        private const string Url = "http://hub.example.com/api/Messaging/email";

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

        public AxMessageHubMailerTests()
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
            _redis.Setup(r => r.KeyDeleteAsync("app", It.IsAny<string>()))
                .Callback((string _, string key) => _log.Add(key == _key ? "delete" : "delete other"))
                .ReturnsAsync(true);
            _handler.OnSend = () => _log.Add("post");
        }

        private AxMessageHubMailer Mailer(string url = Url, string timeout = "30")
        {
            var factory = new Mock<IHttpClientFactory>();
            factory.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient(_handler, disposeHandler: false));
            var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
            {
                [AxMessageHubMailer.UrlSetting] = url,
                [AxMessageHubMailer.TimeoutSetting] = timeout,
            }).Build();
            return new AxMessageHubMailer(factory.Object, _settings.Object, _redis.Object, configuration);
        }

        private static XElement Mail(string to = "a@example.com", string cc = "", string bcc = "", string subject = "Hello",
            string body = "Body", string attach = "") =>
            new("root", new XElement("mailto", to), new XElement("cc", cc), new XElement("bcc", bcc),
                new XElement("subject", subject), new XElement("body", body), new XElement("attach", attach));

        private JsonNode Post(int index) => JsonNode.Parse(_handler.Bodies[index])!;

        private string[] To(int index) => Post(index)["to"]!.AsArray().Select(n => n!.GetValue<string>()).ToArray();

        [Fact]
        public async Task Payload_HasTheShapeTheHubExpects()
        {
            Assert.Equal("Success", await Mailer().SendAsync("app", Mail(attach: "f__x.pdf")));

            JsonNode post = Post(0);
            Assert.Equal(new[] { "to", "subject", "body", "mailconfigsource", "redis" }, post.AsObject().Select(p => p.Key));
            Assert.Equal(new[] { "a@example.com" }, To(0));
            Assert.Equal("Hello", post["subject"]!.GetValue<string>());
            Assert.Equal("Body", Assert.Single(post["body"]!.AsArray())!.GetValue<string>());
            Assert.Equal("Redis", post["mailconfigsource"]!.GetValue<string>());
            Assert.Equal("redis.example.com", post["redis"]!["redisserver"]!.GetValue<string>());
            Assert.Equal("6379", post["redis"]!["redisport"]!.GetValue<string>());
            Assert.Equal("r", post["redis"]!["redispwd"]!.GetValue<string>());
            Assert.Equal(_key, post["redis"]!["emailconfigkey"]!.GetValue<string>());
            Assert.StartsWith("ARM-app-AxPegMail-", _key);
        }

        [Fact]
        public async Task SmtpSettings_GoToRedisOnly_WithAnExpiry_AndAreDeleted()
        {
            await Mailer().SendAsync("app", Mail());

            JsonNode config = JsonNode.Parse(_value)!;
            Assert.Equal("smtp.example.com", config["host"]!.GetValue<string>());
            Assert.Equal("587", config["port"]!.GetValue<string>()); // a string, as the hub deserializes it
            Assert.Equal("test@example.com", config["user"]!.GetValue<string>());
            Assert.Equal(Password, config["pwd"]!.GetValue<string>());
            Assert.DoesNotContain(Password, _handler.Bodies[0]);
            Assert.Equal(60, _expiry);
            Assert.Equal(new[] { "set", "post", "delete" }, _log);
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
            Assert.Equal(120, _expiry); // outlives all three posts
            Assert.Equal(new[] { "set", "post", "post", "post", "delete" }, _log);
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
        [InlineData("", "Hello")]
        [InlineData("not-an-address", "Hello")]
        [InlineData("a@example.com", "")]
        [InlineData("a@example.com", "   ")]
        public async Task WithoutRecipientOrSubject_NothingIsSent(string to, string subject)
        {
            Assert.Equal(string.Empty, await Mailer().SendAsync("app", Mail(to: to, subject: subject)));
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
        public async Task EmptyUrl_IsOff(string url)
        {
            AxMessageHubMailer mailer = Mailer(url);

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
        [InlineData("400")]
        [InlineData("refused")]
        [InlineData("timeout")]
        public async Task HubFailure_ReturnsEmptyAndDeletesTheKey(string failure)
        {
            _handler.Respond = async token =>
            {
                if (failure == "refused")
                {
                    throw new HttpRequestException("connection refused");
                }

                if (failure == "timeout")
                {
                    await Task.Delay(Timeout.Infinite, token);
                }

                return new HttpResponseMessage(HttpStatusCode.BadRequest) { Content = new StringContent("{\"result\":\"Fail\"}") };
            };

            Assert.Equal(string.Empty, await Mailer(timeout: "1").SendAsync("app", Mail()));
            Assert.Equal(new[] { "set", "post", "delete" }, _log);
        }

        [Fact]
        public async Task OneFailedCopy_StillSendsTheOthers_AndReturnsEmpty()
        {
            int calls = 0;
            _handler.Respond = _ => Task.FromResult(new HttpResponseMessage(++calls == 1 ? HttpStatusCode.BadRequest : HttpStatusCode.OK));

            Assert.Equal(string.Empty, await Mailer().SendAsync("app", Mail(bcc: "x@example.com")));
            Assert.Equal(new[] { "set", "post", "post", "delete" }, _log);
        }

        [Fact]
        public async Task FailedKeyDelete_DoesNotChangeTheResult()
        {
            _redis.Setup(r => r.KeyDeleteAsync("app", It.IsAny<string>())).ThrowsAsync(new InvalidOperationException("redis down"));

            Assert.Equal("Success", await Mailer().SendAsync("app", Mail()));
        }
    }
}
