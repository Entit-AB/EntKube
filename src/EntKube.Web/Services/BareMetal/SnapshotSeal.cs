using System.Buffers.Binary;
using System.Security.Cryptography;

namespace EntKube.Web.Services.BareMetal;

/// <summary>
/// Seals an etcd snapshot before it leaves EntKube, and opens it again for a restore.
///
/// A snapshot holds every Secret in the cluster, and the whole point of it is that it is
/// kept somewhere the cluster does not control. So what is stored there must be useless
/// without the cluster's snapshot key, which stays in the vault.
///
/// The file is sealed in pieces, because a snapshot can be gigabytes and must not be held
/// in memory. Each piece is encrypted and signed with AES-256-GCM. Three things are bound
/// into every piece so that a damaged file is refused instead of half-restored:
///   - its position, so pieces cannot be reordered or dropped from the middle;
///   - whether it is the last one, so a file cut short is recognised as incomplete;
///   - a key of its own per file, derived from the cluster's key and a random value stored
///     in the file. GCM breaks if the same key ever seals two pieces under the same counter;
///     with a key per file the counter can simply start at zero every time, however many
///     snapshots a cluster takes over the years.
/// </summary>
public static class SnapshotSeal
{
    private static readonly byte[] Magic = "EKSNAP1\n"u8.ToArray();

    private const int SaltLength = 32;
    private const int TagLength = 16;
    private const int DefaultPieceLength = 1024 * 1024;
    private const int LargestPieceLength = 16 * 1024 * 1024;

    /// <summary>How many bytes come before the first piece: the marker and the per-file random value.</summary>
    public static int HeaderLength => Magic.Length + SaltLength;

    /// <summary>A fresh key for one cluster's snapshots.</summary>
    public static byte[] NewKey() => RandomNumberGenerator.GetBytes(32);

    /// <summary>
    /// Read a snapshot and write it out sealed. The last piece is always written, even for
    /// an empty snapshot, because it is the last piece that says the file is complete.
    /// </summary>
    public static async Task SealAsync(Stream snapshot, Stream sealedFile, byte[] key, int pieceLength = DefaultPieceLength, CancellationToken ct = default)
    {
        byte[] salt = RandomNumberGenerator.GetBytes(SaltLength);
        using AesGcm aes = new AesGcm(FileKey(key, salt), TagLength);

        await sealedFile.WriteAsync(Magic, ct);
        await sealedFile.WriteAsync(salt, ct);

        // We read one piece ahead, so that when we write a piece we already know
        // whether another follows.

        byte[] current = new byte[pieceLength];
        byte[] next = new byte[pieceLength];
        int currentLength = await ReadFullyAsync(snapshot, current, ct);
        ulong position = 0;

        while (true)
        {
            int nextLength = currentLength == pieceLength ? await ReadFullyAsync(snapshot, next, ct) : 0;
            bool isLast = nextLength == 0;

            byte[] cipher = new byte[currentLength];
            byte[] tag = new byte[TagLength];
            aes.Encrypt(NonceFor(position), current.AsSpan(0, currentLength), cipher, tag, AssociatedData(isLast));

            byte[] length = new byte[4];
            BinaryPrimitives.WriteInt32BigEndian(length, currentLength);
            await sealedFile.WriteAsync(length, ct);
            await sealedFile.WriteAsync(cipher, ct);
            await sealedFile.WriteAsync(tag, ct);

            if (isLast)
            {
                return;
            }

            (current, next) = (next, current);
            currentLength = nextLength;
            position++;
        }
    }

    /// <summary>
    /// Read a sealed file and write the snapshot out. Anything that is not exactly what was
    /// sealed with this key is refused with a reason an operator can act on.
    /// </summary>
    public static async Task OpenAsync(Stream sealedFile, Stream snapshot, byte[] key, CancellationToken ct = default)
    {
        byte[] header = new byte[HeaderLength];

        if (await ReadFullyAsync(sealedFile, header, ct) != HeaderLength || !header.AsSpan(0, Magic.Length).SequenceEqual(Magic))
        {
            throw new InvalidDataException("This is not a sealed snapshot. The storage may have returned an error page, or the wrong object was chosen.");
        }

        using AesGcm aes = new AesGcm(FileKey(key, header[Magic.Length..]), TagLength);

        byte[] lengthBytes = new byte[4];
        ulong position = 0;

        while (true)
        {
            // Every piece starts with its length. If the file ends here, the last piece
            // never came: the upload stopped, or the file was cut.

            if (await ReadFullyAsync(sealedFile, lengthBytes, ct) != lengthBytes.Length)
            {
                throw new InvalidDataException("The sealed snapshot is incomplete: it ends before its last piece. It was probably cut off while it was being stored.");
            }

            int length = BinaryPrimitives.ReadInt32BigEndian(lengthBytes);

            if (length < 0 || length > LargestPieceLength)
            {
                throw new InvalidDataException("The sealed snapshot is damaged: a piece claims an impossible size.");
            }

            byte[] cipher = new byte[length];
            byte[] tag = new byte[TagLength];

            if (await ReadFullyAsync(sealedFile, cipher, ct) != length || await ReadFullyAsync(sealedFile, tag, ct) != TagLength)
            {
                throw new InvalidDataException("The sealed snapshot is incomplete: it ends in the middle of a piece.");
            }

            // We do not know yet whether this is the last piece, and the answer is part of
            // what was signed. So we try it as a middle piece, and if that does not verify,
            // as the last one. A piece that verifies as neither was not sealed with this key,
            // or was changed, or is out of place.

            byte[] plain = new byte[length];
            bool isLast = false;

            if (!TryDecrypt(aes, position, cipher, tag, plain, isLast: false))
            {
                if (!TryDecrypt(aes, position, cipher, tag, plain, isLast: true))
                {
                    throw new InvalidDataException(position == 0
                        ? "The snapshot was not sealed with this cluster's key, or it has been changed since."
                        : "The sealed snapshot is damaged: a piece has been changed or is out of place.");
                }

                isLast = true;
            }

            await snapshot.WriteAsync(plain, ct);

            if (isLast)
            {
                return;
            }

            position++;
        }
    }

    private static bool TryDecrypt(AesGcm aes, ulong position, byte[] cipher, byte[] tag, byte[] plain, bool isLast)
    {
        try
        {
            aes.Decrypt(NonceFor(position), cipher, tag, plain, AssociatedData(isLast));
            return true;
        }
        catch (AuthenticationTagMismatchException)
        {
            return false;
        }
    }

    /// <summary>The key for one file: the cluster's key mixed with the file's own random value.</summary>
    private static byte[] FileKey(byte[] key, byte[] salt) =>
        HKDF.DeriveKey(HashAlgorithmName.SHA256, key, outputLength: 32, salt: salt, info: "entkube etcd snapshot"u8.ToArray());

    /// <summary>The value that must never repeat under one key: here simply the piece's position, since every file has its own key.</summary>
    private static byte[] NonceFor(ulong position)
    {
        byte[] nonce = new byte[12];
        BinaryPrimitives.WriteUInt64BigEndian(nonce.AsSpan(4), position);
        return nonce;
    }

    private static byte[] AssociatedData(bool isLast) => [isLast ? (byte)1 : (byte)0];

    private static async Task<int> ReadFullyAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        int total = 0;

        while (total < buffer.Length)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(total), ct);

            if (read == 0)
            {
                break;
            }

            total += read;
        }

        return total;
    }
}
