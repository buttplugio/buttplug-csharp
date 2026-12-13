// <copyright file="ButtplugClientDisconnectTests.cs" company="Nonpolynomial Labs LLC">
// Buttplug C# Source Code File - Visit https://buttplug.io for more info about the project.
// Copyright (c) Nonpolynomial Labs LLC. All rights reserved.
// Licensed under the BSD 3-Clause license. See LICENSE file in the project root for full license information.
// </copyright>

using System;
using System.Collections.Generic;
using System.Linq;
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

        [Test]
        public async Task TestOldPingSuccessAfterReconnectDoesNotAffectNewSession()
        {
            var client = new ButtplugClient("Test Client");
            var oldPingStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var oldPingResponse = new TaskCompletionSource<ButtplugMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
            var newSessionSecondPing = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var errors = new List<ButtplugException>();
            var serverDisconnectCount = 0;
            uint oldPingId = 0;

            client.ErrorReceived += (sender, args) => errors.Add(args.Exception);
            client.ServerDisconnect += (sender, args) => Interlocked.Increment(ref serverDisconnectCount);

            var firstConnector = new ControlledConnector(maxPingTime: 40)
            {
                OnSendAsync = (msg, token) =>
                {
                    if (msg is Ping)
                    {
                        oldPingId = msg.Id;
                        oldPingStarted.TrySetResult(true);
                        return oldPingResponse.Task;
                    }

                    return null;
                },
            };

            var secondConnectorPingCount = 0;
            var secondConnector = new ControlledConnector(maxPingTime: 40)
            {
                OnSendAsync = (msg, token) =>
                {
                    if (msg is Ping && Interlocked.Increment(ref secondConnectorPingCount) >= 2)
                    {
                        newSessionSecondPing.TrySetResult(true);
                    }

                    return null;
                },
            };

            await client.ConnectAsync(firstConnector);
            await AwaitWithTimeoutAsync(oldPingStarted.Task, "Timed out waiting for first connector ping");

            firstConnector.SimulateRemoteDisconnect();
            await client.ConnectAsync(secondConnector);

            // Complete the stale ping from the old session after the new session is active.
            oldPingResponse.TrySetResult(new Ok(oldPingId));

            await AwaitWithTimeoutAsync(newSessionSecondPing.Task, "Timed out waiting for replacement session pings");

            client.Connected.Should().BeTrue();
            secondConnector.Connected.Should().BeTrue();
            serverDisconnectCount.Should().Be(1);
            errors.Should().BeEmpty();
            AssertNoActiveSubscriptions(firstConnector);

            await client.DisconnectAsync();
            AssertNoActiveSubscriptions(secondConnector);
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task TestOldPingFailureAfterReconnectDoesNotDisconnectNewSession(bool reuseConnector)
        {
            var client = new ButtplugClient("Test Client");
            var oldPingStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var oldPingResponse = new TaskCompletionSource<ButtplugMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
            var newSessionSecondPing = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var errors = new List<ButtplugException>();
            var serverDisconnectCount = 0;
            var sessionNumber = 1;
            var newSessionPingCount = 0;

            client.ErrorReceived += (sender, args) => errors.Add(args.Exception);
            client.ServerDisconnect += (sender, args) => Interlocked.Increment(ref serverDisconnectCount);

            Func<ButtplugMessage, CancellationToken, Task<ButtplugMessage>> handler = (msg, token) =>
            {
                if (msg is Ping)
                {
                    if (Volatile.Read(ref sessionNumber) == 1)
                    {
                        oldPingStarted.TrySetResult(true);
                        return oldPingResponse.Task;
                    }

                    if (Interlocked.Increment(ref newSessionPingCount) >= 2)
                    {
                        newSessionSecondPing.TrySetResult(true);
                    }
                }

                return null;
            };

            var firstConnector = new ControlledConnector(maxPingTime: 40) { OnSendAsync = handler };
            var secondConnector = reuseConnector ? firstConnector : new ControlledConnector(maxPingTime: 40) { OnSendAsync = handler };

            await client.ConnectAsync(firstConnector);
            await AwaitWithTimeoutAsync(oldPingStarted.Task, "Timed out waiting for old session ping");

            firstConnector.SimulateRemoteDisconnect();
            Volatile.Write(ref sessionNumber, 2);
            await client.ConnectAsync(secondConnector);

            // Fail the stale ping from the old session after reconnecting.
            oldPingResponse.TrySetException(new ButtplugClientConnectorException("Stale ping failed"));

            await AwaitWithTimeoutAsync(newSessionSecondPing.Task, "New session ping timer stopped firing");
            await client.StopAllDevicesAsync();

            client.Connected.Should().BeTrue();
            secondConnector.Connected.Should().BeTrue();
            serverDisconnectCount.Should().Be(1);
            errors.Should().BeEmpty();
            if (!reuseConnector)
            {
                AssertNoActiveSubscriptions(firstConnector);
            }

            await client.DisconnectAsync();
            serverDisconnectCount.Should().Be(2);
            AssertNoActiveSubscriptions(secondConnector);
        }

        [TestCase(false)]
        [TestCase(true)]
        public async Task TestOldDeviceListAfterScanningFinishedReconnectDoesNotPolluteNewSession(bool reuseConnector)
        {
            var client = new ButtplugClient("Test Client");
            var oldDeviceListStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var oldDeviceListResponse = new TaskCompletionSource<ButtplugMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
            var sessionNumber = 1;
            var isScanningListRequest = false;
            var addedDevices = new List<ButtplugClientDevice>();
            var removedDevices = new List<ButtplugClientDevice>();
            var scanningFinishedCount = 0;

            client.DeviceAdded += (sender, args) => addedDevices.Add(args.Device);
            client.DeviceRemoved += (sender, args) => removedDevices.Add(args.Device);
            client.ScanningFinished += (sender, args) => Interlocked.Increment(ref scanningFinishedCount);

            var oldDevice = CreateDeviceInfo(1, "Old Session Device");
            var newDevice = CreateDeviceInfo(2, "New Session Device");

            Func<ButtplugMessage, CancellationToken, Task<ButtplugMessage>> handler = (msg, token) =>
            {
                if (msg is RequestDeviceList)
                {
                    if (Volatile.Read(ref sessionNumber) == 1 && Volatile.Read(ref isScanningListRequest))
                    {
                        oldDeviceListStarted.TrySetResult(true);
                        return oldDeviceListResponse.Task;
                    }

                    if (Volatile.Read(ref sessionNumber) == 2)
                    {
                        return Task.FromResult<ButtplugMessage>(new DeviceList(
                            new Dictionary<uint, DeviceInfo> { [newDevice.DeviceIndex] = newDevice },
                            msg.Id));
                    }
                }

                return null;
            };

            var firstConnector = new ControlledConnector { OnSendAsync = handler };
            var secondConnector = reuseConnector ? firstConnector : new ControlledConnector { OnSendAsync = handler };

            await client.ConnectAsync(firstConnector);

            Volatile.Write(ref isScanningListRequest, true);
            firstConnector.RaiseMessageReceived(new ScanningFinished());
            await AwaitWithTimeoutAsync(oldDeviceListStarted.Task, "Timed out waiting for old RequestDeviceList");

            firstConnector.SimulateRemoteDisconnect();
            Volatile.Write(ref sessionNumber, 2);
            await client.ConnectAsync(secondConnector);

            // Complete the stale RequestDeviceList from the old session.
            oldDeviceListResponse.TrySetResult(new DeviceList(
                new Dictionary<uint, DeviceInfo> { [oldDevice.DeviceIndex] = oldDevice },
                ButtplugConsts.DefaultMsgId));

            // Allow any async continuation on MessageReceivedHandler to settle.
            await Task.Delay(50);

            client.Devices.Should().ContainSingle();
            client.Devices[0].Index.Should().Be(2u);
            client.Devices[0].Name.Should().Be("New Session Device");
            addedDevices.Select(d => d.Name).Should().Equal("New Session Device");
            removedDevices.Should().BeEmpty();
            scanningFinishedCount.Should().Be(0);

            await client.DisconnectAsync();
            AssertNoActiveSubscriptions(firstConnector);
            AssertNoActiveSubscriptions(secondConnector);
        }

        [Test]
        public async Task TestOldDeviceListFailureAfterReconnectDoesNotFireErrorOrScanningFinished()
        {
            var client = new ButtplugClient("Test Client");
            var oldDeviceListStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var oldDeviceListResponse = new TaskCompletionSource<ButtplugMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
            var isScanningListRequest = false;
            var errors = new List<ButtplugException>();
            var scanningFinishedCount = 0;

            client.ErrorReceived += (sender, args) => errors.Add(args.Exception);
            client.ScanningFinished += (sender, args) => Interlocked.Increment(ref scanningFinishedCount);

            var firstConnector = new ControlledConnector
            {
                OnSendAsync = (msg, token) =>
                {
                    if (msg is RequestDeviceList && Volatile.Read(ref isScanningListRequest))
                    {
                        oldDeviceListStarted.TrySetResult(true);
                        return oldDeviceListResponse.Task;
                    }

                    return null;
                },
            };
            var secondConnector = new ControlledConnector();

            await client.ConnectAsync(firstConnector);

            Volatile.Write(ref isScanningListRequest, true);
            firstConnector.RaiseMessageReceived(new ScanningFinished());
            await AwaitWithTimeoutAsync(oldDeviceListStarted.Task, "Timed out waiting for old RequestDeviceList");

            firstConnector.SimulateRemoteDisconnect();
            await client.ConnectAsync(secondConnector);

            oldDeviceListResponse.TrySetException(new ButtplugMessageException("Stale device list failed"));
            await Task.Delay(50);

            errors.Should().BeEmpty();
            scanningFinishedCount.Should().Be(0);
            client.Connected.Should().BeTrue();

            await client.DisconnectAsync();
        }

        [Test]
        public async Task TestOldHandshakeDeviceListAfterReconnectDoesNotPolluteNewSession()
        {
            var client = new ButtplugClient("Test Client");
            var oldHandshakeListStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var oldHandshakeListResponse = new TaskCompletionSource<ButtplugMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
            var addedDevices = new List<ButtplugClientDevice>();
            client.DeviceAdded += (sender, args) => addedDevices.Add(args.Device);

            var oldDevice = CreateDeviceInfo(1, "Old Handshake Device");
            var newDevice = CreateDeviceInfo(2, "New Handshake Device");

            var firstConnector = new ControlledConnector
            {
                OnSendAsync = (msg, token) =>
                {
                    if (msg is RequestDeviceList)
                    {
                        oldHandshakeListStarted.TrySetResult(true);
                        return oldHandshakeListResponse.Task;
                    }

                    return null;
                },
            };

            var secondConnector = new ControlledConnector
            {
                OnSendAsync = (msg, token) =>
                {
                    if (msg is RequestDeviceList)
                    {
                        return Task.FromResult<ButtplugMessage>(new DeviceList(
                            new Dictionary<uint, DeviceInfo> { [newDevice.DeviceIndex] = newDevice },
                            msg.Id));
                    }

                    return null;
                },
            };

            var firstConnectTask = client.ConnectAsync(firstConnector);
            await AwaitWithTimeoutAsync(oldHandshakeListStarted.Task, "Timed out waiting for old handshake RequestDeviceList");

            firstConnector.SimulateRemoteDisconnect();
            await client.ConnectAsync(secondConnector);

            oldHandshakeListResponse.TrySetResult(new DeviceList(
                new Dictionary<uint, DeviceInfo> { [oldDevice.DeviceIndex] = oldDevice },
                ButtplugConsts.DefaultMsgId));
            Func<Task> supersededConnect = async () =>
                await AwaitWithTimeoutAsync(firstConnectTask, "Timed out waiting for superseded ConnectAsync to finish");
            await supersededConnect.Should().ThrowAsync<ButtplugClientConnectorException>();

            client.Devices.Should().ContainSingle();
            client.Devices[0].Index.Should().Be(2u);
            client.Devices[0].Name.Should().Be("New Handshake Device");
            addedDevices.Select(d => d.Name).Should().Equal("New Handshake Device");
            AssertNoActiveSubscriptions(firstConnector);

            await client.DisconnectAsync();
            AssertNoActiveSubscriptions(secondConnector);
        }

        [Test]
        public async Task TestReconnectDuringPingTimeoutErrorDoesNotDisconnectReplacementSession()
        {
            var client = new ButtplugClient("Test Client");
            var firstConnector = new ControlledConnector();
            var secondConnector = new ControlledConnector();
            var reconnected = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var serverDisconnectCount = 0;

            client.ServerDisconnect += (sender, args) => Interlocked.Increment(ref serverDisconnectCount);
            client.PingTimeout += async (sender, args) =>
            {
                firstConnector.SimulateRemoteDisconnect();
                await client.ConnectAsync(secondConnector);
                reconnected.TrySetResult(true);
            };

            await client.ConnectAsync(firstConnector);

            firstConnector.RaiseMessageReceived(new Error("Ping timeout", Error.ErrorClass.ERROR_PING, ButtplugConsts.SystemMsgId));
            await AwaitWithTimeoutAsync(reconnected.Task, "Timed out waiting for reconnect during PingTimeout");

            // Allow the remainder of MessageReceivedHandler (DisconnectSessionAsync) to finish.
            await Task.Delay(50);

            client.Connected.Should().BeTrue();
            secondConnector.Connected.Should().BeTrue();
            secondConnector.SentDisconnectMessage.Should().BeFalse();
            serverDisconnectCount.Should().Be(1);
            AssertNoActiveSubscriptions(firstConnector);

            await client.DisconnectAsync();
            serverDisconnectCount.Should().Be(2);
            AssertNoActiveSubscriptions(secondConnector);
        }

        [Test]
        public async Task TestOldSessionRetainsNoSubscriptionsAfterDisconnectAndReconnect()
        {
            var client = new ButtplugClient("Test Client");
            var errorCount = 0;
            var deviceAddedCount = 0;
            var inputReadingCount = 0;
            var serverDisconnectCount = 0;

            client.ErrorReceived += (sender, args) => Interlocked.Increment(ref errorCount);
            client.DeviceAdded += (sender, args) => Interlocked.Increment(ref deviceAddedCount);
            client.InputReadingReceived += (sender, args) => Interlocked.Increment(ref inputReadingCount);
            client.ServerDisconnect += (sender, args) => Interlocked.Increment(ref serverDisconnectCount);

            var firstConnector = new ControlledConnector();
            var secondConnector = new ControlledConnector();

            await client.ConnectAsync(firstConnector);
            firstConnector.MessageReceivedSubscriberCount.Should().Be(1);
            firstConnector.InvalidMessageReceivedSubscriberCount.Should().Be(1);
            firstConnector.DisconnectedSubscriberCount.Should().Be(1);

            await client.DisconnectAsync();
            AssertNoActiveSubscriptions(firstConnector);
            serverDisconnectCount.Should().Be(1);

            await client.ConnectAsync(secondConnector);

            // Firing any events on the detached old connector must invoke zero client handlers.
            var staleDevice = CreateDeviceInfo(9, "Stale Device");
            firstConnector.RaiseMessageReceived(new DeviceList(new Dictionary<uint, DeviceInfo> { [9] = staleDevice }, ButtplugConsts.SystemMsgId));
            firstConnector.RaiseMessageReceived(new Error("Stale error", Error.ErrorClass.ERROR_MSG, ButtplugConsts.SystemMsgId));
            firstConnector.RaiseInvalidMessageReceived(new ButtplugMessageException("Stale invalid message"));
            firstConnector.RaiseDisconnected();

            errorCount.Should().Be(0);
            deviceAddedCount.Should().Be(0);
            inputReadingCount.Should().Be(0);
            serverDisconnectCount.Should().Be(1);
            client.Connected.Should().BeTrue();
            client.Devices.Should().BeEmpty();

            await client.DisconnectAsync();
            AssertNoActiveSubscriptions(secondConnector);
            serverDisconnectCount.Should().Be(2);
        }

        [Test]
        public async Task TestServerDisconnectFiresOncePerDisconnectedSession()
        {
            var client = new ButtplugClient("Test Client");
            var disconnectCount = 0;
            client.ServerDisconnect += (sender, args) => Interlocked.Increment(ref disconnectCount);

            // 1. Remote closure followed by explicit DisconnectAsync
            var remoteCloseConnector = new ControlledConnector();
            await client.ConnectAsync(remoteCloseConnector);
            remoteCloseConnector.SimulateRemoteDisconnect();
            await client.DisconnectAsync();
            disconnectCount.Should().Be(1);
            AssertNoActiveSubscriptions(remoteCloseConnector);

            // 2. Explicit DisconnectAsync when connector itself does not raise Disconnected
            var silentConnector = new ControlledConnector(raiseDisconnectedOnDisconnectAsync: false);
            await client.ConnectAsync(silentConnector);
            await client.DisconnectAsync();
            disconnectCount.Should().Be(2);
            AssertNoActiveSubscriptions(silentConnector);

            // Second DisconnectAsync on already-disconnected client does not raise ServerDisconnect
            await client.DisconnectAsync();
            disconnectCount.Should().Be(2);
        }

        [Test]
        public async Task TestFailedHandshakeCleansUpTimerSubscriptionsAndConnectorWithoutServerDisconnect()
        {
            var client = new ButtplugClient("Test Client");
            var pingCount = 0;
            var errorCount = 0;
            var serverDisconnectCount = 0;

            client.ErrorReceived += (sender, args) => Interlocked.Increment(ref errorCount);
            client.ServerDisconnect += (sender, args) => Interlocked.Increment(ref serverDisconnectCount);

            var connector = new ControlledConnector(maxPingTime: 40)
            {
                OnSendAsync = (msg, token) =>
                {
                    if (msg is Ping)
                    {
                        Interlocked.Increment(ref pingCount);
                        return null;
                    }

                    if (msg is RequestDeviceList)
                    {
                        return Task.FromResult<ButtplugMessage>(new Error("Device list failed", Error.ErrorClass.ERROR_MSG, msg.Id));
                    }

                    return null;
                },
            };

            await client.Awaiting(c => c.ConnectAsync(connector)).Should().ThrowAsync<ButtplugMessageException>();

            var pingsAtFailure = Volatile.Read(ref pingCount);
            await Task.Delay(120);

            Volatile.Read(ref pingCount).Should().Be(pingsAtFailure);
            client.Connected.Should().BeFalse();
            connector.Connected.Should().BeFalse();
            serverDisconnectCount.Should().Be(0);
            errorCount.Should().Be(0);
            AssertNoActiveSubscriptions(connector);
        }

        [Test]
        public async Task TestDisposeCleansUpSessionTimerAndSubscriptions()
        {
            var firstPingSeen = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var pingCount = 0;
            var serverDisconnectCount = 0;
            var connector = new ControlledConnector(maxPingTime: 40)
            {
                OnSendAsync = (msg, token) =>
                {
                    if (msg is Ping)
                    {
                        Interlocked.Increment(ref pingCount);
                        firstPingSeen.TrySetResult(true);
                    }

                    return null;
                },
            };

            var client = new ButtplugClient("Test Client");
            client.ServerDisconnect += (sender, args) => Interlocked.Increment(ref serverDisconnectCount);

            await client.ConnectAsync(connector);
            await AwaitWithTimeoutAsync(firstPingSeen.Task, "Timed out waiting for initial ping");

            client.Dispose();
            var pingsAfterDispose = Volatile.Read(ref pingCount);
            await Task.Delay(120);

            Volatile.Read(ref pingCount).Should().Be(pingsAfterDispose);
            client.Connected.Should().BeFalse();
            connector.Connected.Should().BeFalse();
            connector.SentDisconnectMessage.Should().BeTrue();
            serverDisconnectCount.Should().Be(1);
            AssertNoActiveSubscriptions(connector);

            // Second Dispose is a no-op
            client.Dispose();
            serverDisconnectCount.Should().Be(1);
        }

        [Test]
        public async Task TestDisposeAsyncCleansUpSessionTimerAndSubscriptions()
        {
            var firstPingSeen = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var pingCount = 0;
            var serverDisconnectCount = 0;
            var connector = new ControlledConnector(maxPingTime: 40)
            {
                OnSendAsync = (msg, token) =>
                {
                    if (msg is Ping)
                    {
                        Interlocked.Increment(ref pingCount);
                        firstPingSeen.TrySetResult(true);
                    }

                    return null;
                },
            };

            var client = new ButtplugClient("Test Client");
            client.ServerDisconnect += (sender, args) => Interlocked.Increment(ref serverDisconnectCount);

            await client.ConnectAsync(connector);
            await AwaitWithTimeoutAsync(firstPingSeen.Task, "Timed out waiting for initial ping");

            await client.DisposeAsync();
            var pingsAfterDispose = Volatile.Read(ref pingCount);
            await Task.Delay(120);

            Volatile.Read(ref pingCount).Should().Be(pingsAfterDispose);
            client.Connected.Should().BeFalse();
            connector.Connected.Should().BeFalse();
            connector.SentDisconnectMessage.Should().BeTrue();
            serverDisconnectCount.Should().Be(1);
            AssertNoActiveSubscriptions(connector);

            // Second DisposeAsync is a no-op
            await client.DisposeAsync();
            serverDisconnectCount.Should().Be(1);
        }

        private static async Task AwaitWithTimeoutAsync(Task task, string failureMessage)
        {
            var completed = await Task.WhenAny(task, Task.Delay(TimeSpan.FromSeconds(5)));
            if (completed != task)
            {
                Assert.Fail(failureMessage);
            }

            await task;
        }

        [Test]
        public async Task TestConnectAsyncInterruptedByDisconnectThrowsAndCleansUpTransport()
        {
            var client = new ButtplugClient("Test Client");
            var connectStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseConnect = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var disconnectEvents = 0;
            client.ServerDisconnect += (sender, args) => disconnectEvents++;

            var connector = new ControlledConnector
            {
                OnConnectAsync = async token =>
                {
                    connectStarted.TrySetResult(true);
                    await releaseConnect.Task.ConfigureAwait(false);
                },
            };

            var connectTask = client.ConnectAsync(connector);
            await connectStarted.Task;

            // Interrupt connection attempt before transport connect finishes
            await client.DisconnectAsync();

            // Transport now finishes connecting
            releaseConnect.TrySetResult(true);

            Func<Task> act = async () => await connectTask;
            await act.Should().ThrowAsync<ButtplugClientConnectorException>();

            client.Connected.Should().BeFalse();
            connector.Connected.Should().BeFalse();
            connector.DisconnectCallCount.Should().Be(1);
            disconnectEvents.Should().Be(0);
            AssertNoActiveSubscriptions(connector);
        }

        [Test]
        public async Task TestConnectAsyncSupersededByReplacementConnectorThrowsAndCleansUpOldTransport()
        {
            var client = new ButtplugClient("Test Client");
            var firstConnectStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseFirstConnect = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);

            var firstConnector = new ControlledConnector
            {
                OnConnectAsync = async token =>
                {
                    firstConnectStarted.TrySetResult(true);
                    await releaseFirstConnect.Task.ConfigureAwait(false);
                },
            };
            var secondConnector = new ControlledConnector();

            var firstConnectTask = client.ConnectAsync(firstConnector);
            await firstConnectStarted.Task;

            // Replace connection with a second connector while first transport is still connecting
            await client.ConnectAsync(secondConnector);

            // First transport now finishes connecting
            releaseFirstConnect.TrySetResult(true);

            Func<Task> act = async () => await firstConnectTask;
            await act.Should().ThrowAsync<ButtplugClientConnectorException>();

            firstConnector.Connected.Should().BeFalse();
            firstConnector.DisconnectCallCount.Should().Be(1);
            AssertNoActiveSubscriptions(firstConnector);

            client.Connected.Should().BeTrue();
            secondConnector.Connected.Should().BeTrue();
            await client.StopAllDevicesAsync();

            await client.DisconnectAsync();
            AssertNoActiveSubscriptions(secondConnector);
        }

        [Test]
        public async Task TestConnectAsyncInterruptedDuringHandshakeWithReusedConnectorDoesNotDisconnectReplacement()
        {
            var client = new ButtplugClient("Test Client");
            var firstServerInfoStarted = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseFirstServerInfo = new TaskCompletionSource<ButtplugMessage>(TaskCreationOptions.RunContinuationsAsynchronously);
            var serverInfoCount = 0;

            var connector = new ControlledConnector();
            connector.OnSendAsync = (msg, token) =>
            {
                if (msg is RequestServerInfo && Interlocked.Increment(ref serverInfoCount) == 1)
                {
                    firstServerInfoStarted.TrySetResult(true);
                    return releaseFirstServerInfo.Task;
                }

                return null;
            };

            var firstConnectTask = client.ConnectAsync(connector);
            await firstServerInfoStarted.Task;

            // Remote drop + reconnect using the same connector instance
            connector.SimulateRemoteDisconnect();
            await client.ConnectAsync(connector);

            // Stale handshake reply arrives after reconnect
            releaseFirstServerInfo.TrySetResult(
                new ServerInfo("Old Server", ButtplugConsts.ProtocolVersionMajor, ButtplugConsts.ProtocolVersionMinor, 0, 1));

            Func<Task> act = async () => await firstConnectTask;
            await act.Should().ThrowAsync<ButtplugClientConnectorException>();

            // Replacement session on the reused connector must remain connected and functional
            client.Connected.Should().BeTrue();
            connector.Connected.Should().BeTrue();
            connector.DisconnectCallCount.Should().Be(0);
            await client.StopAllDevicesAsync();

            await client.DisconnectAsync();
            AssertNoActiveSubscriptions(connector);
        }

        [Test]
        public async Task TestDisconnectClearsSessionDevices()
        {
            var client = new ButtplugClient("Test Client");
            var connector = new ControlledConnector();
            connector.OnSendAsync = (msg, token) =>
            {
                if (msg is RequestDeviceList)
                {
                    var devices = new Dictionary<uint, DeviceInfo>
                    {
                        [1] = CreateDeviceInfo(1, "Session Device"),
                    };
                    return Task.FromResult<ButtplugMessage>(new DeviceList(devices, msg.Id));
                }

                return null;
            };

            await client.ConnectAsync(connector);
            client.Devices.Should().ContainSingle();

            await client.DisconnectAsync();
            client.Devices.Should().BeEmpty();
        }

        private static void AssertNoActiveSubscriptions(ControlledConnector connector)
        {
            connector.MessageReceivedSubscriberCount.Should().Be(0);
            connector.InvalidMessageReceivedSubscriberCount.Should().Be(0);
            connector.DisconnectedSubscriberCount.Should().Be(0);
            connector.MessageReceivedSubscribeCount.Should().Be(connector.MessageReceivedUnsubscribeCount);
            connector.InvalidMessageReceivedSubscribeCount.Should().Be(connector.InvalidMessageReceivedUnsubscribeCount);
            connector.DisconnectedSubscribeCount.Should().Be(connector.DisconnectedUnsubscribeCount);
        }

        private static DeviceInfo CreateDeviceInfo(uint index, string name)
        {
            return new DeviceInfo
            {
                DeviceIndex = index,
                DeviceName = name,
                DeviceMessageTimingGap = 0,
                DeviceFeatures = new Dictionary<string, DeviceFeature>(),
            };
        }

        private sealed class ControlledConnector : IButtplugClientConnector
        {
            private readonly uint _maxPingTime;
            private readonly bool _raiseDisconnectedOnDisconnectAsync;
            private EventHandler<MessageReceivedEventArgs> _messageReceived;
            private EventHandler<ButtplugExceptionEventArgs> _invalidMessageReceived;
            private EventHandler _disconnected;

            public ControlledConnector(uint maxPingTime = 0, bool raiseDisconnectedOnDisconnectAsync = true)
            {
                _maxPingTime = maxPingTime;
                _raiseDisconnectedOnDisconnectAsync = raiseDisconnectedOnDisconnectAsync;
            }

            public event EventHandler<MessageReceivedEventArgs> MessageReceived
            {
                add
                {
                    _messageReceived += value;
                    MessageReceivedSubscribeCount++;
                }

                remove
                {
                    _messageReceived -= value;
                    MessageReceivedUnsubscribeCount++;
                }
            }

            public event EventHandler<ButtplugExceptionEventArgs> InvalidMessageReceived
            {
                add
                {
                    _invalidMessageReceived += value;
                    InvalidMessageReceivedSubscribeCount++;
                }

                remove
                {
                    _invalidMessageReceived -= value;
                    InvalidMessageReceivedUnsubscribeCount++;
                }
            }

            public event EventHandler Disconnected
            {
                add
                {
                    _disconnected += value;
                    DisconnectedSubscribeCount++;
                }

                remove
                {
                    _disconnected -= value;
                    DisconnectedUnsubscribeCount++;
                }
            }

            public bool Connected { get; private set; }

            public bool SentDisconnectMessage { get; private set; }

            public int MessageReceivedSubscribeCount { get; private set; }

            public int MessageReceivedUnsubscribeCount { get; private set; }

            public int InvalidMessageReceivedSubscribeCount { get; private set; }

            public int InvalidMessageReceivedUnsubscribeCount { get; private set; }

            public int DisconnectedSubscribeCount { get; private set; }

            public int DisconnectedUnsubscribeCount { get; private set; }

            public int MessageReceivedSubscriberCount => _messageReceived?.GetInvocationList().Length ?? 0;

            public int InvalidMessageReceivedSubscriberCount => _invalidMessageReceived?.GetInvocationList().Length ?? 0;

            public int DisconnectedSubscriberCount => _disconnected?.GetInvocationList().Length ?? 0;

            public int DisconnectCallCount { get; private set; }

            public Func<CancellationToken, Task> OnConnectAsync { get; set; }

            public Func<ButtplugMessage, CancellationToken, Task<ButtplugMessage>> OnSendAsync { get; set; }

            public async Task ConnectAsync(CancellationToken token = default)
            {
                if (OnConnectAsync != null)
                {
                    await OnConnectAsync(token).ConfigureAwait(false);
                }

                Connected = true;
            }

            public Task DisconnectAsync(CancellationToken token = default)
            {
                DisconnectCallCount++;
                Connected = false;
                if (_raiseDisconnectedOnDisconnectAsync)
                {
                    _disconnected?.Invoke(this, EventArgs.Empty);
                }

                return Task.CompletedTask;
            }

            public Task<ButtplugMessage> SendAsync(ButtplugMessage msg, CancellationToken token = default)
            {
                var customTask = OnSendAsync?.Invoke(msg, token);
                if (customTask != null)
                {
                    return customTask;
                }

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

            public void SimulateRemoteDisconnect()
            {
                Connected = false;
                _disconnected?.Invoke(this, EventArgs.Empty);
            }

            public void RaiseMessageReceived(ButtplugMessage msg)
            {
                _messageReceived?.Invoke(this, new MessageReceivedEventArgs(msg));
            }

            public void RaiseInvalidMessageReceived(ButtplugException ex)
            {
                _invalidMessageReceived?.Invoke(this, new ButtplugExceptionEventArgs(ex));
            }

            public void RaiseDisconnected()
            {
                _disconnected?.Invoke(this, EventArgs.Empty);
            }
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
