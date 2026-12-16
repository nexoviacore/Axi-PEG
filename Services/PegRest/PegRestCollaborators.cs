using System;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;
using System.Xml.Linq;
using AxPeg.Services.Peg.Actions;

namespace AxPeg.Services.PegRest
{
    /// <summary>
    /// Request-local state of one TASBPegObj call (ADR 0004). The workflow fields TASBPegObj
    /// shares with TAxPEGActions live in <see cref="Actions"/>, so the routines both units have
    /// in identical form run on the actions engine; the fields only the REST object has are here.
    /// </summary>
    public sealed class PegRestContext
    {
        public PegActionsContext Actions { get; } = new();

        /// <summary>axSeed: the login seed sent with the request.</summary>
        public string Seed { get; set; } = string.Empty;

        /// <summary>openConnect: the call opened the project connection (CloseProject closes it).</summary>
        public bool OpenConnect { get; set; }

        /// <summary>The connection was opened by ConnectToProject (dbm assigned).</summary>
        public bool Connected { get; set; }

        /// <summary>XMLDoc: the request converted to the Axpert transaction XML, handed to the form runtime.</summary>
        public XDocument? InputXml { get; set; }

        /// <summary>close_err: the error raised while closing the project.</summary>
        public string CloseError { get; set; } = string.Empty;

        /// <summary>ASBCommonObj.ServiceStartTtime.</summary>
        public DateTime ServiceStart { get; set; } = DateTime.Now;

        /// <summary>RMQ server read from Redis by ReadRMQServerConfig (sRMQ_Host ... sRMQ_Queue).</summary>
        public string RmqHost { get; set; } = string.Empty;
        public int RmqPort { get; set; }
        public string RmqUserName { get; set; } = string.Empty;
        public string RmqPassword { get; set; } = string.Empty;
        public string RmqQueue { get; set; } = string.Empty;
    }

    /// <summary>
    /// TASBCommonObj (uASBCommonObj, not in the sources): the Axpert web-service session. Only
    /// the session check the PEG REST calls make is exposed; <see cref="AsbCommonObj"/> implements it.
    /// </summary>
    public interface IAsbSession
    {
        /// <summary>
        /// ASBCommonObj.licCheck := licCheck; ValidateSessionForMob: '' (or any text that does not
        /// start with '{"error":') when the user, password and seed open a valid session,
        /// otherwise '{"error":"&lt;message&gt;"}'.
        /// </summary>
        Task<string> ValidateSessionForMobAsync(PegRestContext context, bool licCheck);

        /// <summary>
        /// The action fields as the legacy {"&lt;serviceCall&gt;":{...}} request, filled from the ARM
        /// session; or the error text when the ARMSessionId is not a valid ARM session.
        /// </summary>
        Task<(System.Text.Json.Nodes.JsonObject? Request, string Error)> FromArmRequestAsync(
            string armSessionId, System.Text.Json.Nodes.JsonObject fields, string serviceCall);

        /// <summary>The ARM session's APPNAME (as ARM's AxPut reads it), or null when the ARMSessionId is not a valid ARM session.</summary>
        Task<string?> SessionAppNameAsync(string armSessionId);
    }

    /// <summary>
    /// StompClient (StompClient.pas, not in the sources) as PublishMessage used it: connect,
    /// send one message to a queue, disconnect. Delivery is unchanged (ADR 0011): no retries.
    /// </summary>
    public interface IStompPublisher
    {
        /// <summary>
        /// StompClient_Pub.connect, Send(queue, message), Disconnect. A failed send is reported
        /// to <paramref name="onSendError"/> and not raised; a failed connect is raised.
        /// <paramref name="beforeSendFrame"/> receives each SEND frame's text (SetOnBeforeSendFrame).
        /// </summary>
        Task PublishAsync(string host, int port, string userName, string password, string queue, string message,
            Action<string> beforeSendFrame, Action<Exception> onSendError);
    }

    /// <summary>A minimal STOMP 1.0 client over TCP: CONNECT, SEND, DISCONNECT frames.</summary>
    public sealed class StompPublisher : IStompPublisher
    {
        public async Task PublishAsync(string host, int port, string userName, string password, string queue, string message,
            Action<string> beforeSendFrame, Action<Exception> onSendError)
        {
            using var client = new TcpClient();
            await client.ConnectAsync(host, port);
            NetworkStream stream = client.GetStream();
            await WriteFrameAsync(stream, "CONNECT\nlogin:" + userName + "\npasscode:" + password + "\n\n");
            await ReadFrameAsync(stream, "CONNECTED");
            try
            {
                try
                {
                    string frame = "SEND\ndestination:" + queue + "\ncontent-length:" + Encoding.UTF8.GetByteCount(message) + "\n\n" + message;
                    beforeSendFrame(frame);
                    await WriteFrameAsync(stream, frame);
                }
                catch (Exception e)
                {
                    onSendError(e);
                }
            }
            finally
            {
                await WriteFrameAsync(stream, "DISCONNECT\n\n");
            }
        }

        private static Task WriteFrameAsync(Stream stream, string frame)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(frame + "\0");
            return stream.WriteAsync(bytes, 0, bytes.Length);
        }

        private static async Task ReadFrameAsync(Stream stream, string expectedCommand)
        {
            var text = new StringBuilder();
            var buffer = new byte[1];
            while (await stream.ReadAsync(buffer, 0, 1) == 1 && buffer[0] != 0)
            {
                text.Append((char)buffer[0]);
            }

            string command = text.ToString().TrimStart('\n', '\r').Split('\n')[0].Trim();
            if (command != expectedCommand)
            {
                throw new IOException("STOMP server answered " + (command == string.Empty ? "nothing" : command) + " to CONNECT: " + text);
            }
        }
    }
}
