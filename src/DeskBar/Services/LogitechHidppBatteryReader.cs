using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace DeskBar.Services;

/// <summary>
/// Read-only HID++ 2.0 battery reader for a deliberately small set of USB Logitech receivers.
/// It never probes direct devices, Bluetooth devices, headsets, HID++ 1.0 registers, or voltage.
/// </summary>
internal static class LogitechHidppBatteryReader
{
    private const ushort LogitechVendorId = 0x046D;
    private const byte ShortReportId = 0x10;
    private const byte LongReportId = 0x11;
    private const byte Hidpp10ErrorSubId = 0x8F;
    private const byte Hidpp20ErrorIndex = 0xFF;
    private const byte RootFeatureIndex = 0x00;
    private const ushort FeatureDeviceInfo = 0x0003;
    private const ushort FeatureUnifiedBattery = 0x1004;
    private const ushort FeatureBatteryStatus = 0x1000;
    private const byte FnGetFeature = 0x00;
    private const byte FnReadUnifiedBattery = 0x01;
    private const byte FnReadBatteryStatus = 0x00;
    private const int ShortReportLength = 7;
    private const int LongReportLength = 20;
    private const int RequestTimeoutMs = 400;
    private const int ReadSliceMs = 20;
    private const int FirstReceiverSlot = 1;
    private const int LastReceiverSlot = 6;
    private const byte FirstSoftwareId = 0x0A;
    private const int SoftwareIdCount = 6;

    // HID++ replies share a receiver's two input collections. Keep all calls made by this reader
    // sequential, including calls from separate callers, so no read can consume another request's reply.
    private static readonly SemaphoreSlim ScanGate = new(1, 1);
    private static int _softwareIdSequence = -1;

    private readonly record struct ReceiverChannels(HidBatteryChannel Short, HidBatteryChannel Long);
    private readonly record struct ReadResult(byte[] Buffer, int Count, bool TimedOut);

    /// <summary>True only for receiver product IDs whose HID++ collections are sourced below.</summary>
    internal static bool SupportsProduct(ushort vendorId, ushort productId) =>
        vendorId == LogitechVendorId && productId is (0xC52B or 0xC532 or 0xC548 or 0xC547 or 0xC54F);

    /// <summary>
    /// Reads each paired receiver slot serially. A failure on one receiver is isolated to that receiver;
    /// the caller's shared scan can still merge results from its other readers and receivers.
    /// </summary>
    internal static async Task<IReadOnlyList<WirelessBatteryDevice>> ReadAsync(
        IReadOnlyList<HidBatteryChannel> channels, CancellationToken token)
    {
        if (channels is null || channels.Count == 0) return Array.Empty<WirelessBatteryDevice>();
        await ScanGate.WaitAsync(token).ConfigureAwait(false);
        try
        {
            var found = new Dictionary<string, WirelessBatteryDevice>(StringComparer.OrdinalIgnoreCase);
            foreach (var pair in FindReceiverChannels(channels))
            {
                token.ThrowIfCancellationRequested();
                try
                {
                    using var longStream = HidBatteryTransport.Open(pair.Long, writable: true);
                    using var shortStream = HidBatteryTransport.Open(pair.Short, writable: false);
                    if (longStream is null || shortStream is null) continue;

                    for (byte slot = FirstReceiverSlot; slot <= LastReceiverSlot; slot++)
                    {
                        token.ThrowIfCancellationRequested();
                        try
                        {
                            var device = await ReadSlotAsync(pair, shortStream, longStream, slot, token).ConfigureAwait(false);
                            if (device is not null && !found.ContainsKey(device.Id))
                                found.Add(device.Id, device);
                        }
                        catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                        catch
                        {
                            // A slot may be asleep, empty, or disappear during a request; do not fail other slots.
                        }
                    }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested) { throw; }
                catch
                {
                    // A bad or disappearing HID collection only suppresses this receiver, not the shared scan.
                }
            }

            return Array.AsReadOnly(found.Values.ToArray());
        }
        finally
        {
            ScanGate.Release();
        }
    }

