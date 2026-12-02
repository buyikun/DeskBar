using System;
using System.Collections.Generic;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32.SafeHandles;

namespace DeskBar.Services;

/// <summary>Cloud Alpha Wireless 与 Cloud Flight 接收器的型号白名单电量查询。</summary>
internal static class HyperXHidBatteryReader
{
    private const ushort HpVendorId = 0x03F0;
    private const ushort CloudAlphaWirelessProductId = 0x098D;
    private const ushort CloudAlpha2ProductId = 0x08BE;
    private const ushort KingstonVendorId = 0x0951;
    private const ushort KingstonCloudIIProductId = 0x1718;
    private const ushort KingstonUsagePage = 0xFF13;
    private const ushort KingstonUsage = 0x0001;
    private const int KingstonReportLength = 62;
    private const int KingstonReadLength = 64;
    private const int MaxReportLength = 4096;
    private const int CloudAlpha2ReportLength = 64;
    private const ushort CloudAlpha2UsagePage = 0xFF13;
    private const ushort CloudAlpha2Usage = 0xFF00;
    private const int QueryTimeoutMs = 1000;
    private const int CloudFlightOutputLength = 20;
    private const int CloudClassicReplyLength = 20;
    private const ushort CloudClassicUsagePage = 0xFF90;
    private const ushort CloudClassicUsage = 0x0303;

