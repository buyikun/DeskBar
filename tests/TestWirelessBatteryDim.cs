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

// A failed reader must be published as an incomplete scan. An incomplete HID scan must
// preserve the disconnect grace rather than expiring it on an empty result.
var settingsType = assembly.GetType("DeskBar.Services.AppSettings", throwOnError: true)!;
var normalizeSettings = settingsType.GetMethod("Normalize", BindingFlags.Instance | BindingFlags.NonPublic)
    ?? throw new InvalidOperationException("AppSettings.Normalize not found.");
var mergeHistory = settingsType.GetMethod("MergeWirelessBatteryHistory", BindingFlags.Instance | BindingFlags.NonPublic)
    ?? throw new InvalidOperationException("AppSettings.MergeWirelessBatteryHistory not found.");
var historyEntryType = assembly.GetType("DeskBar.Services.WirelessBatteryHistoryEntry", throwOnError: true)!;
var settings = System.Text.Json.JsonSerializer.Deserialize("{}", settingsType)!;
normalizeSettings.Invoke(settings, null);
var historyDevice = constructor.Invoke(new object[]
    { "test-scan-grace", "Test keyboard", 73, "2.4 GHz", false, "keyboard", true, true, "connected" });
var historyDevices = Array.CreateInstance(deviceType, 1);
historyDevices.SetValue(historyDevice, 0);
mergeHistory.Invoke(settings, new object[] { historyDevices, true });
var history = (System.Collections.IDictionary)settingsType.GetProperty("WirelessBatteryHistory")!.GetValue(settings)!;
var historyEntry = history["test-scan-grace"]!;
var connectedProperty = historyEntryType.GetProperty("IsConnected")!;
var missingSinceProperty = historyEntryType.GetProperty("MissingSinceUtc")!;
var wirelessServiceType = assembly.GetType("DeskBar.Services.WirelessBatteryService", throwOnError: true)!;
var disconnectGrace = (TimeSpan)wirelessServiceType.GetField("DisconnectGrace", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
var expiredMissingSince = DateTime.UtcNow - disconnectGrace - TimeSpan.FromSeconds(1);
missingSinceProperty.SetValue(historyEntry, expiredMissingSince);
mergeHistory.Invoke(settings, new object[] { Array.CreateInstance(deviceType, 0), false });
historyEntry = history["test-scan-grace"]!;
if (!(bool)connectedProperty.GetValue(historyEntry)! ||
    (DateTime?)missingSinceProperty.GetValue(historyEntry) != expiredMissingSince)
    throw new InvalidOperationException("FAIL: incomplete scan advanced or cleared the disconnect grace.");
Console.WriteLine("PASS: incomplete scan preserves the disconnect grace");
mergeHistory.Invoke(settings, new object[] { Array.CreateInstance(deviceType, 0), true });
historyEntry = history["test-scan-grace"]!;
if ((bool)connectedProperty.GetValue(historyEntry)!)
    throw new InvalidOperationException("FAIL: complete scan did not expire an elapsed disconnect grace.");
Console.WriteLine("PASS: complete scan expires an elapsed disconnect grace");

var compxReaderType = assembly.GetType("DeskBar.Services.CompxReceiverBatteryReader", throwOnError: true)!;
var targetMethod = compxReaderType.GetMethod("IsMchoseCollection", BindingFlags.Static | BindingFlags.NonPublic)
    ?? throw new InvalidOperationException("CompX MCHOSE collection gate not found.");
Func<ushort, ushort, ushort, ushort, ushort, ushort, bool> isMchoseCollection =
    (vendor, product, page, usage, inputLength, outputLength) =>
        (bool)targetMethod.Invoke(null, new object[] { vendor, product, page, usage, inputLength, outputLength })!;

if (!isMchoseCollection(0x41E4, 0x2001, 0xFF02, 0x0002, 20, 20) ||
    !isMchoseCollection(0x41E4, 0x2004, 0xFF02, 0x0002, 20, 20) ||
    isMchoseCollection(0x41E4, 0x2002, 0xFF02, 0x0002, 20, 20) ||
    isMchoseCollection(0x5253, 0x2001, 0xFF02, 0x0002, 20, 20) ||
    isMchoseCollection(0x41E4, 0x2001, 0xFF04, 0x0002, 20, 20) ||
    isMchoseCollection(0x41E4, 0x2001, 0xFF02, 0x0002, 19, 20))
    throw new InvalidOperationException("FAIL: MCHOSE reader must be restricted to the sourced VID/PID, collection, and report size.");
Console.WriteLine("PASS: MCHOSE reader is restricted to the known collection");

var requestMethod = compxReaderType.GetMethod("BuildMchoseBatteryRequest", BindingFlags.Static | BindingFlags.NonPublic)
    ?? throw new InvalidOperationException("CompX MCHOSE request builder not found.");
var request = (byte[])requestMethod.Invoke(null, null)!;
if (request.Length != 20 || Convert.ToHexString(request) != "134A01" + new string('0', 32) + "5E")
    throw new InvalidOperationException($"FAIL: MCHOSE request differs from manufacturer frame: {Convert.ToHexString(request)}");
Console.WriteLine("PASS: MCHOSE request matches the captured manufacturer frame");

var parserMethod = compxReaderType.GetMethod("TryParseMchoseBatteryResponse", BindingFlags.Static | BindingFlags.NonPublic)
    ?? throw new InvalidOperationException("CompX MCHOSE response parser not found.");
var capturedResponse = Convert.FromHexString("134A0100026401000000000000000000000000C5");
object?[] parseArguments = { capturedResponse, -1, false };
bool parsed = (bool)parserMethod.Invoke(null, parseArguments)!;
if (!parsed || (int)parseArguments[1]! != 100 || (bool)parseArguments[2]!)
    throw new InvalidOperationException("FAIL: captured MCHOSE 100% off-cable response was not parsed safely.");

var chargingResponse = (byte[])capturedResponse.Clone();
chargingResponse[5] = 50;
chargingResponse[6] = 0x10;
chargingResponse[19] = 0;
for (int i = 0; i < 19; i++) chargingResponse[19] += chargingResponse[i];
parseArguments = new object?[] { chargingResponse, -1, false };
parsed = (bool)parserMethod.Invoke(null, parseArguments)!;
if (!parsed || (int)parseArguments[1]! != 50 || !(bool)parseArguments[2]!)
    throw new InvalidOperationException("FAIL: MCHOSE charging response was not parsed.");

var emptyResponse = (byte[])chargingResponse.Clone();
emptyResponse[5] = 0;
emptyResponse[6] = 0;
emptyResponse[19] = 0;
for (int i = 0; i < 19; i++) emptyResponse[19] += emptyResponse[i];
parseArguments = new object?[] { emptyResponse, -1, false };
parsed = (bool)parserMethod.Invoke(null, parseArguments)!;
if (!parsed || (int)parseArguments[1]! != 0)
    throw new InvalidOperationException("FAIL: valid 0% MCHOSE report was rejected.");

var corruptResponse = (byte[])capturedResponse.Clone();
corruptResponse[19] ^= 0x01;
parseArguments = new object?[] { corruptResponse, -1, false };
if ((bool)parserMethod.Invoke(null, parseArguments)!)
    throw new InvalidOperationException("FAIL: MCHOSE response with a bad checksum was accepted.");
Console.WriteLine("PASS: MCHOSE captured response, charge flag, zero level, and checksum are validated");

var aulaReaderType = assembly.GetType("DeskBar.Services.CompxReceiverBatteryReader", throwOnError: true)!;
var aulaF87Gate = aulaReaderType.GetMethod("IsAulaF87Collection", BindingFlags.Static | BindingFlags.NonPublic)
    ?? throw new InvalidOperationException("AULA F87 receiver gate not found.");
Func<ushort, ushort, ushort, ushort, ushort, ushort, bool> isAulaF87 =
    (vendor, product, page, usage, inputLength, outputLength) =>
        (bool)aulaF87Gate.Invoke(null, new object[] { vendor, product, page, usage, inputLength, outputLength })!;
if (!isAulaF87(0x0C45, 0xFEFC, 0xFF80, 0x0001, 33, 33) ||
    isAulaF87(0x0C45, 0xFEFD, 0xFF80, 0x0001, 33, 33) ||
    isAulaF87(0x38A6, 0x2712, 0xFF80, 0x0001, 33, 33) ||
    isAulaF87(0x0C45, 0xFEFC, 0xFF80, 0x0002, 33, 33) ||
    isAulaF87(0x0C45, 0xFEFC, 0xFF80, 0x0001, 65, 33))
    throw new InvalidOperationException("FAIL: AULA F87 reader must only claim its sourced receiver collection.");
var aulaRequestBuilder = aulaReaderType.GetMethod("BuildAulaF87Request", BindingFlags.Static | BindingFlags.NonPublic)
    ?? throw new InvalidOperationException("AULA F87 request builder not found.");
var aulaRequest = (byte[])aulaRequestBuilder.Invoke(null, null)!;
if (aulaRequest.Length != 33 || aulaRequest[0] != 0 || aulaRequest[1] != 0xAA || aulaRequest[2] != 0x10)
    throw new InvalidOperationException("FAIL: AULA F87 request must be its exact 33-byte 00 AA 10 frame.");
var aulaParser = aulaReaderType.GetMethod("TryParseAulaF87Reply", BindingFlags.Static | BindingFlags.NonPublic)
    ?? throw new InvalidOperationException("AULA F87 response parser not found.");
var aulaReply = new byte[33]; aulaReply[0] = 0x55; aulaReply[1] = 0x10; aulaReply[3] = 0x18; aulaReply[25] = 96;
object?[] aulaArguments = { aulaReply, 33, -1 };
bool parsedAula = (bool)aulaParser.Invoke(null, aulaArguments)!;
if (!parsedAula || (int)aulaArguments[2]! != 96)
    throw new InvalidOperationException("FAIL: AULA F87 full-frame battery level was not parsed.");
aulaReply = new byte[33]; aulaReply[1] = 0x55; aulaReply[2] = 0x10; aulaReply[3] = 0x00; aulaReply[26] = 95;
aulaArguments = new object?[] { aulaReply, 33, -1 };
parsedAula = (bool)aulaParser.Invoke(null, aulaArguments)!;
if (!parsedAula || (int)aulaArguments[2]! != 95)
    throw new InvalidOperationException("FAIL: AULA F87 incremental reply without report-ID prefix was not parsed.");
Console.WriteLine("PASS: AULA F87 exact collection, 33-byte request, and both sourced reply forms are validated");

var hyperXReaderType = assembly.GetType("DeskBar.Services.HyperXHidBatteryReader", throwOnError: true)!;
var isCloudFlightMethod = hyperXReaderType.GetMethod("IsCloudFlightDevice", BindingFlags.Static | BindingFlags.NonPublic)
    ?? throw new InvalidOperationException("HyperX Cloud Flight device gate not found.");
Func<ushort, ushort, bool> isCloudFlight = (vendor, product) =>
    (bool)isCloudFlightMethod.Invoke(null, new object[] { vendor, product })!;
if (!isCloudFlight(0x0951, 0x16C4) || !isCloudFlight(0x0951, 0x1723) ||
    !isCloudFlight(0x0951, 0x1749) || !isCloudFlight(0x03F0, 0x0E90) || isCloudFlight(0x0951, 0x1724))
    throw new InvalidOperationException("FAIL: Cloud Flight reader must only claim the reference-verified receiver IDs.");
Console.WriteLine("PASS: Cloud Flight reader is restricted to verified receiver IDs");

var flightRequestMethod = hyperXReaderType.GetMethod("BuildCloudFlightRequest", BindingFlags.Static | BindingFlags.NonPublic)
    ?? throw new InvalidOperationException("Cloud Flight request builder not found.");
var flightRequest = (byte[])flightRequestMethod.Invoke(null, null)!;
if (flightRequest.Length != 20 || Convert.ToHexString(flightRequest) != "21FF05" + new string('0', 34))
    throw new InvalidOperationException($"FAIL: Cloud Flight request differs from the reference frame: {Convert.ToHexString(flightRequest)}");
Console.WriteLine("PASS: Cloud Flight request matches the captured 20-byte exchange");

var flightParser = hyperXReaderType.GetMethod("TryParseCloudFlightReply", BindingFlags.Static | BindingFlags.NonPublic)
    ?? throw new InvalidOperationException("Cloud Flight response parser not found.");
byte[] flightReply = new byte[15];
flightReply[3] = 0x0E; flightReply[4] = 0xD8; // 3800 mV -> 55% in HaloBattery's polynomial curve
object?[] flightArguments = { flightReply, 15, null, false };
bool validFlight = (bool)flightParser.Invoke(null, flightArguments)!;
if (!validFlight || (int)flightArguments[2]! != 55 || (bool)flightArguments[3]!)
    throw new InvalidOperationException("FAIL: Cloud Flight 3800 mV response did not match the reference curve.");

flightReply = new byte[20];
flightReply[3] = 0x10; flightReply[4] = 0x0C;
flightArguments = new object?[] { flightReply, 20, null, false };
validFlight = (bool)flightParser.Invoke(null, flightArguments)!;
if (!validFlight || flightArguments[2] is not null || !(bool)flightArguments[3]!)
    throw new InvalidOperationException("FAIL: Cloud Flight charging response must not fabricate a percentage.");

flightArguments = new object?[] { new byte[21], 21, null, false };
if ((bool)flightParser.Invoke(null, flightArguments)!)
    throw new InvalidOperationException("FAIL: Cloud Flight parser accepted an undocumented report length.");
Console.WriteLine("PASS: Cloud Flight response lengths, voltage curve, and charging threshold are validated");

var isCloudClassicMethod = hyperXReaderType.GetMethod("IsCloudClassicDevice", BindingFlags.Static | BindingFlags.NonPublic)
    ?? throw new InvalidOperationException("HyperX Cloud II / Stinger 2 device gate not found.");
Func<ushort, ushort, bool> isCloudClassic = (vendor, product) =>
    (bool)isCloudClassicMethod.Invoke(null, new object[] { vendor, product })!;
if (!isCloudClassic(0x03F0, 0x0696) || !isCloudClassic(0x03F0, 0x018B) ||
    !isCloudClassic(0x03F0, 0x0D93) || isCloudClassic(0x0951, 0x1718) ||
    isCloudClassic(0x03F0, 0x0D92))
    throw new InvalidOperationException("FAIL: Cloud II / Stinger 2 reader must only claim the sourced HP receiver IDs.");

var classicRequestMethod = hyperXReaderType.GetMethod("BuildCloudClassicRequest", BindingFlags.Static | BindingFlags.NonPublic)
    ?? throw new InvalidOperationException("HyperX classic request builder not found.");
foreach (int outputLength in new[] { 20, 52 })
{
    var classicRequest = (byte[])classicRequestMethod.Invoke(null, new object[] { outputLength, (byte)0x02 })!;
    if (classicRequest.Length != outputLength || Convert.ToHexString(classicRequest.AsSpan(0, 5)) != "06FFBB0200")
        throw new InvalidOperationException("FAIL: HyperX Cloud II / Stinger 2 request frame is incorrect.");
}
try
{
    classicRequestMethod.Invoke(null, new object[] { 52, (byte)0x04 });
    throw new InvalidOperationException("FAIL: HyperX reader accepted a command outside the read-only whitelist.");
}
catch (System.Reflection.TargetInvocationException ex) when (ex.InnerException is ArgumentOutOfRangeException) { }

var classicParser = hyperXReaderType.GetMethod("TryParseCloudClassicResponse", BindingFlags.Static | BindingFlags.NonPublic)
    ?? throw new InvalidOperationException("HyperX classic response parser not found.");
var classicReply = new byte[20];
classicReply[0] = 0x06; classicReply[1] = 0xFF; classicReply[2] = 0xBB; classicReply[3] = 0x02; classicReply[7] = 66;
object?[] classicArguments = { classicReply, 20, (byte)0x02, (byte)0 };
bool parsedClassic = (bool)classicParser.Invoke(null, classicArguments)!;
if (!parsedClassic || (byte)classicArguments[3]! != 66)
    throw new InvalidOperationException("FAIL: HyperX battery response byte 7 was not parsed.");
classicReply[3] = 0x03; classicReply[4] = 0x02;
classicArguments = new object?[] { classicReply, 20, (byte)0x03, (byte)0 };
parsedClassic = (bool)classicParser.Invoke(null, classicArguments)!;
if (!parsedClassic || (byte)classicArguments[3]! != 2)
    throw new InvalidOperationException("FAIL: HyperX full-charge status was not parsed.");
classicReply[3] = 0x02;
classicArguments = new object?[] { classicReply, 20, (byte)0x03, (byte)0 };
if ((bool)classicParser.Invoke(null, classicArguments)!)
    throw new InvalidOperationException("FAIL: HyperX parser accepted a response for a different command.");
Console.WriteLine("PASS: HyperX Cloud II / Stinger 2 allowlist, report sizes, and response echoes are validated");

var isCloudAlpha2Method = hyperXReaderType.GetMethod("IsCloudAlpha2Device", BindingFlags.Static | BindingFlags.NonPublic)
    ?? throw new InvalidOperationException("HyperX Cloud Alpha 2 device gate not found.");
if (!(bool)isCloudAlpha2Method.Invoke(null, new object[] { (ushort)0x03F0, (ushort)0x08BE })! ||
    (bool)isCloudAlpha2Method.Invoke(null, new object[] { (ushort)0x03F0, (ushort)0x0ABE })! ||
    (bool)isCloudAlpha2Method.Invoke(null, new object[] { (ushort)0x0951, (ushort)0x08BE })!)
    throw new InvalidOperationException("FAIL: Cloud Alpha 2 must claim only the sourced Wireless Controller function, not Wireless Chat.");
var alpha2RequestMethod = hyperXReaderType.GetMethod("BuildCloudAlpha2Request", BindingFlags.Static | BindingFlags.NonPublic)
    ?? throw new InvalidOperationException("Cloud Alpha 2 request builder not found.");
var alpha2Request = (byte[])alpha2RequestMethod.Invoke(null, null)!;
if (alpha2Request.Length != 64 || Convert.ToHexString(alpha2Request.AsSpan(0, 2)) != "5002")
    throw new InvalidOperationException("FAIL: Cloud Alpha 2 read request must be the sourced 64-byte 50 02 frame.");
var alpha2Parser = hyperXReaderType.GetMethod("TryParseCloudAlpha2Response", BindingFlags.Static | BindingFlags.NonPublic)
    ?? throw new InvalidOperationException("Cloud Alpha 2 response parser not found.");
var alpha2Reply = new byte[64]; alpha2Reply[0] = 0x51; alpha2Reply[1] = 0x02; alpha2Reply[2] = 67; alpha2Reply[6] = 0x80;
object?[] alpha2Arguments = { alpha2Reply, 64, -1, false };
bool parsedAlpha2 = (bool)alpha2Parser.Invoke(null, alpha2Arguments)!;
if (!parsedAlpha2 || (int)alpha2Arguments[2]! != 67 || !(bool)alpha2Arguments[3]!)
    throw new InvalidOperationException("FAIL: Cloud Alpha 2 level/charge flags were not parsed.");
alpha2Reply[2] = 101;
alpha2Arguments = new object?[] { alpha2Reply, 64, -1, false };
if ((bool)alpha2Parser.Invoke(null, alpha2Arguments)!)
    throw new InvalidOperationException("FAIL: Cloud Alpha 2 parser accepted a percentage above 100.");
Console.WriteLine("PASS: HyperX Cloud Alpha 2 exact function gate, query frame and reply are validated");

var isKingstonCloudIIMethod = hyperXReaderType.GetMethod("IsKingstonCloudII", BindingFlags.Static | BindingFlags.NonPublic)
    ?? throw new InvalidOperationException("Kingston Cloud II device gate not found.");
if (!(bool)isKingstonCloudIIMethod.Invoke(null, new object[] { (ushort)0x0951, (ushort)0x1718 })! ||
    (bool)isKingstonCloudIIMethod.Invoke(null, new object[] { (ushort)0x03F0, (ushort)0x1718 })!)
    throw new InvalidOperationException("FAIL: Kingston Cloud II reader must only claim its sourced USB product ID.");
var kingstonRequestMethod = hyperXReaderType.GetMethod("BuildKingstonCloudIIRequest", BindingFlags.Static | BindingFlags.NonPublic)
    ?? throw new InvalidOperationException("Kingston Cloud II request builder not found.");
var kingstonRequest = (byte[])kingstonRequestMethod.Invoke(null, new object[] { (byte)0x02 })!;
if (kingstonRequest.Length != 62 || Convert.ToHexString(kingstonRequest.AsSpan(0, 17)) != "060002009A0000684A8E0A000000BB0200")
    throw new InvalidOperationException("FAIL: Kingston Cloud II battery request does not match sourced 62-byte frame.");
var kingstonParser = hyperXReaderType.GetMethod("TryParseKingstonCloudIIResponse", BindingFlags.Static | BindingFlags.NonPublic)
    ?? throw new InvalidOperationException("Kingston Cloud II response parser not found.");
var kingstonReply = new byte[64]; kingstonReply[0] = 0x0B; kingstonReply[2] = 0xBB; kingstonReply[3] = 0x02; kingstonReply[7] = 48;
object?[] kingstonArguments = { kingstonReply, 64, (byte)0x02, (byte)0 };
bool parsedKingston = (bool)kingstonParser.Invoke(null, kingstonArguments)!;
if (!parsedKingston || (byte)kingstonArguments[3]! != 48)
    throw new InvalidOperationException("FAIL: Kingston Cloud II battery reply was not matched by its command echo.");
kingstonReply[3] = 0x03; kingstonReply[4] = 0x02;
kingstonArguments = new object?[] { kingstonReply, 64, (byte)0x03, (byte)0 };
parsedKingston = (bool)kingstonParser.Invoke(null, kingstonArguments)!;
if (!parsedKingston || (byte)kingstonArguments[3]! != 2)
    throw new InvalidOperationException("FAIL: Kingston Cloud II charging reply was not decoded.");
Console.WriteLine("PASS: Kingston Cloud II exact ID, 62-byte request and response command markers are validated");

var logiReaderType = assembly.GetType("DeskBar.Services.LogitechHidppBatteryReader", throwOnError: true)!;
var supportsLogitech = logiReaderType.GetMethod("SupportsProduct", BindingFlags.Static | BindingFlags.NonPublic)
    ?? throw new InvalidOperationException("Logitech receiver allowlist not found.");
Func<ushort, ushort, bool> supportsReceiver = (vendor, product) =>
    (bool)supportsLogitech.Invoke(null, new object[] { vendor, product })!;
if (!supportsReceiver(0x046D, 0xC52B) || !supportsReceiver(0x046D, 0xC532) ||
    !supportsReceiver(0x046D, 0xC548) || !supportsReceiver(0x046D, 0xC547) ||
    !supportsReceiver(0x046D, 0xC54F) || supportsReceiver(0x046D, 0xC539) ||
    supportsReceiver(0x046D, 0x0AC4) || supportsReceiver(0x1234, 0xC52B))
    throw new InvalidOperationException("FAIL: Logitech HID++ reader must keep its exact USB receiver allowlist.");
Console.WriteLine("PASS: Logitech HID++ reader is limited to known receiver IDs");

var channelType = assembly.GetType("DeskBar.Services.HidBatteryChannel", throwOnError: true)!;
var channelConstructor = channelType.GetConstructor(new[]
    { typeof(string), typeof(Guid), typeof(ushort), typeof(ushort), typeof(ushort), typeof(ushort), typeof(ushort), typeof(ushort) })
    ?? throw new InvalidOperationException("HID channel metadata constructor not found.");
var receiverKeyMethod = logiReaderType.GetMethod("GetReceiverKey", BindingFlags.Static | BindingFlags.NonPublic)
    ?? throw new InvalidOperationException("Logitech physical receiver grouping helper not found.");
object MakeLogitechChannel(string path) => channelConstructor.Invoke(new object[]
{
    path, Guid.Empty, (ushort)0x046D, (ushort)0xC52B, (ushort)0xFF00, (ushort)0x0001, (ushort)7, (ushort)7
});
var shortCollection = MakeLogitechChannel(@"\\?\HID#VID_046D&PID_C52B&MI_02&Col01#7&1234abcd&0&0000#{4d1e55b2-f16f-11cf-88cb-001111000030}");
var longCollection = MakeLogitechChannel(@"\\?\HID#VID_046D&PID_C52B&MI_02&Col02#7&1234abcd&0&0001#{4d1e55b2-f16f-11cf-88cb-001111000030}");
var otherReceiver = MakeLogitechChannel(@"\\?\HID#VID_046D&PID_C52B&MI_02&Col01#7&9876fedc&0&0000#{4d1e55b2-f16f-11cf-88cb-001111000030}");
string keyShort = (string)receiverKeyMethod.Invoke(null, new[] { shortCollection })!;
string keyLong = (string)receiverKeyMethod.Invoke(null, new[] { longCollection })!;
string keyOther = (string)receiverKeyMethod.Invoke(null, new[] { otherReceiver })!;
if (!StringComparer.OrdinalIgnoreCase.Equals(keyShort, keyLong) ||
    StringComparer.OrdinalIgnoreCase.Equals(keyShort, keyOther))
    throw new InvalidOperationException("FAIL: Logitech short/long collections must group per physical receiver, not by collection number.");
Console.WriteLine("PASS: Logitech short/long collections group by physical receiver without merging two identical receivers");

var logiRequestBuilder = logiReaderType.GetMethod("BuildRequest", BindingFlags.Static | BindingFlags.NonPublic)
    ?? throw new InvalidOperationException("Logitech HID++ request builder not found.");
var logiRequest = (byte[])logiRequestBuilder.Invoke(null, new object?[] { (byte)2, (byte)0, (byte)0, (byte)0x0A, new byte[] { 0x10, 0x04 } })!;
if (logiRequest.Length != 20 || Convert.ToHexString(logiRequest.AsSpan(0, 6)) != "1102000A1004")
    throw new InvalidOperationException($"FAIL: Logitech HID++ feature lookup frame is wrong: {Convert.ToHexString(logiRequest.AsSpan(0, 6))}");
Console.WriteLine("PASS: Logitech HID++ request builder pins slot, feature and software ID");

var logiReplyParser = logiReaderType.GetMethod("TryParseReply", BindingFlags.Static | BindingFlags.NonPublic)
    ?? throw new InvalidOperationException("Logitech HID++ response matcher not found.");
var goodLogiReply = new byte[20];
goodLogiReply[0] = 0x11; goodLogiReply[1] = 0x02; goodLogiReply[2] = 0x06; goodLogiReply[3] = 0x1A;
goodLogiReply[4] = 0x64;
object?[] logiReplyArgs = { goodLogiReply, 20, (byte)2, (byte)6, (byte)0x1A, null, (byte)0, (byte)0 };
bool matchedLogi = (bool)logiReplyParser.Invoke(null, logiReplyArgs)!;
if (!matchedLogi || ((byte[])logiReplyArgs[5]!).Length != 16 ||
    (byte)logiReplyArgs[6]! != 0 || (byte)logiReplyArgs[7]! != 0)
    throw new InvalidOperationException("FAIL: valid Logitech HID++ reply was not matched.");

foreach (var wrong in new[]
{
    (Frame: (byte[])goodLogiReply.Clone(), Length: 20, Slot: (byte)3, Feature: (byte)6, Function: (byte)0x1A),
    (Frame: (byte[])goodLogiReply.Clone(), Length: 20, Slot: (byte)2, Feature: (byte)6, Function: (byte)0x1B),
    (Frame: (byte[])goodLogiReply.Clone(), Length: 19, Slot: (byte)2, Feature: (byte)6, Function: (byte)0x1A)
})
{
    logiReplyArgs = new object?[] { wrong.Frame, wrong.Length, wrong.Slot, wrong.Feature, wrong.Function, null, (byte)0, (byte)0 };
    if ((bool)logiReplyParser.Invoke(null, logiReplyArgs)!)
        throw new InvalidOperationException("FAIL: mismatched or truncated Logitech HID++ reply was accepted.");
}

var shortLogiError = new byte[] { 0x10, 0x02, 0x8F, 0x06, 0x1A, 0x08, 0x00 };
logiReplyArgs = new object?[] { shortLogiError, 7, (byte)2, (byte)6, (byte)0x1A, null, (byte)0, (byte)0 };
matchedLogi = (bool)logiReplyParser.Invoke(null, logiReplyArgs)!;
if (!matchedLogi || (byte)logiReplyArgs[6]! != 0x8F || (byte)logiReplyArgs[7]! != 0x08)
    throw new InvalidOperationException("FAIL: matching Logitech HID++ 1.0 receiver error was not recognized.");
Console.WriteLine("PASS: Logitech HID++ reply matching rejects stale traffic and recognizes short receiver errors");

var logiIdentityParser = logiReaderType.GetMethod("TryParseIdentity", BindingFlags.Static | BindingFlags.NonPublic)
    ?? throw new InvalidOperationException("Logitech identity parser not found.");
byte[] deviceInfo = { 0x01, 0x01, 0x02, 0x03, 0x04, 0x00, 0x00, 0x21, 0x22, 0x23, 0x24, 0x25, 0x26 };
object?[] identityArgs = { deviceInfo, null };
bool hasIdentity = (bool)logiIdentityParser.Invoke(null, identityArgs)!;
if (!hasIdentity || (string)identityArgs[1]! != "logi:212223242526:01020304")
    throw new InvalidOperationException("FAIL: Logitech unit/model identity was not constructed correctly.");
foreach (byte invalidByte in new byte[] { 0x00, 0xFF })
{
    var invalidIdentity = (byte[])deviceInfo.Clone();
    Array.Fill(invalidIdentity, invalidByte, 1, 4);
    identityArgs = new object?[] { invalidIdentity, null };
    if ((bool)logiIdentityParser.Invoke(null, identityArgs)!)
        throw new InvalidOperationException("FAIL: Logitech identity parser accepted an invalid unit ID.");
}
Console.WriteLine("PASS: Logitech device identity requires a valid unit ID");
var fallbackIdentityMethod = logiReaderType.GetMethod("BuildFallbackIdentity", BindingFlags.Static | BindingFlags.NonPublic)
    ?? throw new InvalidOperationException("Logitech receiver-slot fallback identity builder not found.");
string fallbackOne = (string)fallbackIdentityMethod.Invoke(null, new object[] { "046D:C52B:7&AAAA&0", (byte)1 })!;
string fallbackTwo = (string)fallbackIdentityMethod.Invoke(null, new object[] { "046D:C52B:7&BBBB&0", (byte)1 })!;
string fallbackSlotTwo = (string)fallbackIdentityMethod.Invoke(null, new object[] { "046D:C52B:7&AAAA&0", (byte)2 })!;
if (fallbackOne == fallbackTwo || fallbackOne == fallbackSlotTwo)
    throw new InvalidOperationException("FAIL: Logitech fallback identity must distinguish physical receivers and paired slots.");
Console.WriteLine("PASS: Logitech fallback identity distinguishes receivers and slots");

var unifiedParser = logiReaderType.GetMethod("TryParseUnifiedBattery", BindingFlags.Static | BindingFlags.NonPublic)
    ?? throw new InvalidOperationException("Logitech unified battery parser not found.");
object?[] batteryArgs = { new byte[] { 73, 4, 0 }, -1, false };
bool parsedBattery = (bool)unifiedParser.Invoke(null, batteryArgs)!;
if (!parsedBattery || (int)batteryArgs[1]! != 73 || (bool)batteryArgs[2]!)
    throw new InvalidOperationException("FAIL: Logitech Unified Battery percent/status parse is incorrect.");
batteryArgs = new object?[] { new byte[] { 0, 4, 1 }, -1, false };
parsedBattery = (bool)unifiedParser.Invoke(null, batteryArgs)!;
if (!parsedBattery || (int)batteryArgs[1]! != 50 || !(bool)batteryArgs[2]!)
    throw new InvalidOperationException("FAIL: Logitech level flags fallback is incorrect.");
Console.WriteLine("PASS: Logitech Unified Battery percentage and level-flag parsing are validated");

var knownHidReaderType = assembly.GetType("DeskBar.Services.KnownHidBatteryReader", throwOnError: true)!;
var knownHidGate = knownHidReaderType.GetMethod("SupportsProduct", BindingFlags.Static | BindingFlags.NonPublic)
    ?? throw new InvalidOperationException("Additional known-HID allowlist not found.");
Func<ushort, ushort, bool> supportsKnownHid = (vendor, product) =>
    (bool)knownHidGate.Invoke(null, new object[] { vendor, product })!;
if (!supportsKnownHid(0x3837, 0x6045) || !supportsKnownHid(0x291D, 0x385D) ||
    !supportsKnownHid(0x3142, 0x00C3) || !supportsKnownHid(0x35BB, 0xA00B) ||
    supportsKnownHid(0x3837, 0x6046) || supportsKnownHid(0x3142, 0x00C4) ||
    supportsKnownHid(0x291D, 0x385C) || supportsKnownHid(0x35BB, 0xA228))
    throw new InvalidOperationException("FAIL: additional HID protocol reader must use exact VID/PID allowlists.");
var knownCollectionGate = knownHidReaderType.GetMethod("IsSupportedCollection", BindingFlags.Static | BindingFlags.NonPublic)
    ?? throw new InvalidOperationException("Additional known-HID collection gate not found.");
object MakeKnownHidChannel(string path, ushort vendor, ushort product, ushort page, ushort usage, ushort input, ushort output) =>
    channelConstructor.Invoke(new object[] { path, Guid.Empty, vendor, product, page, usage, input, output });
if (!(bool)knownCollectionGate.Invoke(null, new[] { MakeKnownHidChannel("mchose", 0x3837, 0x6045, 0xFF90, 0x0001, 64, 64) })! ||
    !(bool)knownCollectionGate.Invoke(null, new[] { MakeKnownHidChannel("hecate", 0x35BB, 0xA00B, 0xFF02, 0x0002, 64, 64) })! ||
    (bool)knownCollectionGate.Invoke(null, new[] { MakeKnownHidChannel("wrong-usage", 0x3837, 0x6045, 0xFF02, 0x0002, 64, 64) })! ||
    (bool)knownCollectionGate.Invoke(null, new[] { MakeKnownHidChannel("wrong-size", 0x35BB, 0xA00B, 0xFF02, 0x0002, 63, 64) })!)
    throw new InvalidOperationException("FAIL: additional known-HID reader must require the sourced usage and 64-byte report shape.");
var knownRequestBuilder = knownHidReaderType.GetMethod("BuildRequest", BindingFlags.Static | BindingFlags.NonPublic)
    ?? throw new InvalidOperationException("Additional known-HID request builder not found.");
var mchoseStatusRequest = (byte[])knownRequestBuilder.Invoke(null, new object[] { (ushort)0x3837, (ushort)0x6045 })!;
var fifineStatusRequest = (byte[])knownRequestBuilder.Invoke(null, new object[] { (ushort)0x3142, (ushort)0x00C3 })!;
var hecateRequest = (byte[])knownRequestBuilder.Invoke(null, new object[] { (ushort)0x35BB, (ushort)0xA00B })!;
if (mchoseStatusRequest.Length != 64 || Convert.ToHexString(mchoseStatusRequest.AsSpan(0, 4)) != "55650100" ||
    fifineStatusRequest.Length != 64 || Convert.ToHexString(fifineStatusRequest.AsSpan(0, 4)) != "55650100" ||
    hecateRequest.Length != 64 || Convert.ToHexString(hecateRequest.AsSpan(0, 4)) != "D035BB01")
    throw new InvalidOperationException("FAIL: MCHOSE/FIFINE status read requests must match their sourced 64-byte forms.");
var knownParser = knownHidReaderType.GetMethod("TryParseResponse", BindingFlags.Static | BindingFlags.NonPublic)
    ?? throw new InvalidOperationException("Additional known-HID status parser not found.");
var mchoseStatusReply = new byte[64]; mchoseStatusReply[0] = 0x55; mchoseStatusReply[1] = 0x65; mchoseStatusReply[2] = 72; mchoseStatusReply[3] = 3;
object?[] knownArgs = { mchoseStatusReply, 64, -1, false };
bool parsedKnownHid = (bool)knownParser.Invoke(null, knownArgs)!;
if (!parsedKnownHid || (int)knownArgs[2]! != 72 || !(bool)knownArgs[3]!)
    throw new InvalidOperationException("FAIL: MCHOSE/FIFINE charging state reply was not parsed.");
mchoseStatusReply[3] = 26;
knownArgs = new object?[] { mchoseStatusReply, 64, -1, false };
if ((bool)knownParser.Invoke(null, knownArgs)!)
    throw new InvalidOperationException("FAIL: known HID parser accepted an asleep status response.");
var hecateParser = knownHidReaderType.GetMethod("TryParseHecateResponse", BindingFlags.Static | BindingFlags.NonPublic)
    ?? throw new InvalidOperationException("HECATE G5 Max parser not found.");
var hecateReply = new byte[64]; hecateReply[0] = 0xD0; hecateReply[1] = 0x35; hecateReply[2] = 0xBB;
hecateReply[3] = 0x0A; hecateReply[5] = 1; hecateReply[6] = 88; hecateReply[7] = 1;
knownArgs = new object?[] { hecateReply, 64, -1, false };
parsedKnownHid = (bool)hecateParser.Invoke(null, knownArgs)!;
if (!parsedKnownHid || (int)knownArgs[2]! != 88 || !(bool)knownArgs[3]!)
    throw new InvalidOperationException("FAIL: HECATE G5 Max receiver response was not decoded.");
hecateReply[0] = 0xE0;
knownArgs = new object?[] { hecateReply, 64, -1, false };
if ((bool)hecateParser.Invoke(null, knownArgs)!)
    throw new InvalidOperationException("FAIL: HECATE G5 Max reader accepted a cable response on the receiver path.");
Console.WriteLine("PASS: additional MCHOSE/FIFINE status and HECATE receiver protocol allowlists, request and parser are validated");