    private static IEnumerable<ReceiverChannels> FindReceiverChannels(IReadOnlyList<HidBatteryChannel> channels)
    {
        var candidates = channels
            .Where(channel => channel is not null && SupportsProduct(channel.VendorId, channel.ProductId))
            .GroupBy(GetReceiverKey, StringComparer.OrdinalIgnoreCase);

        foreach (var group in candidates)
        {
            var sample = group.First();
            bool isProX3 = sample.ProductId == 0xC54F;
            ushort page = isProX3 ? (ushort)0xFF43 : (ushort)0xFF00;
            ushort shortUsage = isProX3 ? (ushort)0x0301 : (ushort)0x0001;
            ushort longUsage = isProX3 ? (ushort)0x0302 : (ushort)0x0002;

            var shortChannel = UniqueChannel(group.Where(channel =>
                channel.UsagePage == page && channel.Usage == shortUsage &&
                channel.InputLength == ShortReportLength && channel.OutputLength == ShortReportLength));
            var longChannel = UniqueChannel(group.Where(channel =>
                channel.UsagePage == page && channel.Usage == longUsage &&
                channel.InputLength == LongReportLength && channel.OutputLength == LongReportLength));

            // A single endpoint is not enough: short errors and long HID++ 2.0 replies must be read
            // from the same physical receiver's paired collections.
            if (shortChannel is not null && longChannel is not null)
                yield return new ReceiverChannels(shortChannel, longChannel);
        }
    }

    private static HidBatteryChannel? UniqueChannel(IEnumerable<HidBatteryChannel> channels)
    {
        var unique = channels
            .GroupBy(channel => channel.Path, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First())
            .Take(2)
            .ToArray();
        return unique.Length == 1 && !string.IsNullOrWhiteSpace(unique[0].Path) ? unique[0] : null;
    }

    private static string GetReceiverKey(HidBatteryChannel channel)
    {
        string prefix = $"{channel.VendorId:X4}:{channel.ProductId:X4}:";
        if (channel.ContainerId != Guid.Empty) return prefix + channel.ContainerId.ToString("N");
        return prefix + GetPathInstance(channel.Path);
    }

    /// <summary>
    /// SetupAPI paths for the short/long collections may differ only by their final collection number.
    /// When ContainerId is unavailable, use the path's shared interface instance, excluding that number.
    /// </summary>
    private static string GetPathInstance(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return string.Empty;
        string[] parts = path.Split('#');
        if (parts.Length < 3) return path.ToUpperInvariant();
        string instance = parts[2];
        int lastAmpersand = instance.LastIndexOf('&');
        if (lastAmpersand >= 0) instance = instance[..lastAmpersand];
        // The collection suffix appears both in the path's collection marker and at the end of
        // the instance segment. Key only by the normalized interface instance so Col01/Col02
        // land in the same receiver group without merging two physical receivers.
        return instance.ToUpperInvariant();
    }

    private static async Task<WirelessBatteryDevice?> ReadSlotAsync(
        ReceiverChannels channels, FileStream shortStream, FileStream longStream, byte slot, CancellationToken token)
    {
        string identity = BuildFallbackIdentity(GetReceiverKey(channels.Long), slot);
        byte? infoIndex = await GetFeatureIndexAsync(channels, shortStream, longStream, slot, FeatureDeviceInfo, token).ConfigureAwait(false);
        if (infoIndex is not null and not 0)
        {
            byte[]? info = await ExchangeAsync(channels, shortStream, longStream, slot, infoIndex.Value,
                function: FnGetFeature, parameters: Array.Empty<byte>(), token: token).ConfigureAwait(false);
            if (TryParseIdentity(info, out string verifiedIdentity)) identity = verifiedIdentity;
        }

        if (await TryReadBatteryAsync(channels, shortStream, longStream, slot, FeatureUnifiedBattery,
                FnReadUnifiedBattery, token).ConfigureAwait(false) is { } unified)
            return MakeDevice(identity, unified.Percent, unified.Charging);

        if (await TryReadBatteryAsync(channels, shortStream, longStream, slot, FeatureBatteryStatus,
                FnReadBatteryStatus, token).ConfigureAwait(false) is { } status)
            return MakeDevice(identity, status.Percent, status.Charging);

        return null;
    }

