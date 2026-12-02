using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace DeskBar.Services;

/// <summary>Small, exact-ID readers for documented read-only vendor battery exchanges.</summary>
internal static class KnownHidBatteryReader
{
    private const ushort MchoseVid = 0x3837;
    private const ushort MchoseX9Pid = 0x6045;
    private const ushort MchoseV9ProVid = 0x291D;
    private const ushort MchoseV9ProPid = 0x385D;
    private const ushort FifineVid = 0x3142;
    private const ushort FifineHt6Pid = 0x00C3;
    private const ushort HecateVid = 0x35BB;
    private const ushort HecateG5MaxReceiverPid = 0xA00B;
    private const ushort UsagePage = 0xFF90;
    private const ushort HecateUsagePage = 0xFF02;
    private const ushort Usage = 0x0001;
    private const int ReportLength = 64;
    private const int QueryTimeoutMs = 1500;

    internal static bool SupportsProduct(ushort vendorId, ushort productId) =>
        (vendorId == MchoseVid && productId == MchoseX9Pid) ||
        (vendorId == MchoseV9ProVid && productId == MchoseV9ProPid) ||
        (vendorId == FifineVid && productId == FifineHt6Pid) ||
        (vendorId == HecateVid && productId == HecateG5MaxReceiverPid);

    internal static byte[] BuildRequest(ushort vendorId, ushort productId)
    {
        if (!SupportsProduct(vendorId, productId)) throw new ArgumentOutOfRangeException(nameof(productId));
        var request = new byte[ReportLength];
        if (vendorId == HecateVid)
        {
            request[0] = 0xD0;
            request[1] = 0x35;
            request[2] = 0xBB;
            request[3] = 0x01;
        }
        else
        {
            request[0] = 0x55;
            request[1] = 0x65;
            request[2] = 0x01;
            if (vendorId == FifineVid) request[3] = 0x00;
        }
        return request;
    }

    internal static bool IsSupportedCollection(HidBatteryChannel channel) =>
        SupportsProduct(channel.VendorId, channel.ProductId) &&
        (channel.VendorId == HecateVid
            ? channel.UsagePage == HecateUsagePage && channel.Usage == 0x0002
            : channel.UsagePage == UsagePage && channel.Usage == Usage) &&
        channel.InputLength == ReportLength && channel.OutputLength == ReportLength;

    internal static bool TryParseResponse(byte[]? frame, int bytesRead, out int percent, out bool charging)
    {
        percent = -1;
        charging = false;
        if (frame is null || bytesRead != ReportLength || bytesRead > frame.Length ||
            frame[0] != 0x55 || frame[1] != 0x65 || frame[2] > 100 ||
            frame[3] is < 2 or > 4 or 26)
            return false;
        percent = frame[2];
        charging = frame[3] == 3;
        return true;
    }

    internal static bool TryParseHecateResponse(byte[]? frame, int bytesRead, out int percent, out bool charging)
    {
        percent = -1;
        charging = false;
        if (frame is null || bytesRead != ReportLength || bytesRead > frame.Length ||
            frame[0] != 0xD0 || frame[1] != 0x35 || frame[2] != 0xBB ||
            frame[3] != 0x0A || frame[4] != 0 || frame[5] != 1 || frame[6] is < 1 or > 100)
            return false;
        percent = frame[6];
        charging = frame[7] != 0;
        return true;
    }

    internal static async Task<IReadOnlyList<WirelessBatteryDevice>> ReadAsync(
        IReadOnlyList<HidBatteryChannel> channels, CancellationToken token)
    {
        var found = new List<WirelessBatteryDevice>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var channel in channels)
        {
            token.ThrowIfCancellationRequested();
            if (!IsSupportedCollection(channel)) continue;
            string id = channel.ContainerId != Guid.Empty
                ? $"known-hid:{channel.VendorId:X4}:{channel.ProductId:X4}:{channel.ContainerId:B}"
                : $"known-hid:{channel.VendorId:X4}:{channel.ProductId:X4}:{channel.Path}";
            if (seen.Contains(id)) continue;

            try
            {
                using var stream = HidBatteryTransport.Open(channel);
                if (stream is null) continue;
                byte[] request = BuildRequest(channel.VendorId, channel.ProductId);
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                deadline.CancelAfter(QueryTimeoutMs);
                await stream.WriteAsync(request.AsMemory(), deadline.Token).ConfigureAwait(false);
                var response = new byte[ReportLength];
                while (true)
                {
                    int bytesRead = await stream.ReadAsync(response.AsMemory(), deadline.Token).ConfigureAwait(false);
                    int percent;
                    bool charging;
                    bool valid = channel.VendorId == HecateVid
                        ? TryParseHecateResponse(response, bytesRead, out percent, out charging)
                        : TryParseResponse(response, bytesRead, out percent, out charging);
                    if (!valid) continue;
                    string name = channel.VendorId == HecateVid ? "HECATE G5 Max" :
                        channel.VendorId == FifineVid ? "FIFINE HT6" :
                        channel.ProductId == MchoseX9Pid ? "MCHOSE X9" : "MCHOSE V9 Pro";
                    found.Add(new WirelessBatteryDevice(id, name, percent,
                        charging ? "2.4 GHz 接收器 · 充电" : "2.4 GHz 接收器", false, "headset"));
                    seen.Add(id);
                    break;
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
            catch (OperationCanceledException) { }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            catch (ArgumentException) { }
            catch (InvalidOperationException) { }
        }
        return Array.AsReadOnly(found.ToArray());
    }
}
