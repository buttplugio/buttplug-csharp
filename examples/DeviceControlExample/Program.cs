// Buttplug C# - Device Control Example
//
// This example demonstrates how to send commands to devices,
// query device capabilities, and use the command builder API.

using Buttplug.Client;
using Buttplug.Core.Messages;

var client = new ButtplugClient("Device Control Example");

// Connect and scan for devices
await client.ConnectAsync("ws://127.0.0.1:12345");
await client.StartScanningAsync();
Console.WriteLine("Turn on a device, then press Enter...");
Console.ReadLine();
await client.StopScanningAsync();

// Check if we have any devices
if (client.Devices.Length == 0)
{
    Console.WriteLine("No devices found. Exiting.");
    await client.DisconnectAsync();
    return;
}

// Get the first device
var device = client.Devices[0];
Console.WriteLine($"\nUsing device: {device.Name}");

// Show what output and input types this device supports
Console.WriteLine("\nSupported output types:");
foreach (var feature in device.Features.Values)
{
    foreach (var outputType in feature.OutputTypes)
    {
        Console.WriteLine($"  - {outputType} (Feature {feature.FeatureIndex}: {feature.FeatureDescription})");
    }
}

Console.WriteLine("\nSupported input types:");
foreach (var feature in device.Features.Values)
{
    foreach (var inputType in feature.InputTypes)
    {
        Console.WriteLine($"  - {inputType} (Feature {feature.FeatureIndex}: {feature.FeatureDescription})");
    }
}

// Check for vibration support and demonstrate commands
if (device.HasOutput(OutputType.Vibrate))
{
    var vibrateFeatures = device.GetFeaturesWithOutput(OutputType.Vibrate).ToList();
    Console.WriteLine($"\nDevice has {vibrateFeatures.Count} vibrator(s).");

    // Method 1: Use the convenience extension method
    await device.RunOutputAsync(DeviceOutput.Vibrate.Percent(0.5));
    await Task.Delay(1000);

    // Method 2: Use the command builder API for more control
    await device.RunOutputAsync(DeviceOutput.Vibrate.Percent(0.75));
    await Task.Delay(1000);

    // Method 3: Send command to a specific feature
    if (vibrateFeatures.Count > 0)
    {
        var firstVibrator = vibrateFeatures[0];
        await device.RunOutputAsync(firstVibrator.FeatureIndex, DeviceOutput.Vibrate.Percent(0.25));
        await Task.Delay(1000);
    }

    // Stop the device
    await device.StopAsync();
}
else
{
    Console.WriteLine("\nDevice does not support vibration.");
}

// Demonstrate other output types if available
if (device.HasOutput(OutputType.Rotate))
{
    await device.RunOutputAsync(DeviceOutput.Rotate.Percent(0.5));
    await Task.Delay(1000);
    await device.StopAsync();
}

if (device.HasOutput(OutputType.Position))
{
    await device.RunOutputAsync(DeviceOutput.PositionWithDuration.Percent(1.0, 500));
    await Task.Delay(1000);
    await device.RunOutputAsync(DeviceOutput.PositionWithDuration.Percent(0.0, 500));
}

// Read battery level if supported
if (device.HasInput(InputType.Battery))
{
    var battery = await device.BatteryAsync();
    Console.WriteLine($"Battery: {battery * 100:F0}%");
}

// Select a specific sensor feature that supports the desired input command
foreach (var feature in device.GetFeaturesWithInput(InputType.Pressure))
{
    if (feature.HasInput(InputType.Pressure, InputCommandType.Subscribe))
    {
        await feature.RunInputAsync(DeviceInput.Pressure.Subscribe());
        Console.WriteLine($"Subscribed to pressure updates on Feature {feature.FeatureIndex}.");
    }
}

Console.WriteLine("\nPress Enter to disconnect...");
Console.ReadLine();

// Disconnect - this automatically stops all devices
await client.DisconnectAsync();
Console.WriteLine("Disconnected.");
