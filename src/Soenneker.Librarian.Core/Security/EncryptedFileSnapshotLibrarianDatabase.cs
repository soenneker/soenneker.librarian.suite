using System;
using System.Buffers;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Extensions.Logging;

namespace Soenneker.Librarian.Core.Security;

/// <summary>A single-owner snapshot database with authenticated encryption and atomic file replacement.</summary>
/// <remarks>Use a stable, unambiguous scope identifying the application, user and tenant. One owner may use each file.
/// Scopes must contain well-formed UTF-16. Ordinary writes require Save; batches persist immediately.
/// Missing keys or corrupt ciphertext throw and never reset storage.</remarks>
public abstract class EncryptedFileSnapshotLibrarianDatabase : SnapshotLibrarianDatabase
{
    private static readonly byte[] Magic = "LIBSEC01"u8.ToArray();
    private const int NonceSize = 12;
    private const int TagSize = 16;
    private readonly string _path;
    private readonly string _scope;
    private readonly byte[] _associatedData;
    private readonly ILibrarianEncryptionKeyStore _keys;

    protected EncryptedFileSnapshotLibrarianDatabase(string filePath, string scope, ILibrarianEncryptionKeyStore keys, ILogger logger) : base(logger)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(scope);
        ArgumentNullException.ThrowIfNull(keys);
        _associatedData = new UTF8Encoding(false, true).GetBytes("Librarian.Secure.v1:" + scope);
        _path = Path.GetFullPath(filePath);
        _scope = scope;
        _keys = keys;
    }

    protected override async ValueTask<string?> ReadSnapshot(CancellationToken cancellationToken)
    {
        byte[] encrypted;
        try { encrypted = await File.ReadAllBytesAsync(_path, cancellationToken).ConfigureAwait(false); }
        catch (FileNotFoundException) { return null; }
        catch (DirectoryNotFoundException) { return null; }
        int headerSize = Magic.Length + NonceSize + TagSize;
        if (encrypted.Length <= headerSize || !encrypted.AsSpan(0, Magic.Length).SequenceEqual(Magic))
            throw new CryptographicException("Invalid encrypted Librarian snapshot.");
        byte[] key = await _keys.GetKey(_scope, false, cancellationToken).ConfigureAwait(false);
        int length = encrypted.Length - headerSize;
        byte[]? plaintext = null;
        try
        {
            ValidateKey(key);
            plaintext = Rent(length);
            using var aes = new AesGcm(key, TagSize);
            aes.Decrypt(encrypted.AsSpan(Magic.Length, NonceSize), encrypted.AsSpan(headerSize),
                encrypted.AsSpan(Magic.Length + NonceSize, TagSize), plaintext.AsSpan(0, length), _associatedData);
            return Encoding.UTF8.GetString(plaintext, 0, length);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
            if (plaintext is not null) Release(plaintext, length);
        }
    }

    protected override async ValueTask WriteSnapshot(string json, CancellationToken cancellationToken)
    {
        int length = Encoding.UTF8.GetByteCount(json);
        int headerSize = Magic.Length + NonceSize + TagSize;
        int size = checked(headerSize + length);
        string temporary = _path + "." + Guid.NewGuid() + ".tmp";
        byte[] key = await _keys.GetKey(_scope, !File.Exists(_path), cancellationToken).ConfigureAwait(false);
        byte[]? encrypted = null;
        try
        {
            byte[]? plaintext = null;
            try
            {
                ValidateKey(key);
                plaintext = Rent(length);
                Encoding.UTF8.GetBytes(json, plaintext);
                encrypted = Rent(size);
                Magic.CopyTo(encrypted, 0);
                RandomNumberGenerator.Fill(encrypted.AsSpan(Magic.Length, NonceSize));
                using var aes = new AesGcm(key, TagSize);
                aes.Encrypt(encrypted.AsSpan(Magic.Length, NonceSize), plaintext.AsSpan(0, length),
                    encrypted.AsSpan(headerSize, length), encrypted.AsSpan(Magic.Length + NonceSize, TagSize), _associatedData);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(key);
                if (plaintext is not null) Release(plaintext, length);
            }

            Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.Asynchronous))
            {
                await stream.WriteAsync(encrypted.AsMemory(0, size), cancellationToken).ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }
            cancellationToken.ThrowIfCancellationRequested();
            File.Move(temporary, _path, overwrite: true);
        }
        finally
        {
            if (encrypted is not null) Release(encrypted, size);
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }

    private const int PoolLimit = 16 * 1024 * 1024;

    private static byte[] Rent(int length) => length <= PoolLimit
        ? ArrayPool<byte>.Shared.Rent(length) : GC.AllocateUninitializedArray<byte>(length);

    private static void Release(byte[] buffer, int length)
    {
        CryptographicOperations.ZeroMemory(buffer.AsSpan(0, length));
        if (length <= PoolLimit) ArrayPool<byte>.Shared.Return(buffer);
    }

    private static void ValidateKey(byte[] key)
    {
        if (key.Length != 32) throw new CryptographicException("Librarian requires a 256-bit encryption key.");
    }
}
