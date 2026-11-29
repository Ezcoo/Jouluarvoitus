using System.Net.WebSockets;
using System.Text.Json;

namespace Jouluarvoitus;

internal sealed class DiscordGateway(string token, Uri gatewayUrl, Func<JsonElement, CancellationToken, Task> onInteraction)
{
    private string? sessionId;
    private Uri? resumeUrl;
    private int sequence = -1;
    private readonly HashSet<Task> interactions = [];

    public async Task RunAsync(CancellationToken stopping)
    {
        int retrySeconds = 5;
        try
        {
            while (!stopping.IsCancellationRequested)
            {
                var connectedAt = DateTimeOffset.UtcNow;
                try { await ConnectAsync(stopping); }
                catch (Exception error) when (error is WebSocketException or HttpRequestException or OperationCanceledException or IOException)
                {
                    if (!stopping.IsCancellationRequested) Console.Error.WriteLine("Discord-yhteys katkesi. Yhdistetään uudelleen.");
                }
                if (stopping.IsCancellationRequested) break;

                if (DateTimeOffset.UtcNow - connectedAt > TimeSpan.FromMinutes(1)) retrySeconds = 5;
                await Task.Delay(TimeSpan.FromSeconds(retrySeconds), stopping);
                retrySeconds = Math.Min(60, retrySeconds * 2);
            }
        }
        finally { await Task.WhenAll(interactions); }
    }

    private async Task ConnectAsync(CancellationToken stopping)
    {
        using var socket = new ClientWebSocket();
        using var connection = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        using var handshake = CancellationTokenSource.CreateLinkedTokenSource(stopping);
        using var sendLock = new SemaphoreSlim(1);
        handshake.CancelAfter(TimeSpan.FromSeconds(15));
        var endpoint = new UriBuilder(resumeUrl ?? gatewayUrl) { Query = "v=10&encoding=json" }.Uri;
        await socket.ConnectAsync(endpoint, handshake.Token);
        var hello = await ReadAsync(socket, handshake.Token);
        if (hello is null)
        {
            HandleClose(socket.CloseStatus);
            return;
        }
        if (hello.Value.GetProperty("op").GetInt32() != 10) throw new IOException("Discord Gateway ei lähettänyt Hello-tapahtumaa.");

        var interval = TimeSpan.FromMilliseconds(hello.Value.GetProperty("d").GetProperty("heartbeat_interval").GetInt32());
        int awaitingAck = 0;
        var heartbeat = RunHeartbeatAsync();
        try
        {
            if (sessionId is null)
            {
                await SendAsync(new
                {
                    op = 2, d = new { token, intents = 0, properties = new { os = Environment.OSVersion.Platform.ToString(), browser = "Jouluarvoitus", device = "Jouluarvoitus" } }
                });
            }
            else await SendAsync(new { op = 6, d = new { token, session_id = sessionId, seq = sequence } });

            while (!connection.IsCancellationRequested)
            {
                var next = await ReadAsync(socket, connection.Token);
                if (next is null)
                {
                    HandleClose(socket.CloseStatus);
                    break;
                }

                var packet = next.Value;
                switch (packet.GetProperty("op").GetInt32())
                {
                    case 0:
                        var data = packet.GetProperty("d");
                        Volatile.Write(ref sequence, packet.GetProperty("s").GetInt32());
                        switch (packet.GetProperty("t").GetString())
                        {
                            case "READY":
                                sessionId = data.GetProperty("session_id").GetString();
                                resumeUrl = new Uri(data.GetProperty("resume_gateway_url").GetString()!);
                                Console.WriteLine("Discord-yhteys valmis. Komento: /mysteeri");
                                break;
                            case "INTERACTION_CREATE":
                                // Komennon verkkopyynnöt eivät pysäytä Gatewayn vastaanottoa.
                                interactions.RemoveWhere(task => task.IsCompletedSuccessfully);
                                interactions.Add(onInteraction(data, stopping));
                                break;
                        }
                        break;
                    case 1:
                        await SendHeartbeatAsync();
                        break;
                    case 7:
                        return;
                    case 9:
                        if (!packet.GetProperty("d").GetBoolean()) ResetSession();
                        return;
                    case 11:
                        Volatile.Write(ref awaitingAck, 0);
                        break;
                }
            }
        }
        finally
        {
            connection.Cancel();
            await heartbeat;
        }

        async Task SendAsync(object packet)
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(packet);
            await sendLock.WaitAsync(connection.Token);
            try { await socket.SendAsync(bytes, WebSocketMessageType.Text, true, connection.Token); }
            finally { sendLock.Release(); }
        }

        Task SendHeartbeatAsync()
        {
            Volatile.Write(ref awaitingAck, 1);
            int latestSequence = Volatile.Read(ref sequence);
            return SendAsync(new { op = 1, d = latestSequence < 0 ? (int?)null : latestSequence });
        }

        async Task RunHeartbeatAsync()
        {
            try
            {
                await Task.Delay(interval * Random.Shared.NextDouble(), connection.Token);
                while (!connection.IsCancellationRequested)
                {
                    if (Volatile.Read(ref awaitingAck) != 0) break;
                    await SendHeartbeatAsync();
                    await Task.Delay(interval, connection.Token);
                }
            }
            catch (Exception error) when (error is WebSocketException or OperationCanceledException or IOException) { }
            finally { connection.Cancel(); }
        }
    }

    private void HandleClose(WebSocketCloseStatus? status)
    {
        int? code = (int?)status;
        if (code is 4004 or 4010 or 4011 or 4012 or 4013 or 4014)
            throw new InvalidOperationException($"Discord hylkäsi Gateway-yhteyden (koodi {code}). Tarkista botin asetukset.");
        if (code is 4003 or 4007 or 4009) ResetSession();
    }

    private void ResetSession()
    {
        sessionId = null;
        resumeUrl = null;
        sequence = -1;
    }

    private static async Task<JsonElement?> ReadAsync(ClientWebSocket socket, CancellationToken cancellation)
    {
        byte[] buffer = new byte[8192];
        using var message = new MemoryStream();
        WebSocketReceiveResult fragment;
        do
        {
            fragment = await socket.ReceiveAsync(new ArraySegment<byte>(buffer), cancellation);
            if (fragment.MessageType == WebSocketMessageType.Close) return null;
            if (message.Length + fragment.Count > 2_000_000) throw new IOException("Gateway-paketti on liian suuri.");
            message.Write(buffer, 0, fragment.Count);
        } while (!fragment.EndOfMessage);

        message.Position = 0;
        using var packet = await JsonDocument.ParseAsync(message, cancellationToken: cancellation);
        return packet.RootElement.Clone();
    }
}