    private static async Task<(int Percent, bool Charging)?> TryReadBatteryAsync(
        ReceiverChannels channels, FileStream shortStream, FileStream longStream, byte slot,
        ushort feature, byte function, CancellationToken token)
    {
        byte? index = await GetFeatureIndexAsync(channels, shortStream, longStream, slot, feature, token).ConfigureAwait(false);
        if (index is null or 0) return null;

        byte[]? parameters = await ExchangeAsync(channels, shortStream, longStream, slot, index.Value,
            function, Array.Empty<byte>(), token).ConfigureAwait(false);
        if (feature == FeatureUnifiedBattery && TryParseUnifiedBattery(parameters, out int unifiedPercent, out bool unifiedCharging))
            return (unifiedPercent, unifiedCharging);
        if (feature == FeatureBatteryStatus && TryParseBatteryStatus(parameters, out int statusPercent, out bool statusCharging))
            return (statusPercent, statusCharging);
        return null;
    }

    private static WirelessBatteryDevice MakeDevice(string id, int percent, bool charging) =>
        new(id, "Logitech 无线设备", percent,
            charging ? "Logitech 2.4 GHz 接收器 · 充电" : "Logitech 2.4 GHz 接收器",
            isStale: false, type: "other");

    private static async Task<byte?> GetFeatureIndexAsync(
        ReceiverChannels channels, FileStream shortStream, FileStream longStream,
        byte slot, ushort feature, CancellationToken token)
    {
        byte[] query = { (byte)(feature >> 8), (byte)feature };
        byte[]? parameters = await ExchangeAsync(channels, shortStream, longStream, slot,
            RootFeatureIndex, FnGetFeature, query, token).ConfigureAwait(false);
        return parameters is { Length: > 0 } ? parameters[0] : null;
    }

    private static async Task<byte[]?> ExchangeAsync(
        ReceiverChannels channels, FileStream shortStream, FileStream longStream,
        byte slot, byte featureIndex, byte function, byte[] parameters, CancellationToken token)
    {
        byte softwareId = NextSoftwareId();
        byte functionAndSoftwareId = (byte)((function << 4) | softwareId);
        byte[] request = BuildRequest(slot, featureIndex, function, softwareId, parameters);
        long end = Environment.TickCount64 + RequestTimeoutMs;
        using var timeout = new CancellationTokenSource(RequestTimeoutMs);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token, timeout.Token);

        try
        {
            await DrainQueuedAsync(longStream, LongReportLength, deadline.Token).ConfigureAwait(false);
            await DrainQueuedAsync(shortStream, ShortReportLength, deadline.Token).ConfigureAwait(false);
            deadline.Token.ThrowIfCancellationRequested();
            await longStream.WriteAsync(request.AsMemory(), deadline.Token).ConfigureAwait(false);
            while (Environment.TickCount64 < end)
            {
                deadline.Token.ThrowIfCancellationRequested();
                int remaining = (int)Math.Min(ReadSliceMs, end - Environment.TickCount64);
                if (remaining <= 0) break;

                // Poll one collection at a time with an awaited, cancelable slice. No read task is
                // abandoned at timeout, and each endpoint accepts only its own report length/ID.
                ReadResult longRead = await ReadSliceAsync(longStream, LongReportLength, remaining, deadline.Token).ConfigureAwait(false);
                if (longRead.Count == LongReportLength && TryParseReply(longRead.Buffer, longRead.Count, slot, featureIndex,
                        functionAndSoftwareId, out var longParameters, out byte longErrorId, out _))
                {
                    // Long success or a matching HID++ 2.0 error (0xFF). An error is not data.
                    return longErrorId == 0 ? longParameters : null;
                }
                if (longRead.Count == 0 && !longRead.TimedOut) throw new IOException("Logitech long HID collection closed");

                if (Environment.TickCount64 >= end) break;
                deadline.Token.ThrowIfCancellationRequested();
                remaining = (int)Math.Min(ReadSliceMs, end - Environment.TickCount64);
                if (remaining <= 0) break;
                ReadResult shortRead = await ReadSliceAsync(shortStream, ShortReportLength, remaining, deadline.Token).ConfigureAwait(false);
                if (shortRead.Count == ShortReportLength && TryParseReply(shortRead.Buffer, shortRead.Count, slot, featureIndex,
                        functionAndSoftwareId, out _, out byte shortErrorId, out _) &&
                    shortErrorId == Hidpp10ErrorSubId)
                {
                    // Only the exact HID++ 1.0 short-error form is accepted here; this reader
                    // deliberately does not fall back to 1.0 register reads.
                    return null;
                }
                if (shortRead.Count == 0 && !shortRead.TimedOut) throw new IOException("Logitech short HID collection closed");
            }
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            // The per-request deadline expired. The awaited read has completed cancellation before
            // the caller can dispose either stream, so no background read is left behind.
            return null;
        }

