// <copyright file="ButtplugClient.cs" company="Nonpolynomial Labs LLC">
// Buttplug C# Source Code File - Visit https://buttplug.io for more info about the project.
// Copyright (c) Nonpolynomial Labs LLC. All rights reserved.
// Licensed under the BSD 3-Clause license. See LICENSE file in the project root for full license information.
// </copyright>

using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Buttplug.Core;
using Buttplug.Core.Messages;

namespace Buttplug.Client
{
    /// <summary>
    /// Main client class for connecting to Buttplug servers and managing devices.
    /// </summary>
    public class ButtplugClient :
#if NETSTANDARD2_1_OR_GREATER
        IDisposable, IAsyncDisposable
#else
        IDisposable
#endif
    {
        /// <summary>
        /// Name of the client, used for server UI/permissions.
        /// </summary>
        public string Name { get; }

        /// <summary>
        /// Event fired on Buttplug device added, either after connect or while scanning for devices.
        /// </summary>
        public event EventHandler<DeviceAddedEventArgs> DeviceAdded;

        /// <summary>
        /// Event fired on Buttplug device removed. Can fire at any time after device connection.
        /// </summary>
        public event EventHandler<DeviceRemovedEventArgs> DeviceRemoved;

        /// <summary>
        /// Fires when an error that was not provoked by a client action is received from the server,
        /// such as a device exception, message parsing error, etc... Server may possibly disconnect
        /// after this event fires.
        /// </summary>
        public event EventHandler<ButtplugExceptionEventArgs> ErrorReceived;

        /// <summary>
        /// Event fired when the server has finished scanning for devices.
        /// </summary>
        public event EventHandler ScanningFinished;

        /// <summary>
        /// Event fired when a server ping timeout has occurred.
        /// </summary>
        public event EventHandler PingTimeout;

        /// <summary>
        /// Event fired when a server disconnect has occurred.
        /// </summary>
        public event EventHandler ServerDisconnect;

        /// <summary>
        /// Event fired when an InputReading is received (for subscribed sensors).
        /// </summary>
        public event EventHandler<InputReadingEventArgs> InputReadingReceived;

        /// <summary>
        /// Gets list of devices currently connected to the server.
        /// </summary>
        public ButtplugClientDevice[] Devices => Volatile.Read(ref _session)?.GetDevices() ?? Array.Empty<ButtplugClientDevice>();

        /// <summary>
        /// Gets a value indicating whether the client is connected to a server.
        /// </summary>
        public bool Connected => Volatile.Read(ref _session)?.Connector.Connected == true;

        /// <summary>
        /// Ping timer.
        /// </summary>
        protected Timer _pingTimer;

        internal ButtplugClientMessageHandler _handler => Volatile.Read(ref _session)?.Handler;

        /// <summary>
        /// Active connection session, uniquely identifying each connect/disconnect lifecycle
        /// even when the same connector instance is reused.
        /// </summary>
        private ConnectionSession _session;

        /// <summary>
        /// Initializes a new instance of the <see cref="ButtplugClient"/> class.
        /// </summary>
        /// <param name="clientName">The name of the client (used by the server for UI and permissions).</param>
        public ButtplugClient(string clientName)
        {
            Name = clientName;
        }

        /// <summary>
        /// Connects to a Buttplug server using the provided connector.
        /// </summary>
        /// <remarks>
        /// A connector instance must not be shared across multiple <see cref="ButtplugClient"/> instances
        /// with overlapping connection or handshake lifetimes.
        /// </remarks>
        /// <param name="connector">The connector to use for communication.</param>
        /// <param name="token">Cancellation token.</param>
        public async Task ConnectAsync(IButtplugClientConnector connector, CancellationToken token = default)
        {
            if (Connected)
            {
                throw new ButtplugHandshakeException("Client already connected to a server.");
            }
            ButtplugUtils.ArgumentNotNull(connector, nameof(connector));

            // Reset client internals
            var handler = new ButtplugClientMessageHandler(connector);
            var session = new ConnectionSession(this, connector, handler);
            var previousSession = Interlocked.Exchange(ref _session, session);
            previousSession?.DetachAll();
            session.Attach();

            try
            {
                await session.Connector.ConnectAsync(token).ConfigureAwait(false);
                if (!IsCurrentSession(session))
                {
                    throw new ButtplugClientConnectorException("Connection attempt was interrupted.");
                }

                var res = await session.Handler.SendMessageAsync(new RequestServerInfo(Name), token).ConfigureAwait(false);
                if (!IsCurrentSession(session))
                {
                    throw new ButtplugClientConnectorException("Connection attempt was interrupted.");
                }

                switch (res)
                {
                    case ServerInfo si:
                        if (si.ProtocolVersionMajor < ButtplugConsts.ProtocolVersionMajor)
                        {
                            throw new ButtplugHandshakeException(
                                $"Buttplug Server's protocol version ({si.ProtocolVersionMajor}.{si.ProtocolVersionMinor}) is less than the client's ({ButtplugConsts.ProtocolVersionMajor}.{ButtplugConsts.ProtocolVersionMinor}). A newer server is required.",
                                res.Id);
                        }

                        if (si.MaxPingTime > 0 && IsCurrentSession(session))
                        {
                            session.StartPingTimer(OnPingTimer, Convert.ToInt32(Math.Round(si.MaxPingTime / 2.0, 0)));
                        }

                        // Get full device list and populate internal list
                        await RequestDeviceListAsync(session, token).ConfigureAwait(false);
                        if (!IsCurrentSession(session))
                        {
                            throw new ButtplugClientConnectorException("Connection attempt was interrupted.");
                        }
                        break;

                    case Error e:
                        throw ButtplugException.FromError(e);

                    default:
                        throw new ButtplugHandshakeException($"Unrecognized message {res.Name} during handshake", res.Id);
                }
            }
            catch
            {
                await CleanupFailedConnectionAsync(session).ConfigureAwait(false);
                throw;
            }
        }

        private async Task CleanupFailedConnectionAsync(ConnectionSession session)
        {
            var owned = Interlocked.CompareExchange(ref _session, null, session) == session;
            session.StopPingTimer();
            session.DetachAll();

            var currentSession = Volatile.Read(ref _session);
            var connectorOwnedByReplacement = currentSession != null && ReferenceEquals(currentSession.Connector, session.Connector);
            if ((owned || !connectorOwnedByReplacement) && session.Connector.Connected)
            {
                try
                {
                    await session.Connector.DisconnectAsync().ConfigureAwait(false);
                }
                catch
                {
                }
            }
        }

        /// <summary>
        /// Disconnects from the server.
        /// </summary>
        public Task DisconnectAsync()
        {
            var session = Volatile.Read(ref _session);
            return DisconnectSessionAsync(session);
        }

        private async Task DisconnectSessionAsync(ConnectionSession session)
        {
            if (session == null)
            {
                return;
            }

            session.StopPingTimer();

            if (!session.Connector.Connected)
            {
                session.DetachAll();
                Interlocked.CompareExchange(ref _session, null, session);
                return;
            }

            if (!IsCurrentSession(session))
            {
                session.DetachAll();
                return;
            }

            try
            {
                using (var cts = new CancellationTokenSource(TimeSpan.FromSeconds(1)))
                {
                    await session.Handler.SendMessageExpectOk(new Disconnect(), cts.Token).ConfigureAwait(false);
                }
            }
            catch
            {
                // Older v4.0 servers may not support Disconnect or the transport may already be closing.
            }

            session.DetachMessageHandlers();
            try
            {
                if (IsCurrentSession(session) && session.Connector.Connected)
                {
                    await session.Connector.DisconnectAsync().ConfigureAwait(false);
                }
            }
            finally
            {
                session.DetachDisconnectedHandler();
            }

            CompleteDisconnect(session, this, EventArgs.Empty);
        }

        private bool IsCurrentSession(ConnectionSession session)
        {
            return session != null && ReferenceEquals(session, Volatile.Read(ref _session));
        }

        private ConnectionSession GetConnectedSession()
        {
            var session = Volatile.Read(ref _session);
            if (session == null || !session.Connector.Connected)
            {
                throw new ButtplugClientConnectorException("Client not connected.");
            }

            return session;
        }

        /// <summary>
        /// Requests the device list from the server and updates internal state.
        /// This also handles device added/removed events by diffing against the previous list.
        /// </summary>
        /// <param name="session">The session owning this request.</param>
        /// <param name="token">Cancellation token.</param>
        private async Task RequestDeviceListAsync(ConnectionSession session, CancellationToken token = default)
        {
            if (!IsCurrentSession(session))
            {
                return;
            }

            var resp = await session.Handler.SendMessageAsync(new RequestDeviceList(), token).ConfigureAwait(false);
            if (!IsCurrentSession(session))
            {
                return;
            }

            if (resp is DeviceList list)
            {
                ProcessDeviceList(session, list);
            }
            else if (resp is Error errResp)
            {
                throw ButtplugException.FromError(errResp);
            }
            else
            {
                throw new ButtplugMessageException("Received unknown response to DeviceList query");
            }
        }

        /// <summary>
        /// Processes a DeviceList message, adding new devices and removing ones that are no longer present.
        /// </summary>
        /// <param name="session">The session owning this device list update.</param>
        /// <param name="list">The device list from the server.</param>
        private void ProcessDeviceList(ConnectionSession session, DeviceList list)
        {
            if (!IsCurrentSession(session))
            {
                return;
            }

            // Build a set of device indices from the incoming list
            var incomingDeviceIndices = new HashSet<uint>();
            foreach (var deviceInfo in list.GetAllDevices())
            {
                incomingDeviceIndices.Add(deviceInfo.DeviceIndex);

                if (!session.Devices.ContainsKey(deviceInfo.DeviceIndex))
                {
                    // New device - add it
                    var device = new ButtplugClientDevice(session.Handler, deviceInfo);
                    session.Devices[deviceInfo.DeviceIndex] = device;
                    if (IsCurrentSession(session))
                    {
                        DeviceAdded?.Invoke(this, new DeviceAddedEventArgs(device));
                    }
                }
            }

            // Find devices that were removed (in our list but not in incoming list)
            var removedIndices = session.Devices.Keys.Where(idx => !incomingDeviceIndices.Contains(idx)).ToList();
            foreach (var index in removedIndices)
            {
                if (session.Devices.TryRemove(index, out var removedDevice) && IsCurrentSession(session))
                {
                    DeviceRemoved?.Invoke(this, new DeviceRemovedEventArgs(removedDevice));
                }
            }
        }

        /// <summary>
        /// Instructs the server to start scanning for devices. New devices will be raised as
        /// <see cref="DeviceAdded"/> events. When scanning completes, a <see cref="ScanningFinished"/>
        /// event will be triggered.
        /// </summary>
        /// <param name="token">Cancellation token.</param>
        public async Task StartScanningAsync(CancellationToken token = default)
        {
            var session = GetConnectedSession();
            await session.Handler.SendMessageExpectOk(new StartScanning(), token).ConfigureAwait(false);
        }

        /// <summary>
        /// Instructs the server to stop scanning for devices. If scanning was in progress, a
        /// <see cref="ScanningFinished"/> event will be sent when the server has stopped scanning.
        /// </summary>
        /// <param name="token">Cancellation token.</param>
        public async Task StopScanningAsync(CancellationToken token = default)
        {
            var session = GetConnectedSession();
            await session.Handler.SendMessageExpectOk(new StopScanning(), token).ConfigureAwait(false);
        }

        /// <summary>
        /// Instructs the server to send stop command to all connected devices.
        /// </summary>
        /// <param name="token">Cancellation token.</param>
        public Task StopAllDevicesAsync(CancellationToken token = default)
        {
            return StopAllDevicesAsync(null, null, token);
        }

        /// <summary>
        /// Instructs the server to send stop command to all connected devices, optionally scoping to inputs and/or outputs.
        /// </summary>
        /// <param name="inputs">If true, stop all input subscriptions; if null, server default applies.</param>
        /// <param name="outputs">If true, stop all outputs; if null, server default applies.</param>
        /// <param name="token">Cancellation token.</param>
        public async Task StopAllDevicesAsync(bool? inputs, bool? outputs, CancellationToken token = default)
        {
            var session = GetConnectedSession();
            await session.Handler.SendMessageExpectOk(new StopCmd(inputs: inputs, outputs: outputs), token).ConfigureAwait(false);
        }

        private void ConnectorErrorHandler(ConnectionSession session, ButtplugExceptionEventArgs exception)
        {
            if (!IsCurrentSession(session))
            {
                return;
            }

            ErrorReceived?.Invoke(this, exception);
        }

        private void ConnectorDisconnectedHandler(ConnectionSession session, object sender, EventArgs eventArgs)
        {
            CompleteDisconnect(session, sender, eventArgs);
        }

        private void CompleteDisconnect(ConnectionSession session, object sender, EventArgs eventArgs)
        {
            if (Interlocked.CompareExchange(ref _session, null, session) != session)
            {
                return;
            }

            session.StopPingTimer();
            session.DetachAll();
            if (session.TryMarkDisconnectRaised())
            {
                ServerDisconnect?.Invoke(sender, eventArgs);
            }
        }

        /// <summary>
        /// Message Received event handler. Either tries to match incoming messages as replies to
        /// messages we've sent, or fires an event related to an incoming event, like device
        /// list updates, scanning finished, input readings, etc.
        /// </summary>
        private async void MessageReceivedHandler(ConnectionSession session, MessageReceivedEventArgs args)
        {
            if (!IsCurrentSession(session))
            {
                return;
            }

            try
            {
                var msg = args.Message;

                switch (msg)
                {
                    case DeviceList deviceList:
                        // Server sent a device list - process additions and removals
                        ProcessDeviceList(session, deviceList);
                        break;

                    case ScanningFinished _:
                        // Request updated device list when scanning finishes
                        try
                        {
                            await RequestDeviceListAsync(session).ConfigureAwait(false);
                        }
                        catch (Exception e)
                        {
                            if (!IsCurrentSession(session))
                            {
                                return;
                            }

                            ErrorReceived?.Invoke(this,
                                new ButtplugExceptionEventArgs(
                                    new ButtplugMessageException($"Failed to get device list after scanning: {e.Message}")));
                        }

                        if (!IsCurrentSession(session))
                        {
                            return;
                        }

                        ScanningFinished?.Invoke(this, EventArgs.Empty);
                        break;

                    case InputReading reading:
                        // Input reading from a subscribed sensor
                        InputReadingReceived?.Invoke(this, new InputReadingEventArgs(reading));
                        break;

                    case Error e:
                        // This will both log the error and fire it from our ErrorReceived event handler.
                        ErrorReceived?.Invoke(this, new ButtplugExceptionEventArgs(ButtplugException.FromError(e)));

                        if (e.ErrorCode == Error.ErrorClass.ERROR_PING)
                        {
                            if (IsCurrentSession(session))
                            {
                                PingTimeout?.Invoke(this, EventArgs.Empty);
                            }

                            await DisconnectSessionAsync(session).ConfigureAwait(false);
                        }
                        break;

                    default:
                        ErrorReceived?.Invoke(this,
                            new ButtplugExceptionEventArgs(
                                new ButtplugMessageException(
                                    $"Got unhandled message: {msg}",
                                    msg.Id)));
                        break;
                }
            }
            catch (Exception e)
            {
                if (!IsCurrentSession(session))
                {
                    return;
                }

                ErrorReceived?.Invoke(this, new ButtplugExceptionEventArgs(
                    new ButtplugMessageException($"Unhandled exception while processing incoming message: {e.Message}", ButtplugConsts.SystemMsgId, e)));
            }
        }

        /// <summary>
        /// Manages the ping timer, sending pings at a rate faster than requested by the server.
        /// If the ping timer handler does not run, it means the event loop is blocked, and the server
        /// will stop all devices and disconnect.
        /// </summary>
        private async void OnPingTimer(object state)
        {
            if (!(state is ConnectionSession session) || !IsCurrentSession(session))
            {
                return;
            }

            try
            {
                await session.Handler.SendMessageExpectOk(new Ping()).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                if (!IsCurrentSession(session))
                {
                    return;
                }

                ErrorReceived?.Invoke(this, new ButtplugExceptionEventArgs(
                    new ButtplugPingException("Exception thrown during ping update", ButtplugConsts.SystemMsgId, e)));

                try
                {
                    // If SendMessageAsync throws, we're probably already disconnected, but just make sure.
                    await DisconnectSessionAsync(session).ConfigureAwait(false);
                }
                catch
                {
                }
            }
        }

        private sealed class ConnectionSession
        {
            private readonly EventHandler _disconnectedHandler;
            private readonly EventHandler<ButtplugExceptionEventArgs> _errorHandler;
            private readonly EventHandler<MessageReceivedEventArgs> _messageHandler;
            private readonly object _timerLock = new object();
            private Timer _pingTimer;
            private bool _closed;
            private int _messageHandlersAttached;
            private int _disconnectedHandlerAttached;
            private int _disconnectRaised;

            public IButtplugClientConnector Connector { get; }

            public ButtplugClientMessageHandler Handler { get; }

            public ConcurrentDictionary<uint, ButtplugClientDevice> Devices { get; } =
                new ConcurrentDictionary<uint, ButtplugClientDevice>();

            public ButtplugClientDevice[] GetDevices()
            {
                return Devices.Values.ToArray();
            }

            public ConnectionSession(ButtplugClient client, IButtplugClientConnector connector, ButtplugClientMessageHandler handler)
            {
                Connector = connector;
                Handler = handler;
                _disconnectedHandler = (sender, args) => client.ConnectorDisconnectedHandler(this, sender, args);
                _errorHandler = (sender, args) => client.ConnectorErrorHandler(this, args);
                _messageHandler = (sender, args) => client.MessageReceivedHandler(this, args);
            }

            public void Attach()
            {
                if (Interlocked.CompareExchange(ref _messageHandlersAttached, 1, 0) == 0)
                {
                    Connector.InvalidMessageReceived += _errorHandler;
                    Connector.MessageReceived += _messageHandler;
                }

                if (Interlocked.CompareExchange(ref _disconnectedHandlerAttached, 1, 0) == 0)
                {
                    Connector.Disconnected += _disconnectedHandler;
                }
            }

            public void DetachMessageHandlers()
            {
                if (Interlocked.Exchange(ref _messageHandlersAttached, 0) == 1)
                {
                    Connector.MessageReceived -= _messageHandler;
                    Connector.InvalidMessageReceived -= _errorHandler;
                }
            }

            public void DetachDisconnectedHandler()
            {
                if (Interlocked.Exchange(ref _disconnectedHandlerAttached, 0) == 1)
                {
                    Connector.Disconnected -= _disconnectedHandler;
                }
            }

            public void DetachAll()
            {
                StopPingTimer();
                DetachMessageHandlers();
                DetachDisconnectedHandler();
            }

            public void StartPingTimer(TimerCallback callback, int periodMs)
            {
                lock (_timerLock)
                {
                    if (_closed)
                    {
                        return;
                    }

                    _pingTimer?.Dispose();
                    _pingTimer = new Timer(callback, this, 0, periodMs);
                }
            }

            public void StopPingTimer()
            {
                lock (_timerLock)
                {
                    _closed = true;
                    _pingTimer?.Dispose();
                    _pingTimer = null;
                }
            }

            public bool TryMarkDisconnectRaised()
            {
                return Interlocked.Exchange(ref _disconnectRaised, 1) == 0;
            }
        }

        protected virtual void Dispose(bool disposing)
        {
            if (disposing)
            {
                DisconnectAsync().GetAwaiter().GetResult();
            }
        }

        /// <summary>
        /// Finalizes an instance of the <see cref="ButtplugClient"/> class, closing the connector if
        /// it is still open.
        /// </summary>
        public void Dispose()
        {
            Dispose(disposing: true);
            GC.SuppressFinalize(this);
        }

#if NETSTANDARD2_1_OR_GREATER
        public async ValueTask DisposeAsync()
        {
            await DisconnectAsync().ConfigureAwait(false);
            GC.SuppressFinalize(this);
        }
#endif
    }

