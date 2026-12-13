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

        private readonly SemaphoreSlim _sendLock = new SemaphoreSlim(1, 1);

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
            if (_wsClient != null)
            {
                throw new ButtplugHandshakeException("Websocket connector is already connected.");
            }

            var ws = new ClientWebSocket();
            try
            {
                await ws.ConnectAsync(_uri, token).ConfigureAwait(false);
                _wsClient = ws;
            }
            catch (Exception e)
            {
                ws.Dispose();
                throw new ButtplugClientConnectorException("Websocket Connection Exception! See Inner Exception", e);
            }

            _readLoopCancellationToken?.Dispose();
            _readLoopCancellationToken = new CancellationTokenSource();
            _readTask = Task.Run(async () => await RunClientLoop(_readLoopCancellationToken.Token).ConfigureAwait(false));
        }

        /// <summary>
        /// Closes the WebSocket Connection.
        /// </summary>
        /// <returns>Nothing (Task used for async/await)</returns>
        public async Task DisconnectAsync(CancellationToken token = default)
        {
            _readLoopCancellationToken?.Cancel();

            var ws = Interlocked.Exchange(ref _wsClient, null);
            if (ws != null)
            {
                try
                {
                    if (ws.State == WebSocketState.Connecting || ws.State == WebSocketState.Open)
                    {
                        await ws.CloseAsync(WebSocketCloseStatus.NormalClosure, null, CancellationToken.None).ConfigureAwait(false);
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
            }

            if (_readTask != null)
            {
                await _readTask.ConfigureAwait(false);
                _readTask = null;
            }

            _readLoopCancellationToken?.Dispose();
            _readLoopCancellationToken = null;
        }

        public async Task<ButtplugMessage> SendAsync(ButtplugMessage msg, CancellationToken cancellationToken)
        {
            var ws = _wsClient;
            if (ws == null)
            {
                throw new ButtplugException("Cannot send messages while disconnected", Error.ErrorClass.ERROR_MSG);
            }

            var returnMsg = PrepareMessage(msg, cancellationToken);
            var payload = new ArraySegment<byte>(Encoding.UTF8.GetBytes(returnMsg.Message));

            await _sendLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                ws = _wsClient;
                if (ws == null)
                {
                    throw new ButtplugException("Cannot send messages while disconnected", Error.ErrorClass.ERROR_MSG);
                }

                await ws.SendAsync(payload, WebSocketMessageType.Text, true, cancellationToken).ConfigureAwait(false);
            }
            finally
            {
                _sendLock.Release();
            }

            return await returnMsg.Promise.ConfigureAwait(false);
        }

        private async Task RunClientLoop(CancellationToken token)
        {
            try
            {
                var buff = new byte[4096];
                using (var messageStream = new MemoryStream())
                {
                    while (Connected && !token.IsCancellationRequested)
                    {
                        var ws = _wsClient;
                        if (ws == null)
                        {
                            break;
                        }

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
                var ws = Interlocked.Exchange(ref _wsClient, null);
                if (ws != null)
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
                }

                // Fail any pending replies so callers aren't left hanging on disconnect.
                base.Dispose(true);

                if (_owningDispatcher != null)
                {
                    _owningDispatcher.Post(_ => Disconnected?.Invoke(this, EventArgs.Empty), null);
                }
                else
                {
                    Disconnected?.Invoke(this, EventArgs.Empty);
                }
            }
        }
    }
}
