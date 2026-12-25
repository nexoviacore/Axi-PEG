using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Xml.Linq;
using ARMCommon.Interface;
using AxPeg.Lib.Interfaces;
using Microsoft.Extensions.Configuration;
using Serilog;

namespace AxPeg.Services.Peg.Actions
{
    /// <summary>
    /// TXSMTP.SendMail (uXSMTP.pas) replaced by the AxMessageHub service: the mail node is posted
    /// to AxMessageHub:EmailUrl, and the hub sends it with the app's EmailSettings.
    /// </summary>
    /// <remarks>
    /// The hub reads the SMTP settings from a Redis key named in the request. As AxAuth's
    /// PasswordService does, the settings are written under a one-off key that expires, and the
    /// key is deleted once the hub has answered.
    /// Intentional parity deviations, from what the hub accepts:
    /// the sender is always the configured account (mailfrom and axusers.EmailPassword are not
    /// used); cc addresses go in To; each bcc address gets its own copy, so it stays hidden;
    /// attachments are not sent.
    /// One attempt per mail; errors are logged and never raised (ADR 0011).
    /// </remarks>
    public sealed class AxMessageHubMailer
    {
        public const string UrlSetting = "AxMessageHub:EmailUrl";
        public const string TimeoutSetting = "AxMessageHub:TimeoutSeconds";
        private const int DefaultTimeoutSeconds = 30;

        private static readonly Regex EmailPattern = new(@"^[^@\s]+@[^@\s]+\.[^@\s]+$", RegexOptions.Compiled);

        private readonly IHttpClientFactory _httpClientFactory;
        private readonly IAppSettingsService _appSettings;
        private readonly IRedisCacheService _redis;
        private readonly string _url;
        private readonly int _timeoutSeconds;

        public AxMessageHubMailer(IHttpClientFactory httpClientFactory, IAppSettingsService appSettings,
            IRedisCacheService redis, IConfiguration configuration)
        {
            _httpClientFactory = httpClientFactory;
            _appSettings = appSettings;
            _redis = redis;
            _url = configuration[UrlSetting]?.Trim() ?? string.Empty;
            _timeoutSeconds = int.TryParse(configuration[TimeoutSetting], out int seconds) && seconds > 0 ? seconds : DefaultTimeoutSeconds;
        }

        /// <summary>Mail is on only when the hub's address is configured.</summary>
        public bool Enabled => _url.Length > 0;

