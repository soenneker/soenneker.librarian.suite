using System;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Maui.Storage;
using Soenneker.Librarian.Core.Security;
using Soenneker.Asyncs.Semaphores;

namespace Soenneker.Librarian.Maui.Secure;

public sealed class MauiSecureEncryptionKeyStore(ISecureStorage storage) : ILibrarianEncryptionKeyStore
{
    private static readonly AsyncSemaphore Gate = new(1, 1);

    public async ValueTask<byte[]> GetKey(string scope, bool allowCreate, CancellationToken cancellationToken = default)
    {
        string name = GetKeyName(scope);
        var lease = await Gate.Acquire(cancellationToken).ConfigureAwait(false);
        try
        {
            string? stored = await storage.GetAsync(name).ConfigureAwait(false);
            cancellationToken.ThrowIfCancellationRequested();
            if (stored is not null)
            {
                byte[] existing = Convert.FromBase64String(stored);
                if (existing.Length == 32) return existing;
                CryptographicOperations.ZeroMemory(existing);
                throw new CryptographicException("The protected Librarian key is invalid.");
            }
            if (!allowCreate) throw new CryptographicException("The protected Librarian key is missing.");
            byte[] key = RandomNumberGenerator.GetBytes(32);
            try
            {
                await storage.SetAsync(name, Convert.ToBase64String(key)).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                return key;
            }
            catch { CryptographicOperations.ZeroMemory(key); throw; }
        }
        finally { lease.Dispose(); }
    }

    public async ValueTask DeleteKey(string scope, CancellationToken cancellationToken = default)
    {
        string name = GetKeyName(scope);
        var lease = await Gate.Acquire(cancellationToken).ConfigureAwait(false);
        try { storage.Remove(name); }
        finally { lease.Dispose(); }
    }

    private static string GetKeyName(string scope) => "Librarian.Secure.v1." + MauiSecureScope.GetHash(scope);
}
