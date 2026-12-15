using System.Buffers.Binary;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace ProfileMigrate.Services;

public static class CryptoBundleService
{
    private static readonly byte[] MagicHeaderV1 = Encoding.ASCII.GetBytes("PMENC01!");
    private static readonly byte[] MagicHeaderV2 = Encoding.ASCII.GetBytes("PMENC02!");
    private const int SaltSize = 16;
    private const int NonceSize = 12;
    private const int NoncePrefixSize = 8;
    private const int TagSize = 16;
    private const int KeySize = 32;
    private const int Iterations = 600_000;
    public const int DefaultChunkSize = 1024 * 1024; // 1 MB chunks

    public static void EncryptFile(
        string inputPath,
        string outputPath,
        string passphrase,
        int chunkSize = DefaultChunkSize,
        CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(passphrase))
            throw new ArgumentException("Passphrase cannot be empty.", nameof(passphrase));
        if (chunkSize < 1024 || chunkSize > 16 * 1024 * 1024)
            throw new ArgumentOutOfRangeException(nameof(chunkSize), "Chunk size must be between 1 KB and 16 MB.");

        byte[] salt = RandomNumberGenerator.GetBytes(SaltSize);
        byte[] noncePrefix = RandomNumberGenerator.GetBytes(NoncePrefixSize);
        byte[] key = DeriveKey(passphrase, salt);
        string tempOut = outputPath + ".pmtmp";

