using System.Buffers.Binary;
using System.Text;
using QuickDrop.Desktop.Models;

namespace QuickDrop.Tests;

public class BinaryFramingTests
{
    [Fact]
    public void BinaryHeader_ExactLayout_MatchesSpecification()
    {
        var transferId = "12345678-1234-1234-1234-123456789abc";
        uint chunkIndex = 42;
        var payload = new byte[ProtocolConstants.ChunkSize];
        Random.Shared.NextBytes(payload);

        // Create framed buffer
        var totalLength = ProtocolConstants.BinaryHeaderSize + payload.Length;
        var framed = new byte[totalLength];

        // 36 bytes UUID
        var uuidBytes = Encoding.ASCII.GetBytes(transferId.PadRight(36)[..36]);
        Array.Copy(uuidBytes, 0, framed, 0, 36);

        // 4 bytes uint32 big-endian chunkIndex
        BinaryPrimitives.WriteUInt32BigEndian(framed.AsSpan(36, 4), chunkIndex);

        // Payload
        payload.CopyTo(framed.AsSpan(ProtocolConstants.BinaryHeaderSize));

        // Assert header length
        Assert.Equal(40, ProtocolConstants.BinaryHeaderSize);

        // Unpack and verify
        var parsedTransferId = Encoding.ASCII.GetString(framed, 0, 36);
        var parsedIndex = BinaryPrimitives.ReadUInt32BigEndian(framed.AsSpan(36, 4));
        var parsedPayload = framed.AsSpan(ProtocolConstants.BinaryHeaderSize).ToArray();

        Assert.Equal(transferId, parsedTransferId);
        Assert.Equal(chunkIndex, parsedIndex);
        Assert.Equal(payload, parsedPayload);
    }

    [Theory]
    [InlineData(0)]             // Empty payload (header only)
    [InlineData(100)]           // Small payload
    [InlineData(512 * 1024)]    // Standard 512 KB chunk
    [InlineData(1024 * 1024)]   // 1 MB chunk
    public void BinaryFraming_BoundaryPayloadSizes_PreservesData(int payloadSize)
    {
        var transferId = Guid.NewGuid().ToString();
        uint chunkIndex = 0;
        var payload = new byte[payloadSize];
        if (payloadSize > 0)
        {
            payload[0] = 0xAA;
            payload[^1] = 0xBB;
        }

        var framed = new byte[ProtocolConstants.BinaryHeaderSize + payloadSize];
        Encoding.ASCII.GetBytes(transferId.PadRight(36)[..36]).CopyTo(framed, 0);
        BinaryPrimitives.WriteUInt32BigEndian(framed.AsSpan(36, 4), chunkIndex);
        payload.CopyTo(framed, ProtocolConstants.BinaryHeaderSize);

        Assert.Equal(ProtocolConstants.BinaryHeaderSize + payloadSize, framed.Length);

        if (payloadSize > 0)
        {
            Assert.Equal(0xAA, framed[ProtocolConstants.BinaryHeaderSize]);
            Assert.Equal(0xBB, framed[^1]);
        }
    }
}
