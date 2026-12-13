using Buttplug.Core;
using System;
using System.IO;
using System.Net.WebSockets;
using Buttplug.Core.Messages;
using System.Diagnostics;
using System.Text;
using System.Threading.Tasks;
using System.Threading;

namespace Buttplug.Client
{
    public class ButtplugWebsocketConnector : ButtplugRemoteJSONConnector, IButtplugClientConnector
    {
        /// <summary>
        /// Websocket access object.
        /// </summary>
        private ClientWebSocket _wsClient;
        public bool Connected => _wsClient?.State == WebSocketState.Open;

        public event EventHandler Disconnected;

        /// <summary>
        /// Used for dispatching events to the owning application context.
        /// </summary>
        private readonly SynchronizationContext _owningDispatcher = SynchronizationContext.Current;

        internal readonly SemaphoreSlim _sendLock = new SemaphoreSlim(1, 1);

        private readonly SemaphoreSlim _lifecycleLock = new SemaphoreSlim(1, 1);

        private long _connectionGeneration;

        private readonly Uri _uri;

        private Task _readTask;

        private CancellationTokenSource _readLoopCancellationToken;

        /// <summary>
        /// Initializes a new instance of the <see cref="ButtplugWebsocketConnector"/> class.
        /// </summary>
        /// <param name="uri">
        /// The URL for the Buttplug WebSocket Server, in the form of ws://address:port or wss://address:port.
        /// </param>
        public ButtplugWebsocketConnector(Uri uri)
        {
            _uri = uri;
        }

        /// <summary>
        /// Creates the connection to the Buttplug Server and starts the receive loop.
        /// </summary>
        /// <returns>Nothing (Task used for async/await)</returns>
        public async Task ConnectAsync(CancellationToken token = default)
        {
            await _lifecycleLock.WaitAsync(token).ConfigureAwait(false);
            try
            {
                if (_wsClient != null)
                {
                    throw new ButtplugHandshakeException("Websocket connector is already connected.");
                }

                // Wait for any previous receive loop to finish winding down before starting a new one.
                if (_readTask != null)
                {
                    await _readTask.ConfigureAwait(false);
                    _readTask = null;
                }

                // Advance generation before awaiting ConnectAsync so any delayed Disconnected
                // notification from a previous session cannot fire while reconnecting.
                var generation = Interlocked.Increment(ref _connectionGeneration);

                var ws = new ClientWebSocket();
                try
                {
                    await ws.ConnectAsync(_uri, token).ConfigureAwait(false);
                }
                catch (Exception e)
                {
                    ws.Dispose();
                    throw new ButtplugClientConnectorException("Websocket Connection Exception! See Inner Exception", e);
                }

                var cts = new CancellationTokenSource();
                _readLoopCancellationToken?.Dispose();
                _readLoopCancellationToken = cts;
                _wsClient = ws;
                _readTask = Task.Run(async () => await RunClientLoop(ws, cts, generation).ConfigureAwait(false));
            }
            finally
            {
                _lifecycleLock.Release();
            }
        }

        /// <summary>
        /// Closes the WebSocket Connection.
        /// </summary>
        /// <returns>Nothing (Task used for async/await)</returns>
        public async Task DisconnectAsync(CancellationToken token = default)
        {
            var shouldRaiseDisconnected = false;
            long disconnectedGeneration = 0;

            await _lifecycleLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
            try
            {
                var ws = Interlocked.Exchange(ref _wsClient, null);
                if (ws != null)
                {
                    shouldRaiseDisconnected = true;
                    disconnectedGeneration = Volatile.Read(ref _connectionGeneration);
                    try
                    {
                        if (ws.State == WebSocketState.Open || ws.State == WebSocketState.CloseReceived)
                        {
                            using (var closeCts = new CancellationTokenSource(TimeSpan.FromSeconds(1)))
                            {
                                await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, null, closeCts.Token).ConfigureAwait(false);
                            }
                        }
                    }
                    catch (Exception e)
                    {
                        Debug.WriteLine(e);
                    }
                    finally
                    {
                        _readLoopCancellationToken?.Cancel();
                        ws.Dispose();
                    }
                }
                else
                {
                    _readLoopCancellationToken?.Cancel();
                }

                if (_readTask != null)
                {
                    await _readTask.ConfigureAwait(false);
                    _readTask = null;
                }

                _readLoopCancellationToken?.Dispose();
                _readLoopCancellationToken = null;

                if (shouldRaiseDisconnected)
                {
                    // Fail any pending replies so callers aren't left hanging on disconnect.
                    base.Dispose(true);
                }
            }
            finally
            {
                _lifecycleLock.Release();
            }