    internal static async Task<IReadOnlyList<WirelessBatteryDevice>> ReadAsync(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        // SetupAPI 枚举会同步访问驱动，调用方即便在 UI 线程进入也不会在这里执行枚举。
        var collections = await Task.Run(() => EnumerateCollections(cancellationToken), cancellationToken).ConfigureAwait(false);
        var results = new List<WirelessBatteryDevice>();
        var found = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var collection in collections)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (found.Contains(collection.Identity)) continue;
            try
            {
                using var handle = CreateFileW(collection.Path, 0xC0000000, 3, IntPtr.Zero, 3, 0x40000000, IntPtr.Zero);
                if (handle.IsInvalid) continue;
                using var stream = new FileStream(handle, FileAccess.ReadWrite, 1, isAsync: true);

                if (IsCloudFlightDevice(collection.VendorId, collection.ProductId))
                {
                    var flight = await QueryCloudFlightAsync(stream, collection, cancellationToken).ConfigureAwait(false);
                    if (flight is null) continue;
                    string connection = flight.Value.Charging
                        ? "2.4 GHz 接收器 · 充电 · 电量未知"
                        : "2.4 GHz 接收器 · 电压估算";
                    results.Add(new WirelessBatteryDevice(collection.Identity, "HyperX Cloud Flight Wireless",
                        flight.Value.Percent ?? -1, connection, false, "headset"));
                    found.Add(collection.Identity);
                    continue;
                }

                if (IsKingstonCloudII(collection.VendorId, collection.ProductId))
                {
                    var kingston = await QueryKingstonCloudIIAsync(stream, collection, cancellationToken).ConfigureAwait(false);
                    if (kingston is null) continue;
                    results.Add(new WirelessBatteryDevice(collection.Identity, "HyperX Cloud II Wireless",
                        kingston.Value.Percent, kingston.Value.Charging ? "2.4 GHz 接收器 · 充电" : "2.4 GHz 接收器", false, "headset"));
                    found.Add(collection.Identity);
                    continue;
                }

                if (IsCloudAlpha2Device(collection.VendorId, collection.ProductId))
                {
                    var alpha2 = await QueryCloudAlpha2Async(stream, collection, cancellationToken).ConfigureAwait(false);
                    if (alpha2 is null) continue;
                    results.Add(new WirelessBatteryDevice(collection.Identity, "HyperX Cloud Alpha 2",
                        alpha2.Value.Percent, alpha2.Value.Charging ? "2.4 GHz 接收器 · 充电" : "2.4 GHz 接收器", false, "headset"));
                    found.Add(collection.Identity);
                    continue;
                }

                if (TryGetCloudClassicSpec(collection.VendorId, collection.ProductId, out string classicName, out int outputLength))
                {
                    var batteryReply = await QueryCloudClassicAsync(stream, collection, outputLength, 0x02, cancellationToken).ConfigureAwait(false);
                    if (batteryReply is null || !TryParseCloudClassicResponse(batteryReply, batteryReply.Length, 0x02, out byte level) || level > 100)
                        continue;

                    bool charging = false;
                    var chargeReply = await QueryCloudClassicAsync(stream, collection, outputLength, 0x03, cancellationToken).ConfigureAwait(false);
                    if (chargeReply is not null && TryParseCloudClassicResponse(chargeReply, chargeReply.Length, 0x03, out byte chargeState))
                        charging = chargeState is 1 or 2;

                    results.Add(new WirelessBatteryDevice(collection.Identity, classicName, level,
                        charging ? "2.4 GHz 接收器 · 充电" : "2.4 GHz 接收器", false, "headset"));
                    found.Add(collection.Identity);
                    continue;
                }

                var isConnected = await QueryAsync(stream, collection, 0x03, cancellationToken).ConfigureAwait(false);
                if (isConnected is null || isConnected.Value == 1) continue;

                // 协议还提供 0C 充电标志，当前 Device 模型没有充电字段，不能伪装成连接方式。
                // 只查询实际要显示的百分比，避免增加一个无用的 I/O 往返。
                var percent = await QueryAsync(stream, collection, 0x0B, cancellationToken).ConfigureAwait(false);
                if (percent is null || percent.Value > 100) continue;
                results.Add(new WirelessBatteryDevice(collection.Identity, "HyperX Cloud Alpha Wireless", percent.Value, "2.4 GHz 接收器", false, "headset"));
                found.Add(collection.Identity);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested) { throw; }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            catch (System.ComponentModel.Win32Exception) { }
            catch (ArgumentException) { }
            catch (InvalidOperationException) { }
        }
        return results.AsReadOnly();
    }

    internal static bool IsCloudFlightDevice(ushort vendorId, ushort productId) =>
        (vendorId == 0x0951 && productId is 0x16C4 or 0x1723 or 0x1749) ||
        (vendorId == HpVendorId && productId == 0x0E90);

    internal static bool IsKingstonCloudII(ushort vendorId, ushort productId) =>
        vendorId == KingstonVendorId && productId == KingstonCloudIIProductId;

    internal static bool IsCloudAlpha2Device(ushort vendorId, ushort productId) =>
        vendorId == HpVendorId && productId == CloudAlpha2ProductId;

    internal static bool IsCloudClassicDevice(ushort vendorId, ushort productId) =>
        vendorId == HpVendorId && productId is 0x0696 or 0x018B or 0x0D93;

    private static bool TryGetCloudClassicSpec(ushort vendorId, ushort productId, out string name, out int outputLength)
    {
        name = string.Empty;
        outputLength = 0;
        if (vendorId != HpVendorId) return false;
        switch (productId)
        {
            case 0x0696:
            case 0x018B:
                name = "HyperX Cloud II Wireless";
                outputLength = 52;
                return true;
            case 0x0D93:
                name = "HyperX Cloud Stinger 2 Wireless";
                outputLength = 20;
                return true;
            default:
                return false;
        }
    }

    internal static byte[] BuildKingstonCloudIIRequest(byte command)
    {
        if (command is not (0x02 or 0x03)) throw new ArgumentOutOfRangeException(nameof(command));
        var request = new byte[KingstonReportLength];
        byte[] prefix = { 0x06, 0x00, 0x02, 0x00, 0x9A, 0x00, 0x00, 0x68, 0x4A, 0x8E, 0x0A, 0x00, 0x00, 0x00, 0xBB, command, 0x00 };
        Buffer.BlockCopy(prefix, 0, request, 0, prefix.Length);
        return request;
    }

    internal static bool TryParseKingstonCloudIIResponse(byte[]? response, int bytesRead, byte command,
        out byte value)
    {
        value = 0;
        if (command is not (0x02 or 0x03) || response is null || bytesRead < 8 || bytesRead > response.Length ||
            response[0] != 0x0B || response[2] != 0xBB || response[3] != command)
            return false;
        value = response[command == 0x02 ? 7 : 4];
        return command != 0x02 || value <= 100;
    }

    private static async Task<(int Percent, bool Charging)?> QueryKingstonCloudIIAsync(
        FileStream stream, HidCollection collection, CancellationToken cancellationToken)
    {
        // The sourced Windows exchange performs one bounded prepare-read before each output write.
        await PrepareKingstonCloudIIAsync(stream, collection, cancellationToken).ConfigureAwait(false);
        byte[] request = BuildKingstonCloudIIRequest(0x02);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(1000);
        try
        {
            await stream.WriteAsync(request.AsMemory(), deadline.Token).ConfigureAwait(false);
            await Task.Delay(100, deadline.Token).ConfigureAwait(false);
            long end = Environment.TickCount64 + 900;
            var response = new byte[Math.Max(collection.InputLength, KingstonReadLength)];
            while (Environment.TickCount64 < end)
            {
                deadline.Token.ThrowIfCancellationRequested();
                int bytesRead = await stream.ReadAsync(response.AsMemory(), deadline.Token).ConfigureAwait(false);
                if (!TryParseKingstonCloudIIResponse(response, bytesRead, 0x02, out byte percent) || percent > 100) continue;
                bool charging = await ReadKingstonCloudIIChargingAsync(stream, collection, cancellationToken).ConfigureAwait(false) ?? false;
                return (percent, charging);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { return null; }
        return null;
    }

    private static async Task PrepareKingstonCloudIIAsync(FileStream stream, HidCollection collection,
        CancellationToken cancellationToken)
    {
        using var prepare = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        prepare.CancelAfter(100);
        try
        {
            var ignored = new byte[Math.Max(collection.InputLength, KingstonReadLength)];
            await stream.ReadAsync(ignored.AsMemory(), prepare.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { }
    }

    private static async Task<bool?> ReadKingstonCloudIIChargingAsync(
        FileStream stream, HidCollection collection, CancellationToken cancellationToken)
    {
        await PrepareKingstonCloudIIAsync(stream, collection, cancellationToken).ConfigureAwait(false);
        byte[] request = BuildKingstonCloudIIRequest(0x03);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(1000);
        try
        {
            await stream.WriteAsync(request.AsMemory(), deadline.Token).ConfigureAwait(false);
            await Task.Delay(100, deadline.Token).ConfigureAwait(false);
            var response = new byte[Math.Max(collection.InputLength, KingstonReadLength)];
            long end = Environment.TickCount64 + 900;
            while (Environment.TickCount64 < end)
            {
                deadline.Token.ThrowIfCancellationRequested();
                int bytesRead = await stream.ReadAsync(response.AsMemory(), deadline.Token).ConfigureAwait(false);
                if (!TryParseKingstonCloudIIResponse(response, bytesRead, 0x03, out byte state)) continue;
                return state switch { 0 => false, 1 or 2 => true, _ => null };
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { return null; }
        return null;
    }

    internal static byte[] BuildCloudAlpha2Request()
    {
        var request = new byte[CloudAlpha2ReportLength];
        request[0] = 0x50;
        request[1] = 0x02;
        return request;
    }

    internal static bool TryParseCloudAlpha2Response(byte[]? response, int bytesRead, out int percent, out bool charging)
    {
        percent = -1;
        charging = false;
        if (response is null || bytesRead != CloudAlpha2ReportLength || bytesRead > response.Length ||
            response[0] != 0x51 || response[1] != 0x02 || response[2] > 100)
            return false;
        percent = response[2];
        charging = (response[6] & 0x80) != 0;
        return true;
    }

    private static async Task<(int Percent, bool Charging)?> QueryCloudAlpha2Async(
        FileStream stream, HidCollection collection, CancellationToken cancellationToken)
    {
        byte[] request = BuildCloudAlpha2Request();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(1500);
        try
        {
            await stream.WriteAsync(request.AsMemory(), deadline.Token).ConfigureAwait(false);
            await Task.Delay(10, deadline.Token).ConfigureAwait(false);
            var response = new byte[collection.InputLength];
            while (true)
            {
                int bytesRead = await stream.ReadAsync(response.AsMemory(), deadline.Token).ConfigureAwait(false);
                if (TryParseCloudAlpha2Response(response, bytesRead, out int percent, out bool charging))
                    return (percent, charging);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { return null; }
    }

    internal static byte[] BuildCloudFlightRequest()
    {
        var request = new byte[CloudFlightOutputLength];
        request[0] = 0x21;
        request[1] = 0xFF;
        request[2] = 0x05;
        return request;
    }

    internal static bool TryParseCloudFlightReply(byte[]? reply, int bytesRead, out int? percent, out bool charging)
    {
        percent = null;
        charging = false;
        if (reply is null || bytesRead > reply.Length || bytesRead is not (15 or 20)) return false;

        int millivolts = (reply[3] << 8) | reply[4];
        if (millivolts > 0x100B)
        {
            charging = true;
            return true;
        }

        percent = EstimateCloudFlightLevel(millivolts);
        return true;
    }

    private static int EstimateCloudFlightLevel(int millivolts)
    {
        if (millivolts <= 3648) return (int)Math.Round(0.00125 * millivolts);
        if (millivolts > 3975) return 100;
        double level = 0.00000002547505 * Math.Pow(millivolts, 4)
            - 0.0003900299 * Math.Pow(millivolts, 3)
            + 2.238321 * Math.Pow(millivolts, 2)
            - 5706.256 * millivolts + 5452299.0;
        return Math.Clamp((int)Math.Round(level), 0, 100);
    }

    internal static byte[] BuildCloudClassicRequest(int outputLength, byte command)
    {
        if (outputLength is not (20 or 52) || command is not (0x02 or 0x03))
            throw new ArgumentOutOfRangeException(nameof(outputLength), "Only the sourced Cloud II / Stinger 2 read commands and report lengths are allowed.");
        var request = new byte[outputLength];
        request[0] = 0x06;
        request[1] = 0xFF;
        request[2] = 0xBB;
        request[3] = command;
        return request;
    }

    internal static bool TryParseCloudClassicResponse(byte[]? response, int bytesRead, byte command, out byte value)
    {
        value = 0;
        if (command is not (0x02 or 0x03) || response is null || bytesRead != CloudClassicReplyLength || bytesRead > response.Length ||
            response[0] != 0x06 || response[1] != 0xFF || response[2] != 0xBB || response[3] != command)
            return false;
        value = response[command == 0x02 ? 7 : 4];
        return command != 0x02 || value <= 100;
    }

    private static async Task<byte[]?> QueryCloudClassicAsync(FileStream stream, HidCollection collection,
        int outputLength, byte command, CancellationToken cancellationToken)
    {
        byte[] request = BuildCloudClassicRequest(outputLength, command);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(QueryTimeoutMs);
        try
        {
            await stream.WriteAsync(request.AsMemory(), deadline.Token).ConfigureAwait(false);
            var response = new byte[collection.InputLength];
            while (true)
            {
                int bytesRead = await stream.ReadAsync(response.AsMemory(), deadline.Token).ConfigureAwait(false);
                if (TryParseCloudClassicResponse(response, bytesRead, command, out _)) return response;
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { return null; }
    }

    private static async Task<(int? Percent, bool Charging)?> QueryCloudFlightAsync(
        FileStream stream, HidCollection collection, CancellationToken cancellationToken)
    {
        byte[] request = BuildCloudFlightRequest();
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(2000);
        try
        {
            await stream.WriteAsync(request.AsMemory(), deadline.Token).ConfigureAwait(false);
            var response = new byte[collection.InputLength];
            while (true)
            {
                int bytesRead = await stream.ReadAsync(response.AsMemory(), deadline.Token).ConfigureAwait(false);
                if (TryParseCloudFlightReply(response, bytesRead, out int? percent, out bool charging))
                    return (percent, charging);
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { return null; }
    }

    private static async Task<byte?> QueryAsync(FileStream stream, HidCollection collection, byte command, CancellationToken cancellationToken)
    {
        // 固定白名单：以后不能把本读取器变为任意 HID 命令通道。
        if (command is not (0x03 or 0x0C or 0x0B)) throw new ArgumentOutOfRangeException(nameof(command));
        var request = new byte[collection.OutputLength];
        request[0] = 0x21;
        request[1] = 0xBB;
        request[2] = command;
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        deadline.CancelAfter(QueryTimeoutMs);
        try
        {
            await stream.WriteAsync(request.AsMemory(), deadline.Token).ConfigureAwait(false);
            var response = new byte[collection.InputLength];
            while (true)
            {
                int received = await stream.ReadAsync(response.AsMemory(), deadline.Token).ConfigureAwait(false);
                if (received == 0) return null;
                // Windows 会为无编号报告保留前导零；与参考 HID 层的 hidapi 语义一致。
                int start = response[0] == 0 ? 1 : 0;
                if (received - start >= 4 && response[start] == 0x21 && response[start + 2] == command)
                    return response[start + 3];
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested) { return null; }
    }

    private static List<HidCollection> EnumerateCollections(CancellationToken cancellationToken)
    {
        var result = new List<HidCollection>();
        HidD_GetHidGuid(out var hidClass);
        IntPtr devices = SetupDiGetClassDevsW(ref hidClass, null, IntPtr.Zero, 0x12);
        if (devices == new IntPtr(-1)) return result;
        try
        {
            for (uint index = 0; ; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var item = new DeviceInterfaceData { Size = Marshal.SizeOf<DeviceInterfaceData>() };
                if (!SetupDiEnumDeviceInterfaces(devices, IntPtr.Zero, ref hidClass, index, ref item))
                {
                    if (Marshal.GetLastWin32Error() == 259) break;
                    throw new System.ComponentModel.Win32Exception(Marshal.GetLastWin32Error());
                }
                SetupDiGetDeviceInterfaceDetailW(devices, ref item, IntPtr.Zero, 0, out uint required, IntPtr.Zero);
                if (required < 6 || required > 32768) continue;
                IntPtr detail = Marshal.AllocHGlobal(checked((int)required));
                try
                {
                    // SP_DEVICE_INTERFACE_DETAIL_DATA_W: cbSize 为 x64=8/x86=6，路径始终从偏移4开始。
                    Marshal.WriteInt32(detail, IntPtr.Size == 8 ? 8 : 6);
                    if (!SetupDiGetDeviceInterfaceDetailW(devices, ref item, detail, required, out _, IntPtr.Zero)) continue;
                    string? path = Marshal.PtrToStringUni(IntPtr.Add(detail, 4));
                    if (string.IsNullOrWhiteSpace(path)) continue;
                    using var handle = CreateFileW(path, 0, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
                    if (handle.IsInvalid) continue;
                    var attributes = new HidAttributes { Size = Marshal.SizeOf<HidAttributes>() };
                    if (!HidD_GetAttributes(handle, ref attributes)) continue;
                    bool isCloudAlpha = attributes.Vendor == HpVendorId && attributes.Product == CloudAlphaWirelessProductId;
                    bool isKingstonCloudII = IsKingstonCloudII(attributes.Vendor, attributes.Product);
                    bool isCloudAlpha2 = IsCloudAlpha2Device(attributes.Vendor, attributes.Product);
                    bool isCloudFlight = IsCloudFlightDevice(attributes.Vendor, attributes.Product);
                    bool isCloudClassic = IsCloudClassicDevice(attributes.Vendor, attributes.Product);
                    if (!isCloudAlpha && !isKingstonCloudII && !isCloudAlpha2 && !isCloudFlight && !isCloudClassic) continue;
                    if (!HidD_GetPreparsedData(handle, out var preparsed)) continue;
                    try
                    {
                        if (HidP_GetCaps(preparsed, out var caps) != 0x00110000 ||
                            caps.OutputReportLength > MaxReportLength || caps.InputReportLength > MaxReportLength) continue;
                        if (isKingstonCloudII)
                        {
                            if (caps.UsagePage != KingstonUsagePage || caps.Usage != KingstonUsage ||
                                caps.OutputReportLength != KingstonReportLength || caps.InputReportLength != KingstonReadLength) continue;
                        }
                        else if (isCloudFlight)
                        {
                            if (caps.Usage != 0x0303 || (caps.UsagePage != 0xFF53 && caps.UsagePage != 0xFF90) ||
                                caps.OutputReportLength != CloudFlightOutputLength ||
                                (caps.InputReportLength != 15 && caps.InputReportLength != 20)) continue;
                        }
                        else if (isCloudAlpha2)
                        {
                            if (caps.UsagePage != CloudAlpha2UsagePage || caps.Usage != CloudAlpha2Usage ||
                                caps.OutputReportLength != CloudAlpha2ReportLength ||
                                caps.InputReportLength != CloudAlpha2ReportLength) continue;
                        }
                        else if (isCloudClassic)
                        {
                            if (caps.UsagePage != CloudClassicUsagePage || caps.Usage != CloudClassicUsage ||
                                (caps.OutputReportLength != 20 && caps.OutputReportLength != 52) ||
                                caps.InputReportLength != CloudClassicReplyLength) continue;
                        }
                        else if (caps.UsagePage < 0xFF00 || caps.OutputReportLength < 3 || caps.InputReportLength < 4)
                        {
                            continue;
                        }
                        // Use the full collection path: VID/PID alone aliases multiple receivers/collections.
                        result.Add(new HidCollection(path, $"hyperx:{attributes.Vendor:X4}:{attributes.Product:X4}:{path.ToUpperInvariant()}",
                            attributes.Vendor, attributes.Product, caps.UsagePage, caps.Usage, caps.InputReportLength, caps.OutputReportLength));
                    }
                    finally { HidD_FreePreparsedData(preparsed); }
                }
                finally { Marshal.FreeHGlobal(detail); }
            }
        }
        finally { SetupDiDestroyDeviceInfoList(devices); }
        return result;
    }

    private sealed record HidCollection(string Path, string Identity, ushort VendorId, ushort ProductId,
        ushort UsagePage, ushort Usage, int InputLength, int OutputLength);

    [StructLayout(LayoutKind.Sequential)]
    private struct DeviceInterfaceData
    {
        internal int Size;
        internal Guid InterfaceClass;
        internal uint Flags;
        internal UIntPtr Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HidAttributes
    {
        internal int Size;
        internal ushort Vendor;
        internal ushort Product;
        internal ushort Version;
    }

    // HIDP_CAPS 为34个USHORT（68字节），保留区17项，后面是10项能力计数。
    [StructLayout(LayoutKind.Sequential)]
    private unsafe struct HidCaps
    {
        internal ushort Usage;
        internal ushort UsagePage;
        internal ushort InputReportLength;
        internal ushort OutputReportLength;
        internal ushort FeatureReportLength;
        internal fixed ushort Reserved[17];
        internal ushort LinkCollectionNodes;
        internal ushort InputButtons;
        internal ushort InputValues;
        internal ushort InputDataIndices;
        internal ushort OutputButtons;
        internal ushort OutputValues;
        internal ushort OutputDataIndices;
        internal ushort FeatureButtons;
        internal ushort FeatureValues;
        internal ushort FeatureDataIndices;
    }

    [DllImport("hid.dll")]
    private static extern void HidD_GetHidGuid(out Guid hidGuid);
    [DllImport("hid.dll")]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool HidD_GetAttributes(SafeFileHandle device, ref HidAttributes attributes);
    [DllImport("hid.dll")]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool HidD_GetPreparsedData(SafeFileHandle device, out IntPtr preparsed);
    [DllImport("hid.dll")]
    [return: MarshalAs(UnmanagedType.U1)]
    private static extern bool HidD_FreePreparsedData(IntPtr preparsed);
    [DllImport("hid.dll")]
    private static extern int HidP_GetCaps(IntPtr preparsed, out HidCaps caps);
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr SetupDiGetClassDevsW(ref Guid deviceClass, string? enumerator, IntPtr parent, uint flags);
    [DllImport("setupapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiEnumDeviceInterfaces(IntPtr devices, IntPtr device, ref Guid deviceClass, uint index, ref DeviceInterfaceData item);
    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiGetDeviceInterfaceDetailW(IntPtr devices, ref DeviceInterfaceData item, IntPtr detail, uint detailSize, out uint requiredSize, IntPtr deviceInfo);
    [DllImport("setupapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetupDiDestroyDeviceInfoList(IntPtr devices);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(string path, uint access, uint sharing, IntPtr security, uint disposition, uint flags, IntPtr template);
}
