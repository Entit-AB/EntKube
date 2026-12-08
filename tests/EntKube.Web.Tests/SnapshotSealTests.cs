using System.Security.Cryptography;
using EntKube.Web.Services.BareMetal;
using FluentAssertions;

namespace EntKube.Web.Tests;

/// <summary>
/// An etcd snapshot holds every Secret in the cluster, and it is kept on storage the cluster
/// does not control. So it is sealed before it leaves EntKube. These tests say what the seal
/// promises: what went in comes out, and anything else is refused rather than half-restored.
/// </summary>
public class SnapshotSealTests
{
    private static readonly byte[] Key = RandomNumberGenerator.GetBytes(32);

    private static async Task<byte[]> Seal(byte[] plain, int chunkSize = 16)
    {
        using MemoryStream sealedStream = new MemoryStream();
        await SnapshotSeal.SealAsync(new MemoryStream(plain), sealedStream, Key, chunkSize);
        return sealedStream.ToArray();
    }

    private static async Task<byte[]> Open(byte[] sealedBytes, byte[]? key = null)
    {
        using MemoryStream plain = new MemoryStream();
        await SnapshotSeal.OpenAsync(new MemoryStream(sealedBytes), plain, key ?? Key);
        return plain.ToArray();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(16)]
    [InlineData(17)]
    [InlineData(1000)]
    public async Task WhatIsSealed_ComesBackExactly(int length)
    {
        // Arrange — lengths below, at and across the size of one piece.
        byte[] snapshot = RandomNumberGenerator.GetBytes(length);

        // Act
        byte[] opened = await Open(await Seal(snapshot));

        // Assert
        opened.Should().Equal(snapshot);
    }

    [Fact]
    public async Task TheSealedFile_DoesNotContainTheSnapshot()
    {
        // Arrange
        byte[] snapshot = System.Text.Encoding.UTF8.GetBytes("database-password=hunter2-hunter2-hunter2");

        // Act
        byte[] sealedBytes = await Seal(snapshot);

        // Assert
        System.Text.Encoding.Latin1.GetString(sealedBytes).Should().NotContain("hunter2");
    }

    [Fact]
    public async Task SealingTheSameSnapshotTwice_GivesDifferentFiles()
    {
        // Arrange
        byte[] snapshot = RandomNumberGenerator.GetBytes(100);

        // Act / Assert — otherwise two files would show that nothing changed in between.
        (await Seal(snapshot)).Should().NotEqual(await Seal(snapshot));
    }

    [Fact]
    public async Task OpeningWithAnotherKey_IsRefused()
    {
        // Arrange
        byte[] sealedBytes = await Seal(RandomNumberGenerator.GetBytes(100));

        // Act
        Func<Task> open = () => Open(sealedBytes, RandomNumberGenerator.GetBytes(32));

        // Assert
        await open.Should().ThrowAsync<InvalidDataException>().WithMessage("*not sealed with this cluster's key*");
    }

    [Fact]
    public async Task AFileWithOneByteChanged_IsRefused()
    {
        // Arrange
        byte[] sealedBytes = await Seal(RandomNumberGenerator.GetBytes(100));
        sealedBytes[sealedBytes.Length / 2] ^= 0x01;

        // Act
        Func<Task> open = () => Open(sealedBytes);

        // Assert
        await open.Should().ThrowAsync<InvalidDataException>();
    }

    [Fact]
    public async Task AFileCutOffAfterAWholePiece_IsRefused()
    {
        // Arrange — an upload that stopped half way still ends on a piece that verifies.
        // Only the last piece says "this is the end", so a file without it is not a snapshot.
        byte[] whole = await Seal(RandomNumberGenerator.GetBytes(64), chunkSize: 16);
        int header = SnapshotSeal.HeaderLength;
        int piece = 4 + 16 + 16;
        byte[] cut = whole[..(header + (2 * piece))];

        // Act
        Func<Task> open = () => Open(cut);

        // Assert
        await open.Should().ThrowAsync<InvalidDataException>().WithMessage("*incomplete*");
    }

    [Fact]
    public async Task AFileWithTwoPiecesSwapped_IsRefused()
    {
        // Arrange
        byte[] whole = await Seal(RandomNumberGenerator.GetBytes(64), chunkSize: 16);
        int header = SnapshotSeal.HeaderLength;
        int piece = 4 + 16 + 16;
        byte[] swapped = [.. whole[..header], .. whole[(header + piece)..(header + (2 * piece))], .. whole[header..(header + piece)], .. whole[(header + (2 * piece))..]];

        // Act
        Func<Task> open = () => Open(swapped);

        // Assert
        await open.Should().ThrowAsync<InvalidDataException>();
    }

    [Fact]
    public async Task SomethingThatIsNotASealedSnapshot_IsRefused()
    {
        // Act
        Func<Task> open = () => Open(System.Text.Encoding.UTF8.GetBytes("<html>404 Not Found</html>"));

        // Assert
        await open.Should().ThrowAsync<InvalidDataException>().WithMessage("*not a sealed snapshot*");
    }
}
