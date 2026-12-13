// <copyright file="ButtplugWebsocketConnectorTests.cs" company="Nonpolynomial Labs LLC">
// Buttplug C# Source Code File - Visit https://buttplug.io for more info about the project.
// Copyright (c) Nonpolynomial Labs LLC. All rights reserved.
// Licensed under the BSD 3-Clause license. See LICENSE file in the project root for full license information.
// </copyright>

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Buttplug.Core;
using Buttplug.Core.Messages;
using FluentAssertions;
using NUnit.Framework;

namespace Buttplug.Client.Test
{
    [TestFixture]
    public class ButtplugWebsocketConnectorTests
    {
        [Test]
        public async Task TestFragmentedAndLargeUtf8MessagesAreReassembled()
        {
            var longDescription = new string('x', 3000) + " Lövënsé 🚀";
            var deviceListJson =
                "[{\"DeviceList\":{\"Id\":1,\"Devices\":{\"0\":{\"DeviceIndex\":0,\"DeviceName\":\"Lövënsé 🚀\",\"DeviceMessageTimingGap\":50,\"DeviceFeatures\":{\"0\":{\"FeatureIndex\":0,\"FeatureDescription\":\"" +
                longDescription +
                "\",\"Output\":{\"Vibrate\":{\"Value\":[0,20]}}}}}}}}]";

            await using var server = new LoopbackWebSocketServer(async (ws, ct) =>
            {
                await ReadTextMessageAsync(ws, ct);

                // Send the >3KB UTF-8 JSON across multiple small WebSocket frames
                var bytes = Encoding.UTF8.GetBytes(deviceListJson);
                const int chunkSize = 512;
                for (var offset = 0; offset < bytes.Length; offset += chunkSize)
                {
                    var count = Math.Min(chunkSize, bytes.Length - offset);
                    var endOfMessage = offset + count >= bytes.Length;
                    await ws.SendAsync(new ArraySegment<byte>(bytes, offset, count), WebSocketMessageType.Text, endOfMessage, ct);
                }
            });

            var connector = new ButtplugWebsocketConnector(server.Uri);
            await connector.ConnectAsync();
            try
            {
                var response = await connector.SendAsync(new RequestDeviceList(), CancellationToken.None);
                var deviceList = response.Should().BeOfType<DeviceList>().Subject;
                var device = deviceList.GetDevice(0);
                device.Should().NotBeNull();
                device.DeviceName.Should().Be("Lövënsé 🚀");
                device.GetFeature(0).FeatureDescription.Should().Be(longDescription);
            }
            finally
            {
                await connector.DisconnectAsync();
            }
        }

        [Test]
        public async Task TestConcurrentSendsDoNotThrow()
        {
            var parser = new ButtplugJsonMessageParser();

            await using var server = new LoopbackWebSocketServer(async (ws, ct) =>
            {
                while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
                {
                    var text = await ReadTextMessageAsync(ws, ct);
                    if (text == null)
                    {
                        break;
                    }

                    foreach (var msg in parser.Deserialize(text))
                    {
                        var ok = parser.Serialize(new Ok(msg.Id));
                        await ws.SendAsync(new ArraySegment<byte>(Encoding.UTF8.GetBytes(ok)), WebSocketMessageType.Text, true, ct);
                    }
                }
            });

            var connector = new ButtplugWebsocketConnector(server.Uri);
            await connector.ConnectAsync();
            try
            {
                var tasks = Enumerable.Range(0, 20)
                    .Select(_ => connector.SendAsync(new Ping(), CancellationToken.None))
                    .ToArray();

                var results = await Task.WhenAll(tasks);
                results.Should().HaveCount(20);
                results.Should().AllBeOfType<Ok>();
            }
            finally
            {
                await connector.DisconnectAsync();
            }
        }

