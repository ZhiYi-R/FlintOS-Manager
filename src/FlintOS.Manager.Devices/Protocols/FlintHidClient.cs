using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text;
using FlintOS.Manager.Core.Models;
using FlintOS.Manager.Core.Protocols;
using FlintOS.Manager.Devices.Transport;

namespace FlintOS.Manager.Devices.Protocols;

[Flags]
internal enum FlintHidCaps : uint
{
    Info = 1u << 0,
    RemoteCalc = 1u << 1,
    Ota = 1u << 2,
    RamBoot = 1u << 3,
    NandRead = 1u << 4,
    Format = 1u << 5,
    SelfTest = 1u << 6,
    Reboot = 1u << 7,
    Off = 1u << 8,
    Bootloader = 1u << 9,
    NandWritable = 1u << 10,
    FatMounted = 1u << 11,
    FileRead = 1u << 15,
    FileWrite = 1u << 16,
    NandRestore = 1u << 17,
    LoaderImage = 1u << 18,
}

internal enum FlintHidResource : byte
{
    File = 1,
    Nand = 2,
    SystemImage = 3,
    LoaderImage = 4,
    RamImage = 5,
}

internal enum FlintHidPower : byte
{
    Reboot = 1,
    Bootloader = 2,
    Off = 3,
}

internal readonly record struct FlintHidHello(FlintModelId Model, FlintStage Stage, FlintHidCaps Caps);
internal readonly record struct FlintHidDisk(uint Blocks, uint PagesPerBlock, uint PageSize, byte AddressKind);

internal sealed class FlintHidClient
{
    internal const ushort VendorId = 0xCAFE;
    internal const ushort Hp39Pid = 0x4008;
    internal const ushort PrimeOsPid = 0x4009;
    internal const ushort PrimeLoaderPid = 0x400A;
    internal const ushort ProtocolVersion = 0x0200;
    internal const int ChunkMax = 2048;

    private static readonly ConcurrentDictionary<string, SemaphoreSlim> PathLocks = new();
    private static readonly ConcurrentDictionary<string, FlintHidHello> HelloCache = new();
    private static int _transactionSeed;

    private readonly IHidTransport _hid;

    internal FlintHidClient(IHidTransport hid)
    {
        _hid = hid ?? throw new ArgumentNullException(nameof(hid));
    }

    internal static bool IsV2(DeviceDescriptor d) =>
        d.VendorId == VendorId && d.ProductId is Hp39Pid or PrimeOsPid or PrimeLoaderPid;

    internal static FlintHidHello? CachedHello(string devicePath) =>
        HelloCache.TryGetValue(devicePath, out var hello) ? hello : null;

    internal static void PruneHelloCacheForModel(FlintModelId model, IReadOnlySet<string> activePaths)
    {
        foreach (var kv in HelloCache)
        {
            if (kv.Value.Model == model && !activePaths.Contains(kv.Key))
            {
                HelloCache.TryRemove(kv.Key, out _);
            }
        }
    }

    private static ushort AllocateTransactionSeed()
    {
        while (true)
        {
            ushort candidate = unchecked((ushort)Interlocked.Increment(ref _transactionSeed));
            if (candidate != 0)
            {
                return candidate;
            }
        }
    }

    internal HidDeviceDescriptor RequireDevice(DeviceDescriptor d)
    {
        if (!IsV2(d))
        {
            throw new InvalidOperationException($"Device {d.VidPid} is not an FHID v2 device.");
        }
        var matches = _hid.Enumerate(VendorId, d.ProductId)
            .Where(h => string.Equals(h.DevicePath, d.TransportPath, StringComparison.Ordinal))
            .ToArray();
        if (matches.Length != 1)
        {
            throw new IOException($"FHID v2 device {d.VidPid} at '{d.TransportPath}' is no longer uniquely present.");
        }
        return matches[0];
    }

