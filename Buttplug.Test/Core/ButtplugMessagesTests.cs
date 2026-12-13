// <copyright file="ButtplugMessagesTests.cs" company="Nonpolynomial Labs LLC">
// Buttplug C# Source Code File - Visit https://buttplug.io for more info about the project.
// Copyright (c) Nonpolynomial Labs LLC. All rights reserved.
// Licensed under the BSD 3-Clause license. See LICENSE file in the project root for full license information.
// </copyright>

// Test file, disable ConfigureAwait checking.
// ReSharper disable ConsiderUsingConfigureAwait

using System.Linq;
using Buttplug.Core.Messages;
using FluentAssertions;
using NUnit.Framework;

namespace Buttplug.Core.Test
{
    [TestFixture]
    public class ButtplugMessagesTests
    {
        private ButtplugJsonMessageParser _parser;

        [OneTimeSetUp]
        public void OneTimeSetUp()
        {
            _parser = new ButtplugJsonMessageParser();
        }

        [Test]
        public void TestAllMessageClassesUseButtplugMessageMetadata()
        {
            foreach (var msgClass in ButtplugUtils.GetAllMessageTypes())
            {
                // This will throw if the ButtplugMessageMetadata attribute isn't present.
                ButtplugMessage.GetName(msgClass);
            }
        }

        [Test]
        public void TestStopCmdSerializesWithV4MessageName()
        {
            var msg = new StopCmd(deviceIndex: 0);

            var str = _parser.Serialize(msg);

            str.Should().Contain("\"StopCmd\"");
            str.Should().NotContain("StopDeviceCmd");
            _parser.Deserialize(str).Single().Should().BeOfType<StopCmd>();
        }

        [Test]
        public void TestStopCmdCanStopAllDevices()
        {
            var msg = new StopCmd();

            var str = _parser.Serialize(msg);

            str.Should().Contain("\"StopCmd\"");
            str.Should().NotContain("DeviceIndex");
            _parser.Deserialize(str).Single().Should().BeOfType<StopCmd>();
        }

        [Test]
        public void TestDisconnectMessageRoundTrip()
        {
            var msg = new Disconnect(42);

            var str = _parser.Serialize(msg);
            str.Should().Be("[{\"Disconnect\":{\"Id\":42}}]");

            var deserialized = _parser.Deserialize(str).Single().Should().BeOfType<Disconnect>().Subject;
            deserialized.Id.Should().Be(42u);
        }

        [Test]
        public void TestRssiInputCmdUsesV4PascalCaseWireName()
        {
            var msg = InputCmd.Read(0, 1, InputType.RSSI, 7);

            var str = _parser.Serialize(msg);
            str.Should().Contain("\"Type\":\"Rssi\"");
            str.Should().NotContain("\"RSSI\"");

            var deserialized = _parser.Deserialize(str).Single().Should().BeOfType<InputCmd>().Subject;
            deserialized.Type.Should().Be(InputType.RSSI);
            deserialized.Command.Should().Be(InputCommandType.Read);
        }

        [Test]
        public void TestRssiDeviceListAndInputReadingDeserializeV4WireName()
        {
            const string deviceListJson =
                "[{\"DeviceList\":{\"Id\":1,\"Devices\":{\"0\":{\"DeviceIndex\":0,\"DeviceName\":\"Test Device\",\"DeviceMessageTimingGap\":50,\"DeviceFeatures\":{\"0\":{\"FeatureIndex\":0,\"Input\":{\"Rssi\":{\"Value\":[[-100,0]],\"Command\":[\"Read\"]}}}}}}}}]";

            var list = _parser.Deserialize(deviceListJson).Single().Should().BeOfType<DeviceList>().Subject;
            var feature = list.GetDevice(0).GetFeature(0);
            feature.FeatureDescription.Should().BeEmpty();
            feature.HasInput(InputType.RSSI).Should().BeTrue();
            feature.GetInput(InputType.RSSI).Should().NotBeNull();

            const string readingJson =
                "[{\"InputReading\":{\"Id\":2,\"DeviceIndex\":0,\"FeatureIndex\":0,\"Reading\":{\"Rssi\":{\"Value\":-55}}}}]";

            var reading = _parser.Deserialize(readingJson).Single().Should().BeOfType<InputReading>().Subject;
            reading.GetValue(InputType.RSSI).Should().Be(-55);
            reading.RSSILevel.Should().Be(-55);
        }

        [Test]
        public void TestV3StopMessagesAreRemoved()
        {
            var messageNames = ButtplugUtils.GetAllMessageTypes().Select(t => t.Name).ToList();
            messageNames.Should().NotContain("StopDeviceCmd");
            messageNames.Should().NotContain("StopAllDevices");
        }
    }
}
