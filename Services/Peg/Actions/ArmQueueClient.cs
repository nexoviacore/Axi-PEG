using System;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using Serilog;

namespace AxPeg.Services.Peg.Actions
{
    /// <summary>Posts ARMQueueData to ARM's ARMPushToQueue API, which puts it on RabbitMQ.</summary>
    public sealed class ArmQueueClient
    {
        private readonly IHttpClientFactory _httpClientFactory;

        public ArmQueueClient(IHttpClientFactory httpClientFactory) => _httpClientFactory = httpClientFactory;

        /// <summary>
        /// ARMPushToQueue answers 200 when the message is queued. False when it was not (logged,
        /// not raised). <paramref name="name"/> is only for the log.
        /// </summary>
        public async Task<bool> PushAsync(string rmqApiUrl, string queueName, JsonObject queueData, int delayMs, string name)
        {
            if (string.IsNullOrWhiteSpace(rmqApiUrl) || string.IsNullOrWhiteSpace(queueName))
            {
                Log.Warning("PushMessageToRMQ skipped for {TaskName}: AxRMQAPIURL or queue name is empty.", name);
                return false;
            }

            var body = new JsonObject
            {
                ["queuename"] = queueName,
                ["queuedata"] = queueData.ToJsonString(),
                ["trace"] = false,
                ["timespandelay"] = delayMs,
            };

            try
            {
                using HttpClient client = _httpClientFactory.CreateClient();
                using var content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json");
                using HttpResponseMessage response = await client.PostAsync(rmqApiUrl, content);
                string result = await response.Content.ReadAsStringAsync();
                if (response.IsSuccessStatusCode)
                {
                    Log.Debug("PushMessageToRMQ {Queue} for {TaskName}: {Result}", queueName, name, result);
                    return true;
                }

                Log.Warning("PushMessageToRMQ {Queue} for {TaskName} failed: {Status} {Result}", queueName, name, (int)response.StatusCode, result);
            }
            catch (Exception e)
            {
                Log.Warning("PushMessageToRMQ {Queue} for {TaskName} failed: {Message}", queueName, name, e.Message);
            }

            return false;
        }
    }
}