    internal async Task<T> UseAsync<T>(
        HidDeviceDescriptor d,
        Func<FlintHidSession, T> action,
        CancellationToken ct)
    {
        var gate = PathLocks.GetOrAdd(d.DevicePath, static _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await Task.Run(() =>
            {
                using IHidStream stream = _hid.Open(d);
                stream.SetTimeouts(15000, 15000);
                using var session = new FlintHidSession(stream, AllocateTransactionSeed());
                return action(session);
            }, ct).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    internal async Task<FlintHidHello?> TryHelloAsync(HidDeviceDescriptor d, CancellationToken ct)
    {
        var gate = PathLocks.GetOrAdd(d.DevicePath, static _ => new SemaphoreSlim(1, 1));
        if (!gate.Wait(0))
        {
            return CachedHello(d.DevicePath);
        }
        try
        {
            return await Task.Run(() =>
            {
                try
                {
                    using IHidStream stream = _hid.Open(d);
                    stream.SetTimeouts(750, 750);
                    using var session = new FlintHidSession(stream, AllocateTransactionSeed());
                    var hello = ReadHello(session, ct);
                    HelloCache[d.DevicePath] = hello;
                    return (FlintHidHello?)hello;
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch
                {
                    HelloCache.TryRemove(d.DevicePath, out _);
                    return null;
                }
            }, ct).ConfigureAwait(false);
        }
        finally
        {
            gate.Release();
        }
    }

    internal static FlintHidHello ReadHello(FlintHidSession s, CancellationToken ct)
    {
        byte[] body = Rpc(s, FlintHidWire.Command.Hello, ReadOnlySpan<byte>.Empty, ct);
        if (body.Length != 8)
        {
            throw new InvalidDataException($"FHID Hello body was {body.Length} bytes, expected 8.");
        }
        ushort version = BinaryPrimitives.ReadUInt16LittleEndian(body.AsSpan(2, 2));
        if (version != ProtocolVersion)
        {
            throw new InvalidDataException($"FHID protocol version 0x{version:X4}, expected 0x0200.");
        }
        var model = (FlintModelId)body[0];
        var stage = (FlintStage)body[1];
        if (model is not (FlintModelId.Hp39gii or FlintModelId.HpPrimeRevC) ||
            stage is not (FlintStage.Bootloader or FlintStage.Os))
        {
            throw new InvalidDataException($"Invalid FHID Hello model/stage {body[0]}/{body[1]}.");
        }
        return new FlintHidHello(model, stage, (FlintHidCaps)BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(4, 4)));
    }

    internal static byte[] Rpc(
        FlintHidSession s,
        FlintHidWire.Command cmd,
        ReadOnlySpan<byte> body,
        CancellationToken ct)
    {
        var (status, response) = s.Call(cmd, body, ct);
        if (status != FlintHidWire.Status.Ok)
        {
            throw new IOException($"FHID {cmd} failed with status {status}.");
        }
        return response;
    }

    internal static FlintDeviceInfo Info(FlintHidSession s, CancellationToken ct)
    {
        byte[] body = Rpc(s, FlintHidWire.Command.Info, ReadOnlySpan<byte>.Empty, ct);
        if (body.Length != 128)
        {
            throw new InvalidDataException($"FHID Info body was {body.Length} bytes, expected exactly 128.");
        }
        var info = ParseDeviceInfo(body);
        if (info.ProtocolVersion != ProtocolVersion)
        {
            throw new InvalidDataException($"FHID Info protocol version 0x{info.ProtocolVersion:X4}, expected 0x0200.");
        }
        if (info.ModelId is not (FlintModelId.Hp39gii or FlintModelId.HpPrimeRevC) ||
            info.Stage is not (FlintStage.Bootloader or FlintStage.Os))
        {
            throw new InvalidDataException($"Invalid FHID Info model/stage {info.ModelId}/{info.Stage}.");
        }
        return info;
    }

    internal static FlintHidDisk Disk(FlintHidSession s, CancellationToken ct)
    {
        byte[] body = Rpc(s, FlintHidWire.Command.DiskInfo, ReadOnlySpan<byte>.Empty, ct);
        if (body.Length != 13)
        {
            throw new InvalidDataException($"FHID DiskInfo body was {body.Length} bytes, expected exactly 13.");
        }
        uint blocks = BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(0, 4));
        uint pages = BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(4, 4));
        uint pageSize = BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(8, 4));
        byte kind = body[12];
        if (blocks == 0 || pages == 0 || pageSize == 0 ||
            pages > uint.MaxValue / pageSize ||
            (ulong)blocks * pages * pageSize > uint.MaxValue ||
            kind is not (0 or 1))
        {
            throw new InvalidDataException($"Invalid FHID disk geometry blocks={blocks}, pages/block={pages}, page={pageSize}, kind={kind}.");
        }
        return new FlintHidDisk(blocks, pages, pageSize, kind);
    }

    internal static byte[] Power(FlintHidSession s, FlintHidPower action, CancellationToken ct)
    {
        byte[] response = Rpc(s, FlintHidWire.Command.Power, new[] { (byte)action }, ct);
        if (response.Length != 0) throw new InvalidDataException("FHID Power response must be empty.");
        return response;
    }

    internal static uint Upload(
        FlintHidSession s,
        FlintHidResource resource,
        uint baseOffset,
        ReadOnlySpan<byte> key,
        Stream source,
        uint size,
        bool boot,
        IProgress<FlashOperationProgress>? progress,
        CancellationToken ct)
    {
        ValidateKey(key);
        if (!source.CanSeek)
        {
            throw new ArgumentException("FHID upload requires a seekable source stream.", nameof(source));
        }
        if (size == 0 && resource != FlintHidResource.File)
        {
            throw new ArgumentOutOfRangeException(nameof(size), "FHID upload size must be nonzero for non-file resources.");
        }
        if (boot && resource is not (FlintHidResource.SystemImage or FlintHidResource.RamImage))
        {
            throw new ArgumentException("FinishAndBoot is valid only for SystemImage or RamImage uploads.", nameof(boot));
        }

        long initialPosition = source.Position;
        uint expectedCrc = 0;
        byte[] io = new byte[ChunkMax];
        uint remaining = size;
        while (remaining != 0)
        {
            ct.ThrowIfCancellationRequested();
            int take = (int)Math.Min((uint)io.Length, remaining);
            source.ReadExactly(io.AsSpan(0, take));
            expectedCrc = ChecksumUtils.ComputeCrc32(io.AsSpan(0, take), expectedCrc);
            remaining -= (uint)take;
        }
        source.Position = initialPosition;

        byte[] openBody = BuildOpenBody(resource, access: 1, flags: 0, baseOffset, size, expectedCrc, key);
        byte[] open = Rpc(s, FlintHidWire.Command.StreamOpen, openBody, ct);
        if (open.Length != 10)
        {
            throw new InvalidDataException($"StreamOpen write response was {open.Length} bytes, expected 10.");
        }
        uint id = BinaryPrimitives.ReadUInt32LittleEndian(open.AsSpan(0, 4));
        uint actualSize = BinaryPrimitives.ReadUInt32LittleEndian(open.AsSpan(4, 4));
        ushort maxChunk = BinaryPrimitives.ReadUInt16LittleEndian(open.AsSpan(8, 2));
        if (id == 0 || maxChunk == 0 || maxChunk > ChunkMax || actualSize != size)
        {
            throw new InvalidDataException($"Invalid write StreamOpen result id={id}, size={actualSize}/{size}, chunk={maxChunk}.");
        }
        if (resource != FlintHidResource.File && maxChunk != ChunkMax)
        {
            throw new InvalidDataException($"FHID {resource} writes require a 2048-byte chunk size, got {maxChunk}.");
        }

        uint offset = 0;
        uint crc = 0;
        byte[] writeBody = new byte[12 + maxChunk];
        var watch = Stopwatch.StartNew();
        long lastProgressBytes = -65536;
        long lastProgressMs = 0;
        try
        {
            while (offset < size)
            {
                ct.ThrowIfCancellationRequested();
                int take = (int)Math.Min((uint)maxChunk, size - offset);
                source.ReadExactly(io.AsSpan(0, take));
                crc = ChecksumUtils.ComputeCrc32(io.AsSpan(0, take), crc);
                BinaryPrimitives.WriteUInt32LittleEndian(writeBody.AsSpan(0, 4), id);
                BinaryPrimitives.WriteUInt32LittleEndian(writeBody.AsSpan(4, 4), offset);
                BinaryPrimitives.WriteUInt32LittleEndian(writeBody.AsSpan(8, 4), crc);
                io.AsSpan(0, take).CopyTo(writeBody.AsSpan(12));
                byte[] ack = Rpc(s, FlintHidWire.Command.StreamWrite, writeBody.AsSpan(0, 12 + take), ct);
                if (ack.Length != 4 || BinaryPrimitives.ReadUInt32LittleEndian(ack) != offset + take)
                {
                    throw new InvalidDataException($"StreamWrite returned invalid next offset at {offset}.");
                }
                offset += (uint)take;
                ReportProgress(progress, "Writing", offset, size, watch, ref lastProgressBytes, ref lastProgressMs);
            }

            byte[] closeBody = new byte[5];
            BinaryPrimitives.WriteUInt32LittleEndian(closeBody.AsSpan(0, 4), id);
            closeBody[4] = boot ? (byte)2 : (byte)1;
            s.SetTimeouts(120000, 15000);
            byte[] close;
            try
            {
                close = Rpc(s, FlintHidWire.Command.StreamClose, closeBody, ct);
            }
            finally
            {
                s.SetTimeouts(15000, 15000);
            }
            if (close.Length != 4 || BinaryPrimitives.ReadUInt32LittleEndian(close) != crc)
            {
                throw new InvalidDataException("StreamClose final cumulative CRC mismatch.");
            }
            ReportProgress(progress, "Writing", size, size, watch, ref lastProgressBytes, ref lastProgressMs, force: true);
            return offset;
        }
        catch
        {
            TryAbort(s, id);
            throw;
        }
    }

    internal static uint Download(
        FlintHidSession s,
        FlintHidResource resource,
        uint baseOffset,
        uint size,
        ReadOnlySpan<byte> key,
        Stream destination,
        Action<uint, uint>? onFlags,
        IProgress<FlashOperationProgress>? progress,
        CancellationToken ct)
    {
        ValidateKey(key);
        uint openSize = resource == FlintHidResource.File ? 0 : size;
        if (resource != FlintHidResource.File && size == 0)
        {
            throw new ArgumentOutOfRangeException(nameof(size), "FHID download size must be nonzero.");
        }
        byte[] open = Rpc(s, FlintHidWire.Command.StreamOpen,
            BuildOpenBody(resource, access: 0, flags: 0, baseOffset, openSize, crc: 0, key), ct);
        if (open.Length != 10)
        {
            throw new InvalidDataException($"StreamOpen read response was {open.Length} bytes, expected 10.");
        }
        uint id = BinaryPrimitives.ReadUInt32LittleEndian(open.AsSpan(0, 4));
        uint actualSize = BinaryPrimitives.ReadUInt32LittleEndian(open.AsSpan(4, 4));
        ushort maxChunk = BinaryPrimitives.ReadUInt16LittleEndian(open.AsSpan(8, 2));
        if (id == 0 || maxChunk == 0 || maxChunk > ChunkMax ||
            (resource == FlintHidResource.File ? actualSize > size && size != 0 : actualSize != size))
        {
            throw new InvalidDataException($"Invalid read StreamOpen result id={id}, size={actualSize}/{size}, chunk={maxChunk}.");
        }
        if (resource == FlintHidResource.File)
        {
            size = actualSize;
        }
        else if (maxChunk != ChunkMax)
        {
            throw new InvalidDataException($"FHID {resource} reads require a 2048-byte chunk size, got {maxChunk}.");
        }

        uint offset = 0;
        uint crc = 0;
        byte[] req = new byte[10];
        var watch = Stopwatch.StartNew();
        long lastProgressBytes = -65536;
        long lastProgressMs = 0;
        try
        {
            while (offset < size)
            {
                ct.ThrowIfCancellationRequested();
                ushort take = (ushort)Math.Min((uint)maxChunk, size - offset);
                BinaryPrimitives.WriteUInt32LittleEndian(req.AsSpan(0, 4), id);
                BinaryPrimitives.WriteUInt32LittleEndian(req.AsSpan(4, 4), offset);
                BinaryPrimitives.WriteUInt16LittleEndian(req.AsSpan(8, 2), take);
                byte[] response = Rpc(s, FlintHidWire.Command.StreamRead, req, ct);
                if (response.Length != 8 + take)
                {
                    throw new InvalidDataException($"StreamRead returned {response.Length} bytes for a {take}-byte chunk.");
                }
                uint responseCrc = BinaryPrimitives.ReadUInt32LittleEndian(response.AsSpan(0, 4));
                uint flags = BinaryPrimitives.ReadUInt32LittleEndian(response.AsSpan(4, 4));
                crc = ChecksumUtils.ComputeCrc32(response.AsSpan(8, take), crc);
                if (responseCrc != crc)
                {
                    throw new InvalidDataException($"StreamRead cumulative CRC mismatch at offset {offset}.");
                }
                if ((flags & ~1u) != 0)
                {
                    throw new InvalidDataException($"StreamRead returned unknown flags 0x{flags:X8}.");
                }
                if (flags != 0 && resource != FlintHidResource.Nand)
                {
                    throw new InvalidDataException($"StreamRead returned provider flags 0x{flags:X8} for non-NAND resource {resource}.");
                }
                if (flags != 0 && onFlags is null)
                {
                    throw new InvalidDataException($"Unexpected StreamRead flags 0x{flags:X8}.");
                }
                if ((flags & 1u) != 0) onFlags?.Invoke(offset, take);
                destination.Write(response, 8, take);
                offset += take;
                ReportProgress(progress, "Reading", offset, size, watch, ref lastProgressBytes, ref lastProgressMs);
            }

            byte[] closeBody = new byte[5];
            BinaryPrimitives.WriteUInt32LittleEndian(closeBody.AsSpan(0, 4), id);
            closeBody[4] = 1;
            byte[] close = Rpc(s, FlintHidWire.Command.StreamClose, closeBody, ct);
            if (close.Length != 4 || BinaryPrimitives.ReadUInt32LittleEndian(close) != crc)
            {
                throw new InvalidDataException("StreamClose final read CRC mismatch.");
            }
            ReportProgress(progress, "Reading", size, size, watch, ref lastProgressBytes, ref lastProgressMs, force: true);
            return offset;
        }
        catch
        {
            TryAbort(s, id);
            throw;
        }
    }

    internal static DeviceCapabilities MapCaps(FlintHidHello hello)
    {
        var caps = DeviceCapabilities.None;
        if (hello.Caps.HasFlag(FlintHidCaps.Info)) caps |= DeviceCapabilities.FlintInfo | DeviceCapabilities.DiagnosticProbe;
        if (hello.Caps.HasFlag(FlintHidCaps.RemoteCalc)) caps |= DeviceCapabilities.RemoteCalc;
        if (hello.Caps.HasFlag(FlintHidCaps.Ota))
        {
            caps |= DeviceCapabilities.OtaFlash;
            if (hello.Stage == FlintStage.Bootloader) caps |= DeviceCapabilities.FlashPrimeOs | DeviceCapabilities.FlashFlintOs;
        }
        if (hello.Caps.HasFlag(FlintHidCaps.RamBoot)) caps |= DeviceCapabilities.BootRamLoader;
        if (hello.Caps.HasFlag(FlintHidCaps.NandRead)) caps |= DeviceCapabilities.BackupRawFlash;
        if (hello.Caps.HasFlag(FlintHidCaps.NandRestore)) caps |= DeviceCapabilities.RestoreRawFlash;
        if (hello.Caps.HasFlag(FlintHidCaps.Format)) caps |= DeviceCapabilities.FormatFat;
        if (hello.Caps.HasFlag(FlintHidCaps.SelfTest)) caps |= DeviceCapabilities.NandSelfTest;
        if ((hello.Caps & (FlintHidCaps.FileRead | FlintHidCaps.FileWrite)) != 0) caps |= DeviceCapabilities.ManageFiles;
        if (hello.Caps.HasFlag(FlintHidCaps.FileWrite)) caps |= DeviceCapabilities.WriteFiles;
        if (hello.Caps.HasFlag(FlintHidCaps.Reboot)) caps |= DeviceCapabilities.Reboot;
        if (hello.Caps.HasFlag(FlintHidCaps.Bootloader)) caps |= DeviceCapabilities.RebootBootloader;
        if (hello.Caps.HasFlag(FlintHidCaps.Off)) caps |= DeviceCapabilities.PowerOff;
        return caps;
    }

    internal async Task<RemoteCalcResult> EvaluateAsync(
        HidDeviceDescriptor d,
        RemoteCalcRequest request,
        CancellationToken ct)
    {
        byte[] expr;
        try
        {
            expr = new UTF8Encoding(false, true).GetBytes(request.Expression);
        }
        catch (EncoderFallbackException)
        {
            return new RemoteCalcResult(false, 255, false, string.Empty, string.Empty, 0,
                "Expression is not valid Unicode/UTF-8.");
        }
        if (expr.Length == 0 || expr.Length > 191 || expr.AsSpan().IndexOf((byte)0) >= 0)
        {
            return new RemoteCalcResult(false, 255, false, string.Empty, string.Empty, 0,
                "Expression length must be 1..191 UTF-8 bytes and must not contain NUL.");
        }
        byte flags = 0;
        if (request.Approximate) flags |= 1;
        if (request.OverrideDegrees is bool deg)
        {
            flags |= 2;
            if (deg) flags |= 4;
        }
        if (request.SyncHistory) flags |= 8;
        byte[] startBody = new byte[4 + expr.Length];
        startBody[0] = flags;
        BinaryPrimitives.WriteUInt16LittleEndian(startBody.AsSpan(2, 2), (ushort)expr.Length);
        expr.CopyTo(startBody.AsSpan(4));

        bool accepted = false;
        try
        {
            await UseAsync(d, s =>
            {
                var (status, _) = s.Call(FlintHidWire.Command.CalcStart, startBody, ct);
                if (status != FlintHidWire.Status.Ok)
                {
                    throw new IOException($"FHID CalcStart failed with status {status}.");
                }
                accepted = true;
                return true;
            }, ct).ConfigureAwait(false);

            var deadline = Stopwatch.StartNew();
            while (deadline.Elapsed < TimeSpan.FromSeconds(30))
            {
                ct.ThrowIfCancellationRequested();
                var polled = await UseAsync(d, s => s.Call(FlintHidWire.Command.CalcPoll, ReadOnlySpan<byte>.Empty, ct), ct).ConfigureAwait(false);
                if (polled.Status == FlintHidWire.Status.Busy)
                {
                    await Task.Delay(100, ct).ConfigureAwait(false);
                    continue;
                }
                if (polled.Status != FlintHidWire.Status.Ok)
                {
                    return new RemoteCalcResult(false, 255, false, string.Empty, string.Empty, 0,
                        $"Remote calculation failed: {polled.Status}");
                }
                return ParseCalcResult(polled.Body);
            }
            if (accepted) await AbandonAcceptedCalcAsync(d).ConfigureAwait(false);
            return new RemoteCalcResult(false, 255, false, string.Empty, string.Empty, 0,
                "Remote calculation timed out and cancellation was requested.");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            if (accepted) await AbandonAcceptedCalcAsync(d).ConfigureAwait(false);
            throw;
        }
    }

    internal async Task<OperationResult> AbortCalcAsync(HidDeviceDescriptor d, CancellationToken ct)
    {
        try
        {
            await UseAsync(d, s =>
            {
                Rpc(s, FlintHidWire.Command.CalcCancel, ReadOnlySpan<byte>.Empty, ct);
                return true;
            }, ct).ConfigureAwait(false);
            return OperationResult.Ok("Remote calculation cancel requested.");
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or TimeoutException)
        {
            return OperationResult.Fail($"Remote calculation cancel failed: {ex.Message}");
        }
    }

    private async Task AbandonAcceptedCalcAsync(HidDeviceDescriptor d)
    {
        try
        {
            await UseAsync(d, s =>
            {
                Rpc(s, FlintHidWire.Command.CalcCancel, ReadOnlySpan<byte>.Empty, CancellationToken.None);
                return true;
            }, CancellationToken.None).ConfigureAwait(false);
        }
        catch
        {
        }

        var deadline = Stopwatch.StartNew();
        while (deadline.Elapsed < TimeSpan.FromSeconds(2))
        {
            try
            {
                var polled = await UseAsync(d, s =>
                    s.Call(FlintHidWire.Command.CalcPoll, ReadOnlySpan<byte>.Empty, CancellationToken.None),
                    CancellationToken.None).ConfigureAwait(false);
                if (polled.Status != FlintHidWire.Status.Busy) return;
            }
            catch
            {
                return;
            }
            try
            {
                await Task.Delay(100, CancellationToken.None).ConfigureAwait(false);
            }
            catch
            {
                return;
            }
        }
    }

    internal static RemoteCalcResult ParseCalcResult(byte[] body)
    {
        if (body.Length < 12)
        {
            throw new InvalidDataException($"Short FHID CalcPoll body ({body.Length} bytes).");
        }
        byte calcStatus = body[0];
        bool isApprox = body[1] != 0;
        ushort outLen = BinaryPrimitives.ReadUInt16LittleEndian(body.AsSpan(2, 2));
        ushort altLen = BinaryPrimitives.ReadUInt16LittleEndian(body.AsSpan(4, 2));
        uint elapsed = BinaryPrimitives.ReadUInt32LittleEndian(body.AsSpan(8, 4));
        if (body.Length != 12 + outLen + altLen)
        {
            throw new InvalidDataException("FHID CalcPoll string lengths do not exactly match the response.");
        }
        return new RemoteCalcResult(
            true,
            calcStatus,
            isApprox,
            Encoding.UTF8.GetString(body, 12, outLen),
            Encoding.UTF8.GetString(body, 12 + outLen, altLen),
            elapsed);
    }

    internal static byte[] BuildOpenBody(
        FlintHidResource resource,
        byte access,
        ushort flags,
        uint baseOffset,
        uint size,
        uint crc,
        ReadOnlySpan<byte> key)
    {
        ValidateKey(key);
        byte[] body = new byte[16 + key.Length];
        body[0] = (byte)resource;
        body[1] = access;
        BinaryPrimitives.WriteUInt16LittleEndian(body.AsSpan(2, 2), flags);
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(4, 4), baseOffset);
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(8, 4), size);
        BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(12, 4), crc);
        key.CopyTo(body.AsSpan(16));
        return body;
    }

    private static FlintDeviceInfo ParseDeviceInfo(ReadOnlySpan<byte> body)
    {
        static string ReadCString(ReadOnlySpan<byte> span)
        {
            int nul = span.IndexOf((byte)0);
            return Encoding.UTF8.GetString(nul >= 0 ? span[..nul] : span);
        }

        return new FlintDeviceInfo(
            ProtocolVersion: BinaryPrimitives.ReadUInt16LittleEndian(body.Slice(0, 2)),
            ModelId: (FlintModelId)body[2],
            Stage: (FlintStage)body[3],
            RawCaps: BinaryPrimitives.ReadUInt32LittleEndian(body.Slice(4, 4)),
            CpuHz: BinaryPrimitives.ReadUInt32LittleEndian(body.Slice(8, 4)),
            HclkHz: BinaryPrimitives.ReadUInt32LittleEndian(body.Slice(12, 4)),
            PclkHz: BinaryPrimitives.ReadUInt32LittleEndian(body.Slice(16, 4)),
            BatteryMv: BinaryPrimitives.ReadUInt32LittleEndian(body.Slice(20, 4)),
            HeapFreeBytes: BinaryPrimitives.ReadUInt32LittleEndian(body.Slice(24, 4)),
            HeapTotalBytes: BinaryPrimitives.ReadUInt32LittleEndian(body.Slice(28, 4)),
            StorageFreeKb: BinaryPrimitives.ReadUInt32LittleEndian(body.Slice(32, 4)),
            StorageTotalKb: BinaryPrimitives.ReadUInt32LittleEndian(body.Slice(36, 4)),
            NandVirtualBytes: BinaryPrimitives.ReadUInt32LittleEndian(body.Slice(40, 4)),
            FlintOsRomSize: BinaryPrimitives.ReadUInt32LittleEndian(body.Slice(44, 4)),
            StockRomSize: BinaryPrimitives.ReadUInt32LittleEndian(body.Slice(48, 4)),
            UptimeMs: BinaryPrimitives.ReadUInt32LittleEndian(body.Slice(52, 4)),
            DramBase: BinaryPrimitives.ReadUInt32LittleEndian(body.Slice(56, 4)),
            DramLimit: BinaryPrimitives.ReadUInt32LittleEndian(body.Slice(60, 4)),
            LoaderBase: BinaryPrimitives.ReadUInt32LittleEndian(body.Slice(64, 4)),
            FirmwareVersion: ReadCString(body.Slice(72, 32)),
            PlatformName: ReadCString(body.Slice(104, 24)));
    }

    private static void ValidateKey(ReadOnlySpan<byte> key)
    {
        if (key.Length > 255 || key.IndexOf((byte)0) >= 0)
        {
            throw new ArgumentException("FHID key must be at most 255 bytes and contain no NUL.", nameof(key));
        }
        try
        {
            _ = new UTF8Encoding(false, true).GetString(key);
        }
        catch (DecoderFallbackException ex)
        {
            throw new ArgumentException("FHID key is not valid UTF-8.", nameof(key), ex);
        }
    }

    private static void TryAbort(FlintHidSession s, uint id)
    {
        try
        {
            byte[] body = new byte[5];
            BinaryPrimitives.WriteUInt32LittleEndian(body.AsSpan(0, 4), id);
            body[4] = 0;
            _ = s.Call(FlintHidWire.Command.StreamClose, body, CancellationToken.None);
        }
        catch
        {
        }
    }

    private static void ReportProgress(
        IProgress<FlashOperationProgress>? progress,
        string stage,
        long done,
        long total,
        Stopwatch watch,
        ref long lastBytes,
        ref long lastMilliseconds,
        bool force = false)
    {
        if (progress == null) return;
        long nowMs = watch.ElapsedMilliseconds;
        if (!force && done - lastBytes < 65536 && nowMs - lastMilliseconds < 100) return;
        lastBytes = done;
        lastMilliseconds = nowMs;
        double speed = watch.Elapsed.TotalSeconds > 0 ? done / watch.Elapsed.TotalSeconds : 0;
        progress.Report(new FlashOperationProgress(
            stage,
            done,
            total,
            0,
            0,
            speed,
            null,
            $"{done}/{total} bytes"));
    }
}