    /// <summary>
    /// Event arguments for device added events.
    /// </summary>
    public class DeviceAddedEventArgs : EventArgs
    {
        /// <summary>
        /// The device that was added.
        /// </summary>
        public ButtplugClientDevice Device { get; }

        public DeviceAddedEventArgs(ButtplugClientDevice device)
        {
            Device = device;
        }
    }

    /// <summary>
    /// Event arguments for device removed events.
    /// </summary>
    public class DeviceRemovedEventArgs : EventArgs
    {
        /// <summary>
        /// The device that was removed.
        /// </summary>
        public ButtplugClientDevice Device { get; }

        public DeviceRemovedEventArgs(ButtplugClientDevice device)
        {
            Device = device;
        }
    }

    /// <summary>
    /// Event arguments for input reading events.
    /// </summary>
    public class InputReadingEventArgs : EventArgs
    {
        /// <summary>
        /// The input reading received.
        /// </summary>
        public InputReading Reading { get; }

        /// <summary>
        /// The device index this reading is from.
        /// </summary>
        public uint DeviceIndex => Reading.DeviceIndex;

        /// <summary>
        /// The feature index this reading is from.
        /// </summary>
        public uint FeatureIndex => Reading.FeatureIndex;

        public InputReadingEventArgs(InputReading reading)
        {
            Reading = reading;
        }
    }
}