        [Test]
        public async Task TestFailedConnectDoesNotBlockSubsequentConnect()
        {
            // Reserve an unused port so the first connect fails cleanly
            var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            var port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();

            var connector = new ButtplugWebsocketConnector(new Uri($"ws://127.0.0.1:{port}/"));

            Func<Task> failedConnect = async () => await connector.ConnectAsync();
            await failedConnect.Should().ThrowAsync<ButtplugClientConnectorException>();
            connector.Connected.Should().BeFalse();

            // Now start a server on that port and verify the connector can connect without throwing "already connected"
            await using var server = new LoopbackWebSocketServer(async (ws, ct) =>
            {
                await ReadTextMessageAsync(ws, ct);
            }, port);

            await connector.ConnectAsync();
            connector.Connected.Should().BeTrue();
            await connector.DisconnectAsync();
        }

        [Test]
        public async Task TestDisconnectWithBlockingSyncContextDoesNotDeadlock()
        {
            await using var server = new LoopbackWebSocketServer(async (ws, ct) =>
            {
                await ReadTextMessageAsync(ws, ct);
            });

            var prevCtx = SynchronizationContext.Current;
            var blockingCtx = new BlockingSendSynchronizationContext();
            SynchronizationContext.SetSynchronizationContext(blockingCtx);
            ButtplugWebsocketConnector connector;
            try
            {
                connector = new ButtplugWebsocketConnector(server.Uri);
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(prevCtx);
            }

            await connector.ConnectAsync();

            var disconnectTask = connector.DisconnectAsync();
            var completed = await Task.WhenAny(disconnectTask, Task.Delay(TimeSpan.FromSeconds(5)));
            completed.Should().Be(disconnectTask, "DisconnectAsync must not deadlock when SynchronizationContext.Send would block");
            await disconnectTask;
        }

        [Test]
        public async Task TestRapidReconnectDoesNotDisposeReplacementSocket()
        {
            var parser = new ButtplugJsonMessageParser();

            await using var server = new LoopbackWebSocketServer(async (ws, ct) =>
            {
                while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
                {
                    var text = await ReadTextMessageAsync(ws, ct);
                    if (text == null)
                    {
                        break;
                    }

                    foreach (var msg in parser.Deserialize(text))
                    {
                        var ok = parser.Serialize(new Ok(msg.Id));
                        await ws.SendAsync(new ArraySegment<byte>(Encoding.UTF8.GetBytes(ok)), WebSocketMessageType.Text, true, ct);
                    }
                }
            }, acceptMultiple: true);

            var connector = new ButtplugWebsocketConnector(server.Uri);

            for (var i = 0; i < 5; i++)
            {
                await connector.ConnectAsync();
                var resp = await connector.SendAsync(new Ping(), CancellationToken.None);
                resp.Should().BeOfType<Ok>();
                await connector.DisconnectAsync();
            }

            // Final reconnect and verify the socket remains healthy
            await connector.ConnectAsync();
            try
            {
                var finalResp = await connector.SendAsync(new Ping(), CancellationToken.None);
                finalResp.Should().BeOfType<Ok>();
                connector.Connected.Should().BeTrue();
            }
            finally
            {
                await connector.DisconnectAsync();
            }
        }

