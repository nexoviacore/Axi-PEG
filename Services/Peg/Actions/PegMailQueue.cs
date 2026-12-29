using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Xml.Linq;
using ARMCommon.Interface;
using AxPeg.Lib.Interfaces;
using Microsoft.Extensions.Configuration;
using Serilog;

namespace AxPeg.Services.Peg.Actions
{
    /// <summary>
    /// TXSMTP.SendMail (uXSMTP.pas) replaced by a queue: the mail node is put on
    /// AxPegMail:QueueName. The OTPService instance on that queue posts it to AxMessageHub, which
    /// sends it with the app's EmailSettings.
    /// </summary>
    /// <remarks>
    /// The hub reads the SMTP settings from a Redis key named in the message. The consumer may run
    /// much later, so the key is one per app, rewritten with each mail and kept for a week.
    /// Intentional parity deviations, from what the hub accepts:
    /// the sender is always the configured account (mailfrom and axusers.EmailPassword are not
    /// used); cc addresses go in To; each bcc address gets its own copy, so it stays hidden;
    /// attachments are not sent.
    /// One attempt per mail; errors are logged and never raised (ADR 0011).
    /// </remarks>
    public sealed class PegMailQueue
    {
        public const string QueueSetting = "AxPegMail:QueueName";
        private const int KeySeconds = 7 * 24 * 60 * 60;

        private static readonly Regex EmailPattern = new(@"^[^@\s]+@[^@\s]+\.[^@\s]+$", RegexOptions.Compiled);

        private readonly ArmQueueClient _queue;
        private readonly IAppSettingsService _appSettings;
        private readonly IRedisCacheService _redis;
        private readonly string _queueName;

        public PegMailQueue(ArmQueueClient queue, IAppSettingsService appSettings, IRedisCacheService redis, IConfiguration configuration)
        {
            _queue = queue;
            _appSettings = appSettings;
            _redis = redis;
            _queueName = configuration[QueueSetting]?.Trim() ?? string.Empty;
        }

        /// <summary>Mail is on only when its queue is configured.</summary>
        public bool Enabled => _queueName.Length > 0;

        /// <summary>
        /// Queues the &lt;root&gt; mail node (mailto, cc, bcc, subject, body, attach).
        /// Returns 'Success' when every copy was queued, otherwise ''.
        /// </summary>
        public async Task<string> SendAsync(string appName, XElement mail)
        {
            if (!Enabled)
            {
                Log.Warning("PEG mail not sent: {Setting} is not configured.", QueueSetting);
                return string.Empty;
            }

            string subject = Text(mail, "subject");
            string body = Text(mail, "body");
            var to = Addresses(mail, "mailto", "cc");
            var bcc = Addresses(mail, "bcc").Except(to, StringComparer.OrdinalIgnoreCase).ToList();
            if (to.Count + bcc.Count == 0 || string.IsNullOrWhiteSpace(subject) || string.IsNullOrWhiteSpace(body))
            {
                Log.Warning("PEG mail '{Subject}' not sent: it has no valid recipient, no subject or no body.", subject);
                return string.Empty;
            }

            if (Text(mail, "attach").Length > 0)
            {
                Log.Warning("PEG mail '{Subject}': attachments are not supported by AxMessageHub and are left out.", subject);
            }

            string key = $"ARM-{appName}-AxPegMail";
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

                var config = new JsonObject
                {
                    ["host"] = smtp.Host,
                    ["port"] = smtp.Port.ToString(CultureInfo.InvariantCulture),
                    ["user"] = smtp.User,
                    ["pwd"] = smtp.Pwd,
                };
                if (!await _redis.StringSetAsync(appName, key, config.ToJsonString(), KeySeconds))
                {
                    Log.Warning("PEG mail '{Subject}' not sent: the mail settings could not be written to Redis.", subject);
                    return string.Empty;
                }

                string rmqApiUrl = _appSettings.GetInternalResources(appName)?.AxRMQAPIURL ?? string.Empty;
                bool allQueued = true;
                foreach (List<string> recipients in copies)
                {
                    // OTPService's message; it copies redis into the mail it posts to the hub.
                    var message = new JsonObject
                    {
                        ["email"] = new JsonObject
                        {
                            ["to"] = new JsonArray(recipients.Select(address => (JsonNode?)JsonValue.Create(address)).ToArray()),
                            ["subject"] = subject,
                            ["body"] = new JsonArray(body),
                        },
                        ["redis"] = new JsonObject
                        {
                            ["redisserver"] = redis.Host,
                            ["redisport"] = redis.Port.ToString(CultureInfo.InvariantCulture),
                            ["redispwd"] = redis.DecryptedPwd ?? string.Empty,
                            ["emailconfigkey"] = key,
                        },
                    };
                    bool queued = await _queue.PushAsync(rmqApiUrl, _queueName, message, 0, "mail");
                    if (queued)
                    {
                        Log.Information("PEG mail '{Subject}' queued for {Count} recipient(s).", subject, recipients.Count);
                    }

                    allQueued &= queued;
                }

                return allQueued ? "Success" : string.Empty;
            }
            catch (Exception e)
            {
                Log.Warning("PEG mail '{Subject}' failed: {Message}", subject, e.Message);
                return string.Empty;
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
