// <copyright file="ButtplugClientDisconnectTests.cs" company="Nonpolynomial Labs LLC">
// Buttplug C# Source Code File - Visit https://buttplug.io for more info about the project.
// Copyright (c) Nonpolynomial Labs LLC. All rights reserved.
// Licensed under the BSD 3-Clause license. See LICENSE file in the project root for full license information.
// </copyright>

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Buttplug.Core;
using Buttplug.Core.Messages;
using FluentAssertions;
using NUnit.Framework;

namespace Buttplug.Client.Test
{
    [TestFixture]
    public class ButtplugClientDisconnectTests
    {
        [Test]
        public async Task TestDisconnectAsyncOnlyRaisesServerDisconnectOnce()
        {
            var client = new ButtplugClient("Test Client");
            var connector = new DisconnectEventConnector();
            var disconnectCount = 0;
            client.ServerDisconnect += (sender, args) => disconnectCount++;

            await client.ConnectAsync(connector);
            await client.DisconnectAsync();

            disconnectCount.Should().Be(1);
            connector.SentDisconnectMessage.Should().BeTrue();
        }

        [Test]
        public async Task TestDisconnectAsyncStopsPingTimer()
        {
            var client = new ButtplugClient("Test Client");
            var connector = new DisconnectEventConnector(maxPingTime: 60);
            var errors = new List<ButtplugException>();
            client.ErrorReceived += (sender, args) => errors.Add(args.Exception);

            await client.ConnectAsync(connector);
            await client.DisconnectAsync();

            // Wait longer than several ping intervals to verify the timer is stopped
            await Task.Delay(200);
            errors.Should().BeEmpty();
        }

        [Test]
        public async Task TestDisconnectAsyncDoesNotClobberReplacementConnection()
        {
            var client = new ButtplugClient("Test Client");
            var firstConnector = new ReconnectDuringDisconnectConnector();
            var secondConnector = new DisconnectEventConnector();
            var reconnectTaskSource = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var serverDisconnectCount = 0;

            client.ServerDisconnect += async (sender, args) =>
            {
                serverDisconnectCount++;
                if (serverDisconnectCount == 1)
                {
                    await client.ConnectAsync(secondConnector);
                    reconnectTaskSource.TrySetResult(true);
                }
            };

            await client.ConnectAsync(firstConnector);

            // Start DisconnectAsync; firstConnector simulates server closing before ack,
            // which fires ServerDisconnect and triggers reconnect to secondConnector before DisconnectAsync finishes.
            await client.DisconnectAsync();
            await reconnectTaskSource.Task;

            client.Connected.Should().BeTrue();
            secondConnector.Connected.Should().BeTrue();
            serverDisconnectCount.Should().Be(1);

            // Verify commands still work on the replacement connection
            await client.StopAllDevicesAsync();
            await client.DisconnectAsync();
            serverDisconnectCount.Should().Be(2);
        }

        [Test]
        public async Task TestSameConnectorInstanceReconnectDuringDisconnectDoesNotClobberNewSession()
        {
            var client = new ButtplugClient("Test Client");
            var connector = new ReconnectDuringDisconnectConnector(dropOnFirstDisconnectOnly: true);
            var reconnectTaskSource = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var serverDisconnectCount = 0;

            client.ServerDisconnect += async (sender, args) =>
            {
                serverDisconnectCount++;
                if (serverDisconnectCount == 1)
                {
                    await client.ConnectAsync(connector);
                    reconnectTaskSource.TrySetResult(true);
                }
            };

            await client.ConnectAsync(connector);

            await client.DisconnectAsync();
            await reconnectTaskSource.Task;

            client.Connected.Should().BeTrue();
            connector.Connected.Should().BeTrue();
            serverDisconnectCount.Should().Be(1);

            await client.StopAllDevicesAsync();
            await client.DisconnectAsync();
            serverDisconnectCount.Should().Be(2);
        }

        private class ReconnectDuringDisconnectConnector : DisconnectEventConnector
        {
            private readonly bool _dropOnFirstDisconnectOnly;
            private int _disconnectCount;

            public ReconnectDuringDisconnectConnector(bool dropOnFirstDisconnectOnly = false)
            {
                _dropOnFirstDisconnectOnly = dropOnFirstDisconnectOnly;
            }

            public override async Task<ButtplugMessage> SendAsync(ButtplugMessage msg, CancellationToken token = default)
            {
                if (msg is Disconnect && (!_dropOnFirstDisconnectOnly || Interlocked.Increment(ref _disconnectCount) == 1))
                {
                    // Simulate server dropping connection before acking Disconnect
                    await DisconnectAsync(token);
                    await Task.Delay(25, CancellationToken.None);
                    throw new ButtplugClientConnectorException("Server closed connection.");
                }

                return await base.SendAsync(msg, token);
            }
        }

        private class DisconnectEventConnector : IButtplugClientConnector
        {
            private readonly uint _maxPingTime;

            public DisconnectEventConnector(uint maxPingTime = 0)
            {
                _maxPingTime = maxPingTime;
            }

            public event EventHandler<MessageReceivedEventArgs> MessageReceived;

            public event EventHandler<ButtplugExceptionEventArgs> InvalidMessageReceived;

            public event EventHandler Disconnected;

            public bool Connected { get; private set; }

            public bool SentDisconnectMessage { get; private set; }

            public Task ConnectAsync(CancellationToken token = default)
            {
                Connected = true;
                return Task.CompletedTask;
            }

            public Task DisconnectAsync(CancellationToken token = default)
            {
                Connected = false;
                Disconnected?.Invoke(this, EventArgs.Empty);
                return Task.CompletedTask;
            }

            public virtual Task<ButtplugMessage> SendAsync(ButtplugMessage msg, CancellationToken token = default)
            {
                ButtplugMessage response;
                switch (msg)
                {
                    case RequestServerInfo _:
                        response = new ServerInfo("Test Server", ButtplugConsts.ProtocolVersionMajor, ButtplugConsts.ProtocolVersionMinor, _maxPingTime, msg.Id);
                        break;
                    case RequestDeviceList _:
                        response = new DeviceList(new Dictionary<uint, DeviceInfo>(), msg.Id);
                        break;
                    case Disconnect _:
                        SentDisconnectMessage = true;
                        response = new Ok(msg.Id);
                        break;
                    default:
                        response = new Ok(msg.Id);
                        break;
                }

                return Task.FromResult(response);
            }

            protected virtual void OnMessageReceived(MessageReceivedEventArgs e)
            {
                MessageReceived?.Invoke(this, e);
            }

            protected virtual void OnInvalidMessageReceived(ButtplugExceptionEventArgs e)
            {
                InvalidMessageReceived?.Invoke(this, e);
            }
        }
    }
}