        /// <summary>
        /// Sends the &lt;root&gt; mail node (mailto, cc, bcc, subject, body, attach).
        /// Returns 'Success' when the hub sent every copy, otherwise ''.
        /// </summary>
        public async Task<string> SendAsync(string appName, XElement mail)
        {
            if (!Enabled)
            {
                Log.Warning("PEG mail not sent: {Setting} is not configured.", UrlSetting);
                return string.Empty;
            }

            string subject = Text(mail, "subject");
            string body = Text(mail, "body");
            var to = Addresses(mail, "mailto", "cc");
            var bcc = Addresses(mail, "bcc").Except(to, StringComparer.OrdinalIgnoreCase).ToList();
            if (to.Count + bcc.Count == 0 || subject.Trim().Length == 0)
            {
                Log.Warning("PEG mail '{Subject}' not sent: it has no valid recipient or no subject.", subject);
                return string.Empty;
            }

            if (Text(mail, "attach").Length > 0)
            {
                Log.Warning("PEG mail '{Subject}': attachments are not supported by AxMessageHub and are left out.", subject);
            }

            string key = $"ARM-{appName}-AxPegMail-{Guid.NewGuid():N}";
            bool keyWritten = false;
            try
            {
                var smtp = _appSettings.GetEmailSettings(appName);
                var redis = _appSettings.GetRedisSettings(appName);
                if (smtp == null || redis == null || string.IsNullOrWhiteSpace(smtp.Host) || string.IsNullOrWhiteSpace(smtp.User) || smtp.Port <= 0)
                {
                    Log.Warning("PEG mail '{Subject}' not sent: EmailSettings or Redis settings are missing for {App}.", subject, appName);
                    return string.Empty;
                }

                var copies = new List<List<string>>();
                if (to.Count > 0)
                {
                    copies.Add(to);
                }

                copies.AddRange(bcc.Select(address => new List<string> { address }));

                // The key must outlive every copy, each of which may take the full timeout.
                var config = new JsonObject
                {
                    ["host"] = smtp.Host,
                    ["port"] = smtp.Port.ToString(CultureInfo.InvariantCulture),
                    ["user"] = smtp.User,
                    ["pwd"] = smtp.Pwd,
                };
                keyWritten = await _redis.StringSetAsync(appName, key, config.ToJsonString(), _timeoutSeconds * copies.Count + 30);
                if (!keyWritten)
                {
                    Log.Warning("PEG mail '{Subject}' not sent: the mail settings could not be written to Redis.", subject);
                    return string.Empty;
                }

                bool allSent = true;
                foreach (List<string> recipients in copies)
                {
                    var request = new JsonObject
                    {
                        ["to"] = new JsonArray(recipients.Select(address => (JsonNode?)JsonValue.Create(address)).ToArray()),
                        ["subject"] = subject,
                        ["body"] = new JsonArray(body),
                        ["mailconfigsource"] = "Redis",
                        ["redis"] = new JsonObject
                        {
                            ["redisserver"] = redis.Host,
                            ["redisport"] = redis.Port.ToString(CultureInfo.InvariantCulture),
                            ["redispwd"] = redis.DecryptedPwd,
                            ["emailconfigkey"] = key,
                        },
                    };
                    allSent &= await PostAsync(request, subject, recipients.Count);
                }

                return allSent ? "Success" : string.Empty;
            }
            catch (Exception e)
            {
                Log.Warning("PEG mail '{Subject}' failed: {Message}", subject, e.Message);
                return string.Empty;
            }
            finally
            {
                if (keyWritten)
                {
                    await DeleteKeyAsync(appName, key);
                }
            }
        }

        private async Task<bool> PostAsync(JsonObject request, string subject, int recipients)
        {
            try
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(_timeoutSeconds));
                using HttpClient client = _httpClientFactory.CreateClient();
                using var content = new StringContent(request.ToJsonString(), Encoding.UTF8, "application/json");
                using HttpResponseMessage response = await client.PostAsync(_url, content, timeout.Token);
                string result = await response.Content.ReadAsStringAsync(timeout.Token);
                if (response.IsSuccessStatusCode)
                {
                    Log.Information("PEG mail '{Subject}' sent to {Count} recipient(s) through AxMessageHub.", subject, recipients);
                    return true;
                }

                Log.Warning("PEG mail '{Subject}' refused by AxMessageHub: {Status} {Result}", subject, (int)response.StatusCode, result);
            }
            catch (OperationCanceledException)
            {
                Log.Warning("PEG mail '{Subject}': AxMessageHub did not answer in {Seconds} s; the mail may still be sent.", subject, _timeoutSeconds);
            }
            catch (HttpRequestException e)
            {
                Log.Warning("PEG mail '{Subject}' not sent: AxMessageHub is not reachable: {Message}", subject, e.Message);
            }

            return false;
        }

        private async Task DeleteKeyAsync(string appName, string key)
        {
            try
            {
                await _redis.KeyDeleteAsync(appName, key);
            }
            catch (Exception e)
            {
                Log.Debug("Mail settings key not deleted, it will expire: {Message}", e.Message);
            }
        }

        private static string Text(XElement mail, string name) => mail.Element(name)?.Value ?? string.Empty;

        /// <summary>The distinct valid addresses; the hub refuses the whole mail for one bad address.</summary>
        private static List<string> Addresses(XElement mail, params string[] names)
        {
            var result = new List<string>();
            foreach (string item in names.SelectMany(name => Text(mail, name).Split(',', ';')).Select(item => item.Trim()))
            {
                if (item.Length == 0 || result.Contains(item, StringComparer.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (EmailPattern.IsMatch(item))
                {
                    result.Add(item);
                }
                else
                {
                    Log.Warning("PEG mail recipient '{Recipient}' skipped: not an e-mail address.", item);
                }
            }

            return result;
        }
    }
}
