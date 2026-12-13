// <copyright file="ButtplugClientDeviceCommandTests.cs" company="Nonpolynomial Labs LLC">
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
            sentMessages.OfType<InputCmd>().Should().BeEmpty();

            await client.DisconnectAsync();
        }

        [Test]
        public async Task TestTypedCapabilitiesAbsentUnknownAndNontrivialSpellings()
        {
            var deviceInfo = new DeviceInfo
            {
                DeviceIndex = 0,
                DeviceName = "Capability Test Device",
                DeviceMessageTimingGap = 50,
                DeviceFeatures = new Dictionary<string, DeviceFeature>
                {
                    ["0"] = new DeviceFeature
                    {
                        FeatureIndex = 0,
                        FeatureDescription = "Absent Capabilities",
                        Output = null,
                        Input = null,
                    },
                    ["1"] = new DeviceFeature
                    {
                        FeatureIndex = 1,
                        FeatureDescription = "Unknown Only",
                        Output = new Dictionary<string, DeviceFeatureOutput>
                        {
                            ["FutureActuator"] = new DeviceFeatureOutput { Value = new[] { 0, 100 } },
                        },
                        Input = new Dictionary<string, DeviceFeatureInput>
                        {
                            ["FutureSensor"] = new DeviceFeatureInput
                            {
                                Value = new[] { new[] { 0, 100 } },
                                Command = new[] { InputCommandType.Read },
                            },
                            ["rssi"] = new DeviceFeatureInput
                            {
                                Value = new[] { new[] { -100, 0 } },
                                Command = new[] { InputCommandType.Read },
                            },
                        },
                    },
                    ["2"] = new DeviceFeature
                    {
                        FeatureIndex = 2,
                        FeatureDescription = "Mixed Known And Unknown",
                        Output = new Dictionary<string, DeviceFeatureOutput>
                        {
                            ["HwPositionWithDuration"] = new DeviceFeatureOutput
                            {
                                Value = new[] { 0, 100 },
                                Duration = new[] { 0, 5000 },
                            },
                            ["UnknownOutputKey"] = new DeviceFeatureOutput { Value = new[] { 0, 10 } },
                        },
                        Input = new Dictionary<string, DeviceFeatureInput>
                        {
                            ["Rssi"] = new DeviceFeatureInput
                            {
                                Value = new[] { new[] { -100, 0 } },
                                Command = new[] { InputCommandType.Read },
                            },
                            ["UnknownInputKey"] = new DeviceFeatureInput
                            {
                                Value = new[] { new[] { 0, 1 } },
                                Command = new[] { InputCommandType.Read },
                            },
                        },
                    },
                },
            };

            var sentMessages = new List<ButtplugMessage>();
            var connector = new RecordingConnector(sentMessages, deviceInfo);
            var client = new ButtplugClient("Test Client");
            await client.ConnectAsync(connector);

            var device = client.Devices[0];

            var absentFeature = device.GetFeature(0);
            absentFeature.OutputTypes.Should().BeEmpty();
            absentFeature.InputTypes.Should().BeEmpty();
            absentFeature.OutputTypes.Should().BeSameAs(Array.Empty<OutputType>());
            absentFeature.InputTypes.Should().BeSameAs(Array.Empty<InputType>());

            var unknownOnlyFeature = device.GetFeature(1);
            unknownOnlyFeature.OutputTypes.Should().BeEmpty();
            unknownOnlyFeature.InputTypes.Should().BeEmpty();
            unknownOnlyFeature.OutputTypes.Should().BeSameAs(Array.Empty<OutputType>());
            unknownOnlyFeature.InputTypes.Should().BeSameAs(Array.Empty<InputType>());
            unknownOnlyFeature.FeatureDefinition.Output.Should().ContainKey("FutureActuator");
            unknownOnlyFeature.FeatureDefinition.Input.Should().ContainKey("FutureSensor");
            unknownOnlyFeature.FeatureDefinition.Input.Should().ContainKey("rssi");

            var knownFeature = device.GetFeature(2);
            knownFeature.OutputTypes.Should().Equal(OutputType.HwPositionWithDuration);
            knownFeature.InputTypes.Should().Equal(InputType.RSSI);
            knownFeature.FeatureDefinition.Output.Should().ContainKey("UnknownOutputKey");
            knownFeature.FeatureDefinition.Input.Should().ContainKey("UnknownInputKey");
            knownFeature.HasOutput(OutputType.HwPositionWithDuration).Should().BeTrue();
            knownFeature.HasInput(InputType.RSSI).Should().BeTrue();
            knownFeature.HasInput(InputType.RSSI, InputCommandType.Read).Should().BeTrue();
            knownFeature.HasInput(InputType.RSSI, InputCommandType.Subscribe).Should().BeFalse();

            var outputList = (IList<OutputType>)knownFeature.OutputTypes;
            outputList.IsReadOnly.Should().BeTrue();
            outputList.Invoking(l => l.Add(OutputType.Vibrate)).Should().Throw<NotSupportedException>();

            var inputList = (IList<InputType>)knownFeature.InputTypes;
            inputList.IsReadOnly.Should().BeTrue();
            inputList.Invoking(l => l.Add(InputType.Battery)).Should().Throw<NotSupportedException>();

            await client.DisconnectAsync();
        }

        [Test]
        public async Task TestHasInputAndRunInputAsyncCommandMatrix()
        {
            var deviceInfo = new DeviceInfo
            {
                DeviceIndex = 0,
                DeviceName = "Input Matrix Device",
                DeviceMessageTimingGap = 50,
                DeviceFeatures = new Dictionary<string, DeviceFeature>
                {
                    ["0"] = new DeviceFeature
                    {
                        FeatureIndex = 0,
                        FeatureDescription = "Read Only Battery",
                        Input = new Dictionary<string, DeviceFeatureInput>
                        {
                            ["Battery"] = new DeviceFeatureInput
                            {
                                Value = new[] { new[] { 0, 100 } },
                                Command = new[] { InputCommandType.Read },
                            },
                        },
                    },
                    ["1"] = new DeviceFeature
                    {
                        FeatureIndex = 1,
                        FeatureDescription = "Subscription Only Button",
                        Input = new Dictionary<string, DeviceFeatureInput>
                        {
                            ["Button"] = new DeviceFeatureInput
                            {
                                Value = new[] { new[] { 0, 1 } },
                                Command = new[] { InputCommandType.Subscribe, InputCommandType.Unsubscribe },
                            },
                        },
                    },
                    ["2"] = new DeviceFeature
                    {
                        FeatureIndex = 2,
                        FeatureDescription = "Mixed Pressure",
                        Input = new Dictionary<string, DeviceFeatureInput>
                        {
                            ["Pressure"] = new DeviceFeatureInput
                            {
                                Value = new[] { new[] { 0, 1000 } },
                                Command = new[] { InputCommandType.Read, InputCommandType.Subscribe, InputCommandType.Unsubscribe },
                            },
                        },
                    },
                    ["3"] = new DeviceFeature
                    {
                        FeatureIndex = 3,
                        FeatureDescription = "Null Command Array",
                        Input = new Dictionary<string, DeviceFeatureInput>
                        {
                            ["Depth"] = new DeviceFeatureInput
                            {
                                Value = new[] { new[] { 0, 100 } },
                                Command = null,
                            },
                        },
                    },
                    ["4"] = new DeviceFeature
                    {
                        FeatureIndex = 4,
                        FeatureDescription = "Empty Command Array",
                        Input = new Dictionary<string, DeviceFeatureInput>
                        {
                            ["Position"] = new DeviceFeatureInput
                            {
                                Value = new[] { new[] { 0, 100 } },
                                Command = Array.Empty<InputCommandType>(),
                            },
                        },
                    },
                },
            };

            var sentMessages = new List<ButtplugMessage>();
            var connector = new RecordingConnector(sentMessages, deviceInfo);
            var client = new ButtplugClient("Test Client");
            await client.ConnectAsync(connector);

            var device = client.Devices[0];

            // Read-only
            var readOnly = device.GetFeature(0);
            readOnly.HasInput(InputType.Battery).Should().BeTrue();
            readOnly.HasInput(InputType.Battery, InputCommandType.Read).Should().BeTrue();
            readOnly.HasInput(InputType.Battery, InputCommandType.Subscribe).Should().BeFalse();
            readOnly.HasInput(InputType.Battery, InputCommandType.Unsubscribe).Should().BeFalse();
            await readOnly.Invoking(f => f.RunInputAsync(DeviceInput.Battery.Subscribe())).Should().ThrowAsync<ButtplugDeviceException>();
            await readOnly.Invoking(f => f.RunInputAsync(DeviceInput.Battery.Unsubscribe())).Should().ThrowAsync<ButtplugDeviceException>();

            // Subscription-only
            var subOnly = device.GetFeature(1);
            subOnly.HasInput(InputType.Button).Should().BeTrue();
            subOnly.HasInput(InputType.Button, InputCommandType.Read).Should().BeFalse();
            subOnly.HasInput(InputType.Button, InputCommandType.Subscribe).Should().BeTrue();
            subOnly.HasInput(InputType.Button, InputCommandType.Unsubscribe).Should().BeTrue();
            await subOnly.Invoking(f => f.RunInputAsync(DeviceInput.Button.Read())).Should().ThrowAsync<ButtplugDeviceException>();

            // Mixed
            var mixed = device.GetFeature(2);
            mixed.HasInput(InputType.Pressure).Should().BeTrue();
            mixed.HasInput(InputType.Pressure, InputCommandType.Read).Should().BeTrue();
            mixed.HasInput(InputType.Pressure, InputCommandType.Subscribe).Should().BeTrue();
            mixed.HasInput(InputType.Pressure, InputCommandType.Unsubscribe).Should().BeTrue();

            // Null command array
            var nullCmd = device.GetFeature(3);
            nullCmd.HasInput(InputType.Depth).Should().BeTrue();
            nullCmd.HasInput(InputType.Depth, InputCommandType.Read).Should().BeFalse();
            nullCmd.HasInput(InputType.Depth, InputCommandType.Subscribe).Should().BeFalse();
            nullCmd.HasInput(InputType.Depth, InputCommandType.Unsubscribe).Should().BeFalse();
            await nullCmd.Invoking(f => f.RunInputAsync(DeviceInput.Depth.Read())).Should().ThrowAsync<ButtplugDeviceException>();
            await nullCmd.Invoking(f => f.RunInputAsync(DeviceInput.Depth.Subscribe())).Should().ThrowAsync<ButtplugDeviceException>();

            // Empty command array
            var emptyCmd = device.GetFeature(4);
            emptyCmd.HasInput(InputType.Position).Should().BeTrue();
            emptyCmd.HasInput(InputType.Position, InputCommandType.Read).Should().BeFalse();
            emptyCmd.HasInput(InputType.Position, InputCommandType.Subscribe).Should().BeFalse();
            emptyCmd.HasInput(InputType.Position, InputCommandType.Unsubscribe).Should().BeFalse();
            await emptyCmd.Invoking(f => f.RunInputAsync(DeviceInput.Position.Read())).Should().ThrowAsync<ButtplugDeviceException>();
            await emptyCmd.Invoking(f => f.RunInputAsync(DeviceInput.Position.Unsubscribe())).Should().ThrowAsync<ButtplugDeviceException>();

            // None of the rejected commands should have sent an InputCmd message
            sentMessages.OfType<InputCmd>().Should().BeEmpty();

            // Supported commands still send the expected InputCmd messages
            await readOnly.RunInputAsync(DeviceInput.Battery.Read());
            await subOnly.RunInputAsync(DeviceInput.Button.Subscribe());
            await mixed.RunInputAsync(DeviceInput.Pressure.Subscribe());

            sentMessages.OfType<InputCmd>().Should().HaveCount(3);

            await client.DisconnectAsync();
        }

        [Test]
        public async Task TestDeviceLevelInputTargetsFirstFeatureWhileFeatureQuerySelectsCompatibleFeature()
        {
            var deviceInfo = new DeviceInfo
            {
                DeviceIndex = 0,
                DeviceName = "Multi Pressure Device",
                DeviceMessageTimingGap = 50,
                DeviceFeatures = new Dictionary<string, DeviceFeature>
                {
                    ["0"] = new DeviceFeature
                    {
                        FeatureIndex = 0,
                        FeatureDescription = "Read Only Pressure",
                        Input = new Dictionary<string, DeviceFeatureInput>
                        {
                            ["Pressure"] = new DeviceFeatureInput
                            {
                                Value = new[] { new[] { 0, 1000 } },
                                Command = new[] { InputCommandType.Read },
                            },
                        },
                    },
                    ["1"] = new DeviceFeature
                    {
                        FeatureIndex = 1,
                        FeatureDescription = "Subscribable Pressure",
                        Input = new Dictionary<string, DeviceFeatureInput>
                        {
                            ["Pressure"] = new DeviceFeatureInput
                            {
                                Value = new[] { new[] { 0, 1000 } },
                                Command = new[] { InputCommandType.Subscribe, InputCommandType.Unsubscribe },
                            },
                        },
                    },
                },
            };

            var sentMessages = new List<ButtplugMessage>();
            var connector = new RecordingConnector(sentMessages, deviceInfo);
            var client = new ButtplugClient("Test Client");
            await client.ConnectAsync(connector);

            var device = client.Devices[0];

            // In 5.x, device-level RunInputAsync still selects the first matching InputType feature (feature 0) and throws.
            await device.Invoking(d => d.RunInputAsync(DeviceInput.Pressure.Subscribe()))
                .Should()
                .ThrowAsync<ButtplugDeviceException>();
            sentMessages.OfType<InputCmd>().Should().BeEmpty();

            // Selecting explicitly at the feature level succeeds on feature 1.
            foreach (var feature in device.GetFeaturesWithInput(InputType.Pressure))
            {
                if (feature.HasInput(InputType.Pressure, InputCommandType.Subscribe))
                {
                    await feature.RunInputAsync(DeviceInput.Pressure.Subscribe());
                }
            }

            var inputCmd = sentMessages.OfType<InputCmd>().Should().ContainSingle().Subject;
            inputCmd.DeviceIndex.Should().Be(0u);
            inputCmd.FeatureIndex.Should().Be(1u);
            inputCmd.Type.Should().Be(InputType.Pressure);
            inputCmd.Command.Should().Be(InputCommandType.Subscribe);

            await client.DisconnectAsync();
        }

        private sealed class RecordingConnector : IButtplugClientConnector
        {
            private readonly List<ButtplugMessage> _sentMessages;
            private readonly DeviceInfo _deviceInfo;

            public RecordingConnector(List<ButtplugMessage> sentMessages, DeviceInfo deviceInfo = null)
            {
                _sentMessages = sentMessages;
                _deviceInfo = deviceInfo ?? CreateDefaultDeviceInfo();
            }

            private static DeviceInfo CreateDefaultDeviceInfo()
            {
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
                return new DeviceInfo
                {
                    DeviceIndex = 0,
                    DeviceName = "Test Device",
                    DeviceMessageTimingGap = 50,
                    DeviceFeatures = new Dictionary<string, DeviceFeature> { ["0"] = feature },
                };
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
                        return Task.FromResult<ButtplugMessage>(new DeviceList(new Dictionary<uint, DeviceInfo> { [0] = _deviceInfo }, msg.Id));
                    case InputCmd inputCmd when inputCmd.Command == InputCommandType.Read:
                        return Task.FromResult<ButtplugMessage>(new InputReading(inputCmd.DeviceIndex, inputCmd.FeatureIndex, inputCmd.Id));
                    default:
                        return Task.FromResult<ButtplugMessage>(new Ok(msg.Id));
                }
            }
        }
    }
}
