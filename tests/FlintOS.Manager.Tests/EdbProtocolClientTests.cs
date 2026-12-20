using FlintOS.Manager.Core.Protocols;
using FlintOS.Manager.Devices.Hp39gii;
using FlintOS.Manager.Devices.Transport;
using Xunit;

namespace FlintOS.Manager.Tests;

public sealed class EdbProtocolClientTests
{
    private sealed class FakeEdbTransport : IBlockEdbTransport
    {
        public string DevicePath => "/dev/fake";
        public string MountPoint => "/tmp/fake";
        public List<string> SentCommands { get; } = new();
        public List<byte[]> WrittenData { get; } = new();
        public Queue<string> Responses { get; } = new();
        public Queue<byte[]> ReadDataChunks { get; } = new();
        public Func<string, string?>? CommandHandler { get; set; }
        public Action<string>? OnWriteCommand { get; set; }

        public Task WriteCommandAsync(string command, CancellationToken ct = default)
        {
            SentCommands.Add(command);
            OnWriteCommand?.Invoke(command);
            string? auto = CommandHandler?.Invoke(command);
            if (auto is not null)
            {
                Responses.Enqueue(auto);
            }
            return Task.CompletedTask;
        }

        public Task<string> ReadCommandResponseAsync(CancellationToken ct = default) =>
            Task.FromResult(Responses.Count > 0 ? Responses.Dequeue() : string.Empty);

        public Task WriteDataAsync(ReadOnlyMemory<byte> data, CancellationToken ct = default)
        {
            WrittenData.Add(data.ToArray());
            return Task.CompletedTask;
        }

        public Task<int> ReadDataAsync(Memory<byte> buffer, CancellationToken ct = default)
        {
            byte[] chunk = ReadDataChunks.Count > 0 ? ReadDataChunks.Dequeue() : new byte[EdbProtocolClient.ChunkBytes];
            chunk.CopyTo(buffer.Span);
            return Task.FromResult(chunk.Length);
        }

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    [Fact]
    public async Task PingAndFlashInfo_ParseGeometry()
    {
        await using var fake = new FakeEdbTransport();
        fake.Responses.Enqueue("PONG\n");
        fake.Responses.Enqueue("FI:1024,64,2048\n");

        var client = new EdbProtocolClient(fake);
        Assert.True(await client.PingAsync(1));

        var (geom, supported) = await client.GetFlashInfoAsync();
        Assert.True(supported);
        Assert.Equal(1024u, geom.Blocks);
        Assert.Equal(64u, geom.PagesPerBlock);
        Assert.Equal(2048u, geom.PageSizeBytes);
    }

    [Fact]
    public async Task ReadPagesChunk_RetriesOnChecksumMismatch_AndReportsEccMask()
    {
        byte[] badPayload = Enumerable.Repeat((byte)0x11, EdbProtocolClient.ChunkBytes).ToArray();
        badPayload[0] ^= 0x01; // guarantee distinct 0x5A additive checksum
        byte[] goodPayload = Enumerable.Range(0, EdbProtocolClient.ChunkBytes).Select(i => (byte)(i & 0xFF)).ToArray();
        byte goodChk = ChecksumUtils.ComputeEdbChecksum(goodPayload);

        await using var fake = new FakeEdbTransport();
        fake.Responses.Enqueue($"RDOK:{goodChk:x2},0000\n");
        fake.ReadDataChunks.Enqueue(badPayload);
        fake.Responses.Enqueue($"RDOK:{goodChk:x2},0005\n");
        fake.ReadDataChunks.Enqueue(goodPayload);

        var client = new EdbProtocolClient(fake);
        byte[] dst = new byte[EdbProtocolClient.ChunkBytes];
        ushort eccMask = await client.ReadPagesChunkAsync(16, dst);

        Assert.Equal((ushort)0x0005, eccMask);
        Assert.Equal(goodPayload, dst);
        Assert.Equal(2, fake.SentCommands.Count(c => c == "READP:16\n"));
    }