            if (shouldRaiseDisconnected)
            {
                RaiseDisconnected(disconnectedGeneration);
            }
        }

        public async Task<ButtplugMessage> SendAsync(ButtplugMessage msg, CancellationToken cancellationToken)
        {
            var ws = _wsClient;
            if (ws == null)
            {
                throw new ButtplugException("Cannot send messages while disconnected", Error.ErrorClass.ERROR_MSG);
            }

            ReturnMessage returnMsg;
            await _sendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                if (!ReferenceEquals(ws, _wsClient))
                {
                    throw new ButtplugClientConnectorException("Connection changed while waiting to send.");
                }

                returnMsg = PrepareMessage(msg, cancellationToken);
                var payload = new ArraySegment<byte>(Encoding.UTF8.GetBytes(returnMsg.Message));
                await ws.SendAsync(payload, WebSocketMessageType.Text, true, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _sendLock.Release();
            }

            return await returnMsg.Promise.ConfigureAwait(false);
        }

        private async Task RunClientLoop(ClientWebSocket ws, CancellationTokenSource cts, long generation)
        {
            var token = cts.Token;
            try
            {
                var buff = new byte[4096];
                using (var messageStream = new MemoryStream())
                {
                    while (ws.State == WebSocketState.Open && !token.IsCancellationRequested)
                    {
                        var incomingMsg = await ws.ReceiveAsync(new ArraySegment<byte>(buff), token).ConfigureAwait(false);

                        if (incomingMsg.MessageType == WebSocketMessageType.Close)
                        {
                            if (ws.State == WebSocketState.CloseReceived)
                            {
                                await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "Closing", CancellationToken.None).ConfigureAwait(false);
                            }
                            break;
                        }

                        if (incomingMsg.MessageType == WebSocketMessageType.Text)
                        {
                            messageStream.Write(buff, 0, incomingMsg.Count);
                            if (incomingMsg.EndOfMessage)
                            {
                                var msgContent = Encoding.UTF8.GetString(messageStream.GetBuffer(), 0, (int)messageStream.Length);
                                messageStream.SetLength(0);
                                ReceiveMessages(msgContent);
                            }
                        }
                    }
                }
            }
            catch (Exception e)
            {
                Debug.WriteLine(e);
            }
            finally
            {
                // Only clean up and notify if this loop still owns the active socket;
                // otherwise DisconnectAsync already took ownership and will clean up.
                if (Interlocked.CompareExchange(ref _wsClient, null, ws) == ws)
                {
                    try
                    {
                        if (ws.State == WebSocketState.Open || ws.State == WebSocketState.CloseReceived)
                        {
                            await ws.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "Closing", CancellationToken.None).ConfigureAwait(false);
                        }
                    }
                    catch (Exception e)
                    {
                        Debug.WriteLine(e);
                    }
                    finally
                    {
                        ws.Dispose();
                    }

                    // Fail any pending replies so callers aren't left hanging on disconnect.
                    base.Dispose(true);
                    RaiseDisconnected(generation);
                }
            }
        }

        private void RaiseDisconnected(long generation)
        {
            if (_owningDispatcher != null)
            {
                _owningDispatcher.Post(_ =>
                {
                    if (Volatile.Read(ref _connectionGeneration) == generation)
                    {
                        Disconnected?.Invoke(this, EventArgs.Empty);
                    }
                }, null);
            }
            else if (Volatile.Read(ref _connectionGeneration) == generation)
            {
                Disconnected?.Invoke(this, EventArgs.Empty);
            }
        }
    }
}
