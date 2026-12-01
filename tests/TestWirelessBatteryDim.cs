using System.Reflection;

var assembly = Assembly.Load("DeskBar");
var deviceType = assembly.GetType("DeskBar.Services.WirelessBatteryDevice", throwOnError: true)!;
var constructor = deviceType.GetConstructor(
    BindingFlags.Instance | BindingFlags.NonPublic,
    binder: null,
    types: new[] { typeof(string), typeof(string), typeof(int), typeof(string), typeof(bool), typeof(string), typeof(bool), typeof(bool), typeof(string) },
    modifiers: null) ?? throw new InvalidOperationException("WirelessBatteryDevice constructor not found.");
var isDimmed = deviceType.GetProperty("IsDimmed", BindingFlags.Instance | BindingFlags.NonPublic)
    ?? throw new InvalidOperationException("WirelessBatteryDevice.IsDimmed not found.");

var cases = new[]
{
    (Connected: true, Stale: false, ExpectedDimmed: false, Name: "connected and fresh stays bright"),
    (Connected: false, Stale: false, ExpectedDimmed: true, Name: "disconnected but fresh is dimmed"),
    (Connected: true, Stale: true, ExpectedDimmed: true, Name: "connected but stale is dimmed"),
};

foreach (var test in cases)
{
    var device = constructor.Invoke(new object[]
    {
        "test-device", "Test headset", 68, "Bluetooth", test.Stale, "headset", test.Connected, true, "always"
    });
    var actual = (bool)isDimmed.GetValue(device)!;
    if (actual != test.ExpectedDimmed)
        throw new InvalidOperationException($"FAIL: {test.Name}; expected {test.ExpectedDimmed}, got {actual}.");
    Console.WriteLine($"PASS: {test.Name}");
}
