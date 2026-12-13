// <copyright file="ButtplugClientDeviceCommandTests.cs" company="Nonpolynomial Labs LLC">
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
    public class ButtplugClientDeviceCommandTests
    {
        [Test]
        public void TestRotatePercentAllowsNegativeDirection()
        {
            var command = DeviceOutput.Rotate.Percent(-0.5);

            command.Value.Percent.Should().Be(-0.5);
        }

        [Test]
        public void TestNonRotatePercentRejectsNegativeValue()
        {
            DeviceOutput.Vibrate
                .Invoking(x => x.Percent(-0.5))
                .Should()
                .Throw<ButtplugDeviceException>();
        }

        [Test]
        public void TestToStepValuePositive()
        {
            PercentOrSteps.FromPercent(0.5).ToStepValue(-100, 100).Should().Be(50);
            PercentOrSteps.FromPercent(1.0).ToStepValue(-100, 100).Should().Be(100);
            PercentOrSteps.FromPercent(0.0).ToStepValue(-100, 100).Should().Be(0);
            PercentOrSteps.FromPercent(0.5).ToStepValue(100).Should().Be(50);
        }

        [Test]
        public void TestToStepValueNegativeUsesFloor()
        {
            PercentOrSteps.FromPercent(-0.5, -1.0).ToStepValue(-100, 100).Should().Be(-50);
            PercentOrSteps.FromPercent(-1.0, -1.0).ToStepValue(-100, 100).Should().Be(-100);
            PercentOrSteps.FromPercent(-0.01, -1.0).ToStepValue(-20, 20).Should().Be(-1);
        }

        [Test]
        public void TestToStepValueAsymmetric()
        {
            PercentOrSteps.FromPercent(0.555).ToStepValue(-10, 100).Should().Be(56);
            PercentOrSteps.FromPercent(-0.555, -1.0).ToStepValue(-10, 100).Should().Be(-6);
        }

        [Test]
        public void TestToStepValueSteps()
        {
            PercentOrSteps.FromSteps(42).ToStepValue(-100, 100).Should().Be(42);
            PercentOrSteps.FromSteps(-42).ToStepValue(-100, 100).Should().Be(-42);
        }

        [Test]
        public async Task TestFeatureStopAsyncAndInputCommandValidation()
        {
            var sentMessages = new List<ButtplugMessage>();
            var connector = new RecordingConnector(sentMessages);
            var client = new ButtplugClient("Test Client");
            await client.ConnectAsync(connector);

            client.Devices.Should().HaveCount(1);
            var device = client.Devices[0];
            var feature = device.GetFeature(0);
            feature.Should().NotBeNull();

            await feature.StopAsync(inputs: true, outputs: false);
            var stopCmd = sentMessages.FindLast(m => m is StopCmd).Should().BeOfType<StopCmd>().Subject;
            stopCmd.DeviceIndex.Should().Be(0u);
            stopCmd.FeatureIndex.Should().Be(0u);
            stopCmd.Inputs.Should().BeTrue();
            stopCmd.Outputs.Should().BeFalse();

            // Feature only supports Read on Battery, not Subscribe
            Func<Task> invalidSubscribe = async () => await feature.RunInputAsync(DeviceInput.Battery.Subscribe());
            await invalidSubscribe.Should().ThrowAsync<ButtplugDeviceException>();

            await client.DisconnectAsync();
        }

        private sealed class RecordingConnector : IButtplugClientConnector
        {
            private readonly List<ButtplugMessage> _sentMessages;

            public RecordingConnector(List<ButtplugMessage> sentMessages)
            {
                _sentMessages = sentMessages;
            }

            public event EventHandler<MessageReceivedEventArgs> MessageReceived
            {
                add { }
                remove { }
            }

            public event EventHandler<ButtplugExceptionEventArgs> InvalidMessageReceived
            {
                add { }
                remove { }
            }

            public event EventHandler Disconnected;

            public bool Connected { get; private set; }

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

            public Task<ButtplugMessage> SendAsync(ButtplugMessage msg, CancellationToken token = default)
            {
                _sentMessages.Add(msg);
                switch (msg)
                {
                    case RequestServerInfo _:
                        return Task.FromResult<ButtplugMessage>(new ServerInfo("Test Server", ButtplugConsts.ProtocolVersionMajor, ButtplugConsts.ProtocolVersionMinor, 0, msg.Id));
                    case RequestDeviceList _:
                        var feature = new DeviceFeature
                        {
                            FeatureIndex = 0,
                            FeatureDescription = "Battery",
                            Input = new Dictionary<string, DeviceFeatureInput>
                            {
                                ["Battery"] = new DeviceFeatureInput
                                {
                                    Value = new[] { new[] { 0, 100 } },
                                    Command = new[] { InputCommandType.Read },
                                },
                            },
                        };
                        var deviceInfo = new DeviceInfo
                        {
                            DeviceIndex = 0,
                            DeviceName = "Test Device",
                            DeviceMessageTimingGap = 50,
                            DeviceFeatures = new Dictionary<string, DeviceFeature> { ["0"] = feature },
                        };
                        return Task.FromResult<ButtplugMessage>(new DeviceList(new Dictionary<uint, DeviceInfo> { [0] = deviceInfo }, msg.Id));
                    default:
                        return Task.FromResult<ButtplugMessage>(new Ok(msg.Id));
                }
            }
        }
    }
}
