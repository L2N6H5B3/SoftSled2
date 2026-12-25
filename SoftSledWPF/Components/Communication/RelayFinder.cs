using System;
using System.IO;
using System.Net.Sockets;
using System.Text;
using System.Threading.Tasks;

namespace SoftSled.Components.Communication {

    /// <summary>
    /// Chooses the port for the extender connection: the SoftSled relay on the
    /// WMC PC if it has one (HostRelay, installed by Host Setup), otherwise the
    /// extender port itself. The relay keeps Wi-Fi delay from slowing WMC down.
    /// </summary>
    public static class RelayFinder {
        public const ushort DirectPort = 3390;
        public const ushort RelayPort  = 3392;

        private const string Hello       = "SSLD-RELAY?\n";
        private const string ReplyPrefix = "SSLD-RELAY ";

        // A relay on an awake PC answers within a few ms, so this is long even for Wi-Fi.
        private const int RelayAnswerMs = 500;
        // How long a sleeping PC gets to wake. Same as FreeRDP's own connect timeout.
        private const int WakeMs = 15000;

        public static async Task<ushort> ChoosePortAsync(string host, Action<string> log) {
            if (await RelayAnswersAsync(host)) {
                log("Relay: found on port " + RelayPort + ", connecting through it");
                return RelayPort;
            }

            // Silence means there is no relay, or that the PC is asleep. A
            // connection to the extender port wakes it, as it did before the
            // relay existed. Once that answers, the PC is awake: ask again.
            var started = DateTime.UtcNow;
            using (var client = new TcpClient()) {
                if (!await ConnectAsync(client, host, DirectPort, WakeMs)) {
                    log("Relay: no answer from the WMC PC, trying the normal connection");
                    return DirectPort;
                }
            }
            int waited = (int)(DateTime.UtcNow - started).TotalMilliseconds;
            if (await RelayAnswersAsync(host)) {
                log("Relay: found on port " + RelayPort + " after waiting " + waited + " ms for the WMC PC");
                return RelayPort;
            }
            log("Relay: not found, using the normal connection (WMC PC answered in " + waited + " ms)");
            return DirectPort;
        }

        private static async Task<bool> RelayAnswersAsync(string host) {
            using (var client = new TcpClient()) {
                var ask = AskAsync(client, host);
                // On a timeout the client is closed, which ends the abandoned attempt.
                return await Task.WhenAny(ask, Task.Delay(RelayAnswerMs)) == ask && await ask;
            }
        }

        private static async Task<bool> AskAsync(TcpClient client, string host) {
            try {
                await client.ConnectAsync(host, RelayPort).ConfigureAwait(false);
                var stream = client.GetStream();
                byte[] hello = Encoding.ASCII.GetBytes(Hello);
                await stream.WriteAsync(hello, 0, hello.Length).ConfigureAwait(false);
                byte[] reply = new byte[ReplyPrefix.Length];
                int count = 0;
                while (count < reply.Length) {
                    int n = await stream.ReadAsync(reply, count, reply.Length - count).ConfigureAwait(false);
                    if (n == 0) return false;
                    count += n;
                }
                return Encoding.ASCII.GetString(reply) == ReplyPrefix;
            } catch (Exception ex) when (IsNetworkFailure(ex)) {
                return false;
            }
        }

        private static async Task<bool> ConnectAsync(TcpClient client, string host, int port, int timeoutMs) {
            var connect = TryConnectAsync(client, host, port);
            return await Task.WhenAny(connect, Task.Delay(timeoutMs)) == connect && await connect;
        }

        private static async Task<bool> TryConnectAsync(TcpClient client, string host, int port) {
            try {
                await client.ConnectAsync(host, port).ConfigureAwait(false);
                return true;
            } catch (Exception ex) when (IsNetworkFailure(ex)) {
                return false;
            }
        }

        // The last three are what a TcpClient closed part-way through throws.
        private static bool IsNetworkFailure(Exception ex) {
            return ex is SocketException || ex is IOException || ex is ObjectDisposedException
                || ex is NullReferenceException || ex is InvalidOperationException;
        }
    }
}