        try
        {
            using var aes = new AesGcm(key, TagSize);
            using var src = new FileStream(inputPath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.SequentialScan);
            using (var dst = new FileStream(tempOut, FileMode.Create, FileAccess.Write, FileShare.None, 81920, FileOptions.SequentialScan))
            {
                dst.Write(MagicHeaderV2);
                dst.Write(salt);
                dst.Write(noncePrefix);
                Span<byte> chunkSizeBuf = stackalloc byte[4];
                BinaryPrimitives.WriteInt32LittleEndian(chunkSizeBuf, chunkSize);
                dst.Write(chunkSizeBuf);

                byte[] plainBuf = new byte[chunkSize];
                byte[] cipherBuf = new byte[chunkSize];
                byte[] tag = new byte[TagSize];
                byte[] nonce = new byte[NonceSize];
                Buffer.BlockCopy(noncePrefix, 0, nonce, 0, NoncePrefixSize);
                byte[] aad = new byte[MagicHeaderV2.Length + 4 + 1];
                Buffer.BlockCopy(MagicHeaderV2, 0, aad, 0, MagicHeaderV2.Length);
                Span<byte> chunkHdr = stackalloc byte[5];

                long remaining = src.Length;
                uint chunkIndex = 0;

                try
                {
                    while (true)
                    {
                        ct.ThrowIfCancellationRequested();
                        int read = ReadExactOrEof(src, plainBuf, chunkSize);
                        remaining -= read;
                        bool isLast = remaining <= 0;

                        BinaryPrimitives.WriteUInt32LittleEndian(nonce.AsSpan(NoncePrefixSize, 4), chunkIndex);
                        BinaryPrimitives.WriteUInt32LittleEndian(aad.AsSpan(MagicHeaderV2.Length, 4), chunkIndex);
                        aad[MagicHeaderV2.Length + 4] = isLast ? (byte)1 : (byte)0;

                        aes.Encrypt(nonce, plainBuf.AsSpan(0, read), cipherBuf.AsSpan(0, read), tag, aad);

                        BinaryPrimitives.WriteInt32LittleEndian(chunkHdr, read);
                        chunkHdr[4] = isLast ? (byte)1 : (byte)0;
                        dst.Write(chunkHdr);
                        dst.Write(tag);
                        if (read > 0)
                            dst.Write(cipherBuf, 0, read);

                        if (isLast) break;
                        chunkIndex++;
                    }
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(plainBuf);
                }

                dst.Flush(flushToDisk: true);
            }

            File.Move(tempOut, outputPath, overwrite: true);
        }
        catch
        {
            try { if (File.Exists(tempOut)) File.Delete(tempOut); } catch { }
            throw;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    public static void DecryptFile(
        string inputPath,
        string outputPath,
        string passphrase,
        CancellationToken ct = default)
    {
        if (string.IsNullOrEmpty(passphrase))
            throw new CryptographicException("Passphrase is required to decrypt AppData_Bundle.zip.enc.");

        using var src = new FileStream(inputPath, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.SequentialScan);
        byte[] magic = new byte[8];
        if (ReadExactOrEof(src, magic, 8) < 8)
            throw new CryptographicException("Encrypted bundle is corrupted or truncated.");

        if (magic.AsSpan().SequenceEqual(MagicHeaderV2))
            DecryptStreamV2(src, outputPath, passphrase, ct);
        else if (magic.AsSpan().SequenceEqual(MagicHeaderV1))
        {
            src.Position = 0;
            DecryptLegacyV1(src, outputPath, passphrase);
        }
        else
            throw new CryptographicException("Encrypted bundle has an invalid format header.");
    }

    private static void DecryptStreamV2(FileStream src, string outputPath, string passphrase, CancellationToken ct)
    {
        byte[] salt = new byte[SaltSize];
        byte[] noncePrefix = new byte[NoncePrefixSize];
        byte[] chunkSizeBytes = new byte[4];

        if (ReadExactOrEof(src, salt, SaltSize) != SaltSize ||
            ReadExactOrEof(src, noncePrefix, NoncePrefixSize) != NoncePrefixSize ||
            ReadExactOrEof(src, chunkSizeBytes, 4) != 4)
            throw new CryptographicException("Encrypted bundle header is truncated.");

        int maxChunkSize = BinaryPrimitives.ReadInt32LittleEndian(chunkSizeBytes);
        if (maxChunkSize < 1024 || maxChunkSize > 16 * 1024 * 1024)
            throw new CryptographicException("Encrypted bundle has an invalid chunk size.");

        byte[] key = DeriveKey(passphrase, salt);
        string tempOut = outputPath + ".pmtmp";

        try
        {
            using var aes = new AesGcm(key, TagSize);
            using (var dst = new FileStream(tempOut, FileMode.Create, FileAccess.Write, FileShare.None, 81920, FileOptions.SequentialScan))
            {
                byte[] cipherBuf = new byte[maxChunkSize];
                byte[] plainBuf = new byte[maxChunkSize];
                byte[] tag = new byte[TagSize];
                byte[] nonce = new byte[NonceSize];
                Buffer.BlockCopy(noncePrefix, 0, nonce, 0, NoncePrefixSize);
                byte[] aad = new byte[MagicHeaderV2.Length + 4 + 1];
                Buffer.BlockCopy(MagicHeaderV2, 0, aad, 0, MagicHeaderV2.Length);
                byte[] chunkHdr = new byte[5];

                uint chunkIndex = 0;
                bool sawLast = false;

                try
                {
                    while (true)
                    {
                        ct.ThrowIfCancellationRequested();
                        int hdrRead = ReadExactOrEof(src, chunkHdr, 5);
                        if (hdrRead == 0) break;
                        if (hdrRead != 5)
                            throw new CryptographicException("Encrypted bundle is truncated mid-chunk.");

                        int plainLen = BinaryPrimitives.ReadInt32LittleEndian(chunkHdr.AsSpan(0, 4));
                        byte isLastByte = chunkHdr[4];
                        if (plainLen < 0 || plainLen > maxChunkSize || (isLastByte != 0 && isLastByte != 1))
                            throw new CryptographicException("Encrypted bundle chunk header is corrupted.");

                        if (ReadExactOrEof(src, tag, TagSize) != TagSize)
                            throw new CryptographicException("Encrypted bundle authentication tag is truncated.");
                        if (plainLen > 0 && ReadExactOrEof(src, cipherBuf, plainLen) != plainLen)
                            throw new CryptographicException("Encrypted bundle chunk payload is truncated.");

                        BinaryPrimitives.WriteUInt32LittleEndian(nonce.AsSpan(NoncePrefixSize, 4), chunkIndex);
                        BinaryPrimitives.WriteUInt32LittleEndian(aad.AsSpan(MagicHeaderV2.Length, 4), chunkIndex);
                        aad[MagicHeaderV2.Length + 4] = isLastByte;

                        aes.Decrypt(nonce, cipherBuf.AsSpan(0, plainLen), tag, plainBuf.AsSpan(0, plainLen), aad);

                        if (plainLen > 0)
                            dst.Write(plainBuf, 0, plainLen);

                        if (isLastByte == 1)
                        {
                            sawLast = true;
                            break;
                        }
                        chunkIndex++;
                    }

                    if (!sawLast || src.Position != src.Length)
                        throw new CryptographicException("Encrypted bundle was truncated or has unexpected trailing bytes.");
                }
                finally
                {
                    CryptographicOperations.ZeroMemory(plainBuf);
                }

                dst.Flush(flushToDisk: true);
            }

            File.Move(tempOut, outputPath, overwrite: true);
        }
        catch (AuthenticationTagMismatchException)
        {
            try { if (File.Exists(tempOut)) File.Delete(tempOut); } catch { }
            throw new CryptographicException("Wrong passphrase or corrupted/tampered encrypted bundle.");
        }
        catch
        {
            try { if (File.Exists(tempOut)) File.Delete(tempOut); } catch { }
            throw;
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    private static void DecryptLegacyV1(FileStream src, string outputPath, string passphrase)
    {
        if (src.Length > int.MaxValue - 64)
            throw new CryptographicException("Legacy encrypted bundle exceeds 2 GB limit.");

        byte[] all = new byte[src.Length];
        if (ReadExactOrEof(src, all, all.Length) != all.Length)
            throw new CryptographicException("Encrypted bundle is truncated.");

        int headerLen = MagicHeaderV1.Length + SaltSize + NonceSize + TagSize;
        if (all.Length < headerLen)
            throw new CryptographicException("Encrypted bundle is corrupted or truncated.");

        int offset = MagicHeaderV1.Length;
        byte[] salt = all[offset..(offset + SaltSize)]; offset += SaltSize;
        byte[] nonce = all[offset..(offset + NonceSize)]; offset += NonceSize;
        byte[] tag = all[offset..(offset + TagSize)]; offset += TagSize;
        byte[] ciphertext = all[offset..];

        byte[] key = DeriveKey(passphrase, salt);
        byte[] plaintext = new byte[ciphertext.Length];
        string tempOut = outputPath + ".pmtmp";

        try
        {
            using var aes = new AesGcm(key, TagSize);
            aes.Decrypt(nonce, ciphertext, tag, plaintext, MagicHeaderV1);

            using (var dst = new FileStream(tempOut, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                dst.Write(plaintext);
                dst.Flush(flushToDisk: true);
            }
            File.Move(tempOut, outputPath, overwrite: true);
        }
        catch (AuthenticationTagMismatchException)
        {
            try { if (File.Exists(tempOut)) File.Delete(tempOut); } catch { }
            throw new CryptographicException("Wrong passphrase or corrupted encrypted bundle.");
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            CryptographicOperations.ZeroMemory(plaintext);
        }
    }

    private static int ReadExactOrEof(Stream stream, byte[] buffer, int count)
    {
        int total = 0;
        while (total < count)
        {
            int n = stream.Read(buffer, total, count - total);
            if (n == 0) break;
            total += n;
        }
        return total;
    }

    private static byte[] DeriveKey(string passphrase, byte[] salt)
    {
        return Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes(passphrase),
            salt,
            Iterations,
            HashAlgorithmName.SHA256,
            KeySize);
    }
}