        [Test]
        public async Task TestQueuedSendRejectsWhenConnectionChanges()
        {
            var parser = new ButtplugJsonMessageParser();
            var connectionIndex = 0;
            var messagesReceivedOnSecondConnection = new List<string>();

            await using var server = new LoopbackWebSocketServer(async (ws, ct) =>
            {
                var connId = Interlocked.Increment(ref connectionIndex);
                while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
                {
                    var text = await ReadTextMessageAsync(ws, ct);
                    if (text == null)
                    {
                        break;
                    }

                    if (connId == 2)
                    {
                        messagesReceivedOnSecondConnection.Add(text);
                    }

                    foreach (var msg in parser.Deserialize(text))
                    {
                        var ok = parser.Serialize(new Ok(msg.Id));
                        await ws.SendAsync(new ArraySegment<byte>(Encoding.UTF8.GetBytes(ok)), WebSocketMessageType.Text, true, ct);
                    }
                }
            }, acceptMultiple: true);

            var connector = new ButtplugWebsocketConnector(server.Uri);
            await connector.ConnectAsync();

            // Hold _sendLock so the queued SendAsync waits across disconnect + reconnect
            await connector._sendLock.WaitAsync();
            Task<ButtplugMessage> staleSendTask;
            try
            {
                staleSendTask = connector.SendAsync(OutputCmd.Create(0, 0, OutputType.Vibrate, 10), CancellationToken.None);

                // Disconnect and reconnect on the same connector while staleSendTask is queued
                await connector.DisconnectAsync();
                await connector.ConnectAsync();
            }
            finally
            {
                connector._sendLock.Release();
            }

            Func<Task> awaitStale = async () => await staleSendTask;
            await awaitStale.Should().ThrowAsync<ButtplugClientConnectorException>()
                .WithMessage("*Connection changed*");

            // Confirm the replacement connection works and never received the stale OutputCmd
            var pingResp = await connector.SendAsync(new Ping(), CancellationToken.None);
            pingResp.Should().BeOfType<Ok>();
            messagesReceivedOnSecondConnection.Should().NotContain(m => m.Contains("OutputCmd"));

            await connector.DisconnectAsync();
        }

        [Test]
        public async Task TestDelayedDisconnectNotificationDoesNotFireAfterSameInstanceReconnect()
        {
            var parser = new ButtplugJsonMessageParser();

            await using var server = new LoopbackWebSocketServer(async (ws, ct) =>
            {
                while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
                {
                    var text = await ReadTextMessageAsync(ws, ct);
                    if (text == null)
                    {
                        break;
                    }

                    foreach (var msg in parser.Deserialize(text))
                    {
                        var ok = parser.Serialize(new Ok(msg.Id));
                        await ws.SendAsync(new ArraySegment<byte>(Encoding.UTF8.GetBytes(ok)), WebSocketMessageType.Text, true, ct);
                    }
                }
            }, acceptMultiple: true);

            var prevCtx = SynchronizationContext.Current;
            var queuedCtx = new QueuedPostSynchronizationContext();
            SynchronizationContext.SetSynchronizationContext(queuedCtx);
            ButtplugWebsocketConnector connector;
            try
            {
                connector = new ButtplugWebsocketConnector(server.Uri);
            }
            finally
            {
                SynchronizationContext.SetSynchronizationContext(prevCtx);
            }

            var disconnectedCount = 0;
            connector.Disconnected += (sender, args) => disconnectedCount++;

            await connector.ConnectAsync();
            await connector.DisconnectAsync();

            // Reconnect BEFORE flushing the posted Disconnected callback from generation 1
            await connector.ConnectAsync();
            queuedCtx.Flush();

            disconnectedCount.Should().Be(0, "stale Disconnected callback from generation 1 must be ignored after generation 2 connects");
            connector.Connected.Should().BeTrue();

            await connector.DisconnectAsync();
            queuedCtx.Flush();
            disconnectedCount.Should().Be(1);
        }

        private static async Task<string> ReadTextMessageAsync(WebSocket ws, CancellationToken ct)
        {
            var buffer = new byte[4096];
            using var ms = new MemoryStream();
            while (ws.State == WebSocketState.Open && !ct.IsCancellationRequested)
            {
                var result = await ws.ReceiveAsync(new ArraySegment<byte>(buffer), ct);
                if (result.MessageType == WebSocketMessageType.Close)
                {
                    if (ws.State == WebSocketState.CloseReceived)
                    {
                        await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "Closing", CancellationToken.None);
                    }
                    return null;
                }

                ms.Write(buffer, 0, result.Count);
                if (result.EndOfMessage)
                {
                    return Encoding.UTF8.GetString(ms.ToArray());
                }
            }

            return null;
        }

        private sealed class BlockingSendSynchronizationContext : SynchronizationContext
        {
            public override void Send(SendOrPostCallback d, object state)
            {
                throw new InvalidOperationException("Synchronous Send on SynchronizationContext can deadlock UI/Unity threads.");
            }

            public override void Post(SendOrPostCallback d, object state)
            {
                ThreadPool.QueueUserWorkItem(_ => d(state));
            }
        }