        return null;
    }

    private static async Task DrainQueuedAsync(FileStream stream, int length, CancellationToken token)
    {
        const int maxQueuedFrames = 64;
        for (int i = 0; i < maxQueuedFrames; i++)
        {
            token.ThrowIfCancellationRequested();
            ReadResult queued = await ReadSliceAsync(stream, length, timeoutMs: 1, token: token).ConfigureAwait(false);
            if (queued.Count == 0) return;
        }
    }

    private static async Task<ReadResult> ReadSliceAsync(FileStream stream, int length, int timeoutMs, CancellationToken token)
    {
        var buffer = new byte[length];
        using var timeout = new CancellationTokenSource(Math.Max(1, timeoutMs));
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token, timeout.Token);
        try
        {
            int count = await stream.ReadAsync(buffer.AsMemory(), deadline.Token).ConfigureAwait(false);
            return new ReadResult(buffer, count, TimedOut: false);
        }
        catch (OperationCanceledException) when (!token.IsCancellationRequested)
        {
            return new ReadResult(buffer, 0, TimedOut: true);
        }
    }

    private static byte NextSoftwareId()
    {
        int next = Interlocked.Increment(ref _softwareIdSequence);
        return (byte)(FirstSoftwareId + (next % SoftwareIdCount));
    }

    /// <summary>Pure HID++ 2.0 request builder for deterministic byte-frame checks.</summary>
    internal static byte[] BuildRequest(byte slot, byte featureIndex, byte function, byte softwareId, byte[]? parameters)
    {
        if (function is not (FnGetFeature or FnReadUnifiedBattery)) throw new ArgumentOutOfRangeException(nameof(function));
        if (softwareId < FirstSoftwareId || softwareId > 0x0F) throw new ArgumentOutOfRangeException(nameof(softwareId));
        if (parameters is { Length: > LongReportLength - 4 }) throw new ArgumentOutOfRangeException(nameof(parameters));
        var report = new byte[LongReportLength];
        report[0] = LongReportId;
        report[1] = slot;
        report[2] = featureIndex;
        report[3] = (byte)((function << 4) | softwareId);
        if (parameters is { Length: > 0 }) Buffer.BlockCopy(parameters, 0, report, 4, parameters.Length);
        return report;
    }

    /// <summary>
    /// Accepts only an exact 20-byte HID++ 2.0 long response or exact 7-byte HID++ 1.0 short error,
    /// matching the requested slot, feature, and function/SWID. Returns true for a matching error too.
    /// errorReportId is 0 for success, 0xFF for a HID++ 2.0 error, or 0x8F for a HID++ 1.0 error.
    /// </summary>
    internal static bool TryParseReply(byte[]? frame, int bytesRead, byte slot, byte featureIndex,
        byte functionAndSoftwareId, out byte[] parameters, out byte errorReportId, out byte errorCode)
    {
        parameters = Array.Empty<byte>();
        errorReportId = 0;
        errorCode = 0;
        if (frame is null || bytesRead < 0 || bytesRead > frame.Length) return false;

        if (bytesRead == LongReportLength && frame[0] == LongReportId && frame[1] == slot)
        {
            if (frame[2] == featureIndex && frame[3] == functionAndSoftwareId)
            {
                parameters = frame.AsSpan(4, LongReportLength - 4).ToArray();
                return true;
            }
            if (frame[2] == Hidpp20ErrorIndex && frame[3] == featureIndex && frame[4] == functionAndSoftwareId)
            {
                errorReportId = Hidpp20ErrorIndex;
                errorCode = frame[5];
                return true;
            }
            return false;
        }

        if (bytesRead == ShortReportLength && frame[0] == ShortReportId && frame[1] == slot &&
            frame[2] == Hidpp10ErrorSubId && frame[3] == featureIndex && frame[4] == functionAndSoftwareId)
        {
            errorReportId = Hidpp10ErrorSubId;
            errorCode = frame[5];
            return true;
        }

        return false;
    }

    /// <summary>Stable receiver-and-slot fallback when a paired device does not provide a usable unit ID.</summary>
    internal static string BuildFallbackIdentity(string receiverKey, byte slot) => $"logi:receiver:{receiverKey}:slot{slot}";

    /// <summary>Pure parser for getDeviceInfo parameters: model ID + a nonempty four-byte unit ID.</summary>
    internal static bool TryParseIdentity(byte[]? parameters, out string id)
    {
        id = string.Empty;
        if (parameters is null || parameters.Length < 13) return false;
        ReadOnlySpan<byte> unit = parameters.AsSpan(1, 4);
        bool allZero = true;
        bool allFf = true;
        foreach (byte value in unit)
        {
            allZero &= value == 0x00;
            allFf &= value == 0xFF;
        }
        if (allZero || allFf) return false;
        string modelId = Convert.ToHexString(parameters.AsSpan(7, 6));
        string unitId = Convert.ToHexString(unit);
        id = $"logi:{modelId}:{unitId}";
        return true;
    }

    /// <summary>Pure parser for HID++ 2.0 unified battery feature 0x1004 parameters.</summary>
    internal static bool TryParseUnifiedBattery(byte[]? parameters, out int percent, out bool charging)
    {
        percent = -1;
        charging = false;
        if (parameters is null || parameters.Length < 3 || parameters[2] > 4) return false;

        byte reported = parameters[0];
        byte status = parameters[2];
        if (reported > 100) return false;
        if (status == 3)
        {
            percent = 100;
            charging = true;
            return true;
        }
        if (reported is >= 1 and <= 100)
        {
            percent = reported;
            charging = status is 1 or 2 or 4;
            return true;
        }

        // Unified Battery may omit a numeric percentage and provide only level flags.
        percent = parameters[1] switch
        {
            var flags when (flags & 0x08) != 0 => 100,
            var flags when (flags & 0x04) != 0 => 50,
            var flags when (flags & 0x02) != 0 => 20,
            var flags when (flags & 0x01) != 0 => 5,
            _ => -1
        };
        if (percent < 0) return false;
        charging = status is 1 or 2 or 4;
        return true;
    }

    /// <summary>Pure parser for HID++ 2.0 battery status feature 0x1000 parameters.</summary>
    internal static bool TryParseBatteryStatus(byte[]? parameters, out int percent, out bool charging)
    {
        percent = -1;
        charging = false;
        if (parameters is null || parameters.Length < 3 || parameters[0] > 100 || parameters[2] > 4) return false;
        byte status = parameters[2];
        if (status == 3)
        {
            percent = 100;
            charging = true;
            return true;
        }
        if (parameters[0] is < 1 or > 100) return false;
        percent = parameters[0];
        charging = status is 1 or 2 or 4;
        return true;
    }
}