    [Fact]
    public async Task FlashImage_RetriesBufchk_ErasesBlock_ProgramsAndSetsNcb()
    {
        byte[] image = Enumerable.Repeat((byte)0xA5, 40000).ToArray();
        byte[] chunk0 = image.AsSpan(0, 32768).ToArray();
        byte[] chunk1 = new byte[32768];
        chunk1.AsSpan().Fill(0xFF);
        image.AsSpan(32768).CopyTo(chunk1);
        byte chk0 = ChecksumUtils.ComputeEdbChecksum(chunk0);
        byte chk1 = ChecksumUtils.ComputeEdbChecksum(chunk1);

        int bufchkCalls = 0;
        await using var fake = new FakeEdbTransport
        {
            CommandHandler = cmd => cmd switch
            {
                "PING\n" => "PONG\n",
                "RESETDBUF\n" => "READY\n",
                "BUFCHK\n" => (++bufchkCalls) switch
                {
                    1 => $"CHKSUM:{(byte)(chk0 ^ 0xFF):x2}\n", // force retry on first attempt
                    2 => $"CHKSUM:{chk0:x2}\n",
                    _ => $"CHKSUM:{chk1:x2}\n",
                },
                _ when cmd.StartsWith("ERASEB:", StringComparison.Ordinal) => "EROK\n",
                _ when cmd.StartsWith("PROGP:", StringComparison.Ordinal) => "PGOK\n",
                _ when cmd.StartsWith("MKNCB:", StringComparison.Ordinal) => "MKOK\n",
                _ => null,
            }
        };

        var client = new EdbProtocolClient(fake);
        using var ms = new MemoryStream(image);
        await client.FlashImageAsync(ms, startPage: 1408, isBootImage: true);

        Assert.Equal(3, fake.WrittenData.Count); // chunk0 (failed), chunk0 (ok), chunk1
        Assert.Contains("ERASEB:22\n", fake.SentCommands);
        Assert.Contains("PROGP:1408,1\n", fake.SentCommands);
        Assert.Contains("PROGP:1424,1\n", fake.SentCommands);
        Assert.Contains("MKNCB: 22, 20\n", fake.SentCommands); // ceil(40000 / 2048) = 20
    }

    [Fact]
    public async Task FlashImage_ErasesBlockZero_WhenRestoringFromStart()
    {
        byte[] image = new byte[32768];
        byte chk = ChecksumUtils.ComputeEdbChecksum(image);

        await using var fake = new FakeEdbTransport
        {
            CommandHandler = cmd => cmd switch
            {
                "PING\n" => "PONG\n",
                "RESETDBUF\n" => "READY\n",
                "BUFCHK\n" => $"CHKSUM:{chk:x2}\n",
                "ERASEB:0\n" => "EROK\n",
                "PROGP:0,0\n" => "PGOK\n",
                _ => null,
            }
        };

        var client = new EdbProtocolClient(fake);
        using var ms = new MemoryStream(image);
        await client.FlashImageAsync(ms, startPage: 0, isBootImage: false);

        Assert.Contains("ERASEB:0\n", fake.SentCommands);
        Assert.Contains("PROGP:0,0\n", fake.SentCommands);
    }

    [Fact]
    public async Task MscAndReboot_SendExpectedCommands()
    {
        await using var fake = new FakeEdbTransport();
        var client = new EdbProtocolClient(fake);
        await client.SwitchToMscDataAsync();
        await client.RebootAsync();

        Assert.Equal(["MSCDATA\n", "REBOOT\n"], fake.SentCommands);
    }

    [Theory]
    [InlineData("Direct EDB write failed (errno=5).")]
    [InlineData("Direct EDB write failed (errno=19).")]
    [InlineData("Direct EDB write failed (errno=108).")]
    [InlineData("WriteFile failed (error=1167).")]
    public async Task MscAndReboot_IgnoreExpectedDisconnectIoException(string errorMessage)
    {
        await using var fake = new FakeEdbTransport
        {
            OnWriteCommand = _ => throw new IOException(errorMessage),
        };
        var client = new EdbProtocolClient(fake);

        await client.SwitchToMscDataAsync();
        await client.RebootAsync();

        Assert.Equal(["MSCDATA\n", "REBOOT\n"], fake.SentCommands);
    }

    [Fact]
    public async Task MscAndReboot_PropagateNonDisconnectIoException()
    {
        await using var fake = new FakeEdbTransport
        {
            OnWriteCommand = _ => throw new IOException("Direct EDB write failed (errno=13)."),
        };
        var client = new EdbProtocolClient(fake);

        await Assert.ThrowsAsync<IOException>(() => client.SwitchToMscDataAsync());
        await Assert.ThrowsAsync<IOException>(() => client.RebootAsync());
    }
}