        private sealed class QueuedPostSynchronizationContext : SynchronizationContext
        {
            private readonly Queue<Action> _queue = new Queue<Action>();

            public override void Post(SendOrPostCallback d, object state)
            {
                lock (_queue)
                {
                    _queue.Enqueue(() => d(state));
                }
            }

            public void Flush()
            {
                while (true)
                {
                    Action next;
                    lock (_queue)
                    {
                        if (_queue.Count == 0)
                        {
                            return;
                        }
                        next = _queue.Dequeue();
                    }

                    next();
                }
            }
        }

        private sealed class LoopbackWebSocketServer : IAsyncDisposable
        {
            private readonly TcpListener _listener;
            private readonly CancellationTokenSource _cts = new CancellationTokenSource();
            private readonly Task _acceptTask;

            public Uri Uri { get; }

            public LoopbackWebSocketServer(Func<WebSocket, CancellationToken, Task> handler, int port = 0, bool acceptMultiple = false)
            {
                _listener = new TcpListener(IPAddress.Loopback, port);
                _listener.Start();
                var boundPort = ((IPEndPoint)_listener.LocalEndpoint).Port;
                Uri = new Uri($"ws://127.0.0.1:{boundPort}/");
                _acceptTask = Task.Run(() => AcceptLoopAsync(handler, acceptMultiple, _cts.Token));
            }

            private async Task AcceptLoopAsync(Func<WebSocket, CancellationToken, Task> handler, bool acceptMultiple, CancellationToken ct)
            {
                try
                {
                    do
                    {
                        using var tcpClient = await _listener.AcceptTcpClientAsync(ct);
                        using var stream = tcpClient.GetStream();
                        await PerformWebSocketHandshakeAsync(stream, ct);
                        using var ws = WebSocket.CreateFromStream(stream, isServer: true, subProtocol: null, keepAliveInterval: TimeSpan.FromMinutes(1));
                        await handler(ws, ct);
                    }
                    while (acceptMultiple && !ct.IsCancellationRequested);
                }
                catch (OperationCanceledException)
                {
                }
                catch (ObjectDisposedException)
                {
                }
                catch (WebSocketException)
                {
                }
                catch (IOException)
                {
                }
            }

            private static async Task PerformWebSocketHandshakeAsync(NetworkStream stream, CancellationToken ct)
            {
                var buffer = new byte[4096];
                var totalRead = 0;
                string request;
                while (true)
                {
                    var read = await stream.ReadAsync(buffer, totalRead, buffer.Length - totalRead, ct);
                    if (read == 0)
                    {
                        throw new IOException("Connection closed during WebSocket handshake.");
                    }

                    totalRead += read;
                    request = Encoding.ASCII.GetString(buffer, 0, totalRead);
                    if (request.Contains("\r\n\r\n"))
                    {
                        break;
                    }
                }

                var keyLine = request.Split(new[] { "\r\n" }, StringSplitOptions.None)
                    .First(line => line.StartsWith("Sec-WebSocket-Key:", StringComparison.OrdinalIgnoreCase));
                var key = keyLine.Substring("Sec-WebSocket-Key:".Length).Trim();

                using var sha1 = SHA1.Create();
                var acceptKey = Convert.ToBase64String(
                    sha1.ComputeHash(Encoding.ASCII.GetBytes(key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));

                var response =
                    "HTTP/1.1 101 Switching Protocols\r\n" +
                    "Connection: Upgrade\r\n" +
                    "Upgrade: websocket\r\n" +
                    $"Sec-WebSocket-Accept: {acceptKey}\r\n\r\n";

                var responseBytes = Encoding.ASCII.GetBytes(response);
                await stream.WriteAsync(responseBytes, 0, responseBytes.Length, ct);
            }

            public async ValueTask DisposeAsync()
            {
                _cts.Cancel();
                _listener.Stop();
                try
                {
                    await _acceptTask;
                }
                catch
                {
                }
                _cts.Dispose();
            }
        }
    }
}
