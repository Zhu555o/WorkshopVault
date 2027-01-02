using System.Security.Cryptography;
using Android.Security.Keystore;
using Java.Security;
using Javax.Crypto;
using Javax.Crypto.Spec;
using WorkshopVault.Mobile.Core.Auth;

namespace WorkshopVault.Mobile.Platforms.Android;

/// <summary>
/// Hardware-backed AndroidKeyStore AES-256-GCM cipher implementing <see cref="IAndroidKeystoreCipher"/>.
/// Produces versioned blobs <c>[0x01 | 12-byte IV | ciphertext+16-byte GCM tag]</c> without Tink/EncryptedSharedPreferences.
/// </summary>
public sealed class AndroidKeystoreCipher : IAndroidKeystoreCipher
{
    private const string AndroidKeyStoreProvider = "AndroidKeyStore";
    private const string AesGcmTransformation = "AES/GCM/NoPadding";
    private const byte BlobVersion = 0x01;
    private const int GcmIvLength = 12;
    private const int GcmTagBits = 128;
    private const int GcmTagBytes = GcmTagBits / 8;
    private const int AesKeyBits = 256;

    public bool IsAvailable(out string? reason)
    {
        try
        {
            using var keyStore = KeyStore.GetInstance(AndroidKeyStoreProvider);
            if (keyStore == null)
            {
                reason = "AndroidKeyStore 不可用。";
                return false;
            }

            keyStore.Load(null);

            using var cipher = Javax.Crypto.Cipher.GetInstance(AesGcmTransformation);
            if (cipher == null)
            {
                reason = "设备不支持 AES/GCM/NoPadding 加密算法。";
                return false;
            }

            reason = null;
            return true;
        }
        catch (Exception)
        {
            reason = "无法初始化 AndroidKeyStore 硬件安全密钥库。";
            return false;
        }
    }

    public byte[] Encrypt(string keyAlias, ReadOnlySpan<byte> plaintext, ReadOnlySpan<byte> associatedData)
    {
        if (string.IsNullOrWhiteSpace(keyAlias))
            throw new ArgumentException("Key alias must not be empty.", nameof(keyAlias));

        byte[]? plaintextCopy = null;
        byte[]? aadCopy = null;
        try
        {
            using var keyStore = LoadKeyStore();
            using var secretKey = GetOrCreateSecretKey(keyStore, keyAlias);
            using var cipher = Javax.Crypto.Cipher.GetInstance(AesGcmTransformation)
                ?? throw new CryptographicException("AES/GCM/NoPadding cipher is unavailable.");

            cipher.Init(Javax.Crypto.CipherMode.EncryptMode, secretKey);

            if (!associatedData.IsEmpty)
            {
                aadCopy = associatedData.ToArray();
                cipher.UpdateAAD(aadCopy);
            }

            plaintextCopy = plaintext.ToArray();
            var ciphertextAndTag = cipher.DoFinal(plaintextCopy)
                ?? throw new CryptographicException("Android Keystore encryption produced no output.");

            var iv = cipher.GetIV();
            if (iv == null || iv.Length != GcmIvLength)
                throw new CryptographicException("Android Keystore returned an unexpected GCM IV length.");

            if (ciphertextAndTag.Length < GcmTagBytes)
                throw new CryptographicException("Android Keystore returned a truncated GCM ciphertext.");

            var blob = new byte[1 + GcmIvLength + ciphertextAndTag.Length];
            blob[0] = BlobVersion;
            Buffer.BlockCopy(iv, 0, blob, 1, GcmIvLength);
            Buffer.BlockCopy(ciphertextAndTag, 0, blob, 1 + GcmIvLength, ciphertextAndTag.Length);
            return blob;
        }
        catch (CryptographicException)
        {
            throw;
        }
        catch (Exception)
        {
            throw new CryptographicException("Android Keystore encryption failed.");
        }
        finally
        {
            if (plaintextCopy != null)
                CryptographicOperations.ZeroMemory(plaintextCopy);
            if (aadCopy != null)
                CryptographicOperations.ZeroMemory(aadCopy);
        }
    }

    public byte[] Decrypt(string keyAlias, ReadOnlySpan<byte> blob, ReadOnlySpan<byte> associatedData)
    {
        if (string.IsNullOrWhiteSpace(keyAlias))
            throw new ArgumentException("Key alias must not be empty.", nameof(keyAlias));

        if (blob.Length < 1 + GcmIvLength + GcmTagBytes || blob[0] != BlobVersion)
            throw new CryptographicException("Invalid Android Keystore ciphertext header.");

        byte[]? iv = null;
        byte[]? ciphertextAndTag = null;
        byte[]? aadCopy = null;
        try
        {
            using var keyStore = LoadKeyStore();
            if (!keyStore.ContainsAlias(keyAlias))
                throw new CryptographicException("Android Keystore key alias does not exist.");

            var rawKey = keyStore.GetKey(keyAlias, null);
            if (rawKey is not ISecretKey secretKey)
            {
                rawKey?.Dispose();
                throw new CryptographicException("Android Keystore entry is not an AES secret key.");
            }

            using (secretKey)
            {
                iv = blob.Slice(1, GcmIvLength).ToArray();
                ciphertextAndTag = blob.Slice(1 + GcmIvLength).ToArray();

                using var gcmSpec = new GCMParameterSpec(GcmTagBits, iv);
                using var cipher = Javax.Crypto.Cipher.GetInstance(AesGcmTransformation)
                    ?? throw new CryptographicException("AES/GCM/NoPadding cipher is unavailable.");

                cipher.Init(Javax.Crypto.CipherMode.DecryptMode, secretKey, gcmSpec);

                if (!associatedData.IsEmpty)
                {
                    aadCopy = associatedData.ToArray();
                    cipher.UpdateAAD(aadCopy);
                }

                var plaintext = cipher.DoFinal(ciphertextAndTag);
                if (plaintext == null)
                    throw new CryptographicException("Android Keystore decryption produced no output.");

                return plaintext;
            }
        }
        catch (CryptographicException)
        {
            throw;
        }
        catch (Exception)
        {
            throw new CryptographicException("Android Keystore decryption or authentication failed.");
        }
        finally
        {
            if (iv != null)
                CryptographicOperations.ZeroMemory(iv);
            if (ciphertextAndTag != null)
                CryptographicOperations.ZeroMemory(ciphertextAndTag);
            if (aadCopy != null)
                CryptographicOperations.ZeroMemory(aadCopy);
        }
    }

    public bool DeleteKey(string keyAlias)
    {
        if (string.IsNullOrWhiteSpace(keyAlias))
            return false;

        try
        {
            using var keyStore = LoadKeyStore();
            if (!keyStore.ContainsAlias(keyAlias))
                return false;

            keyStore.DeleteEntry(keyAlias);
            return true;
        }
        catch (Exception)
        {
            throw new CryptographicException("Failed to delete Android Keystore key.");
        }
    }

    private static KeyStore LoadKeyStore()
    {
        var keyStore = KeyStore.GetInstance(AndroidKeyStoreProvider)
            ?? throw new CryptographicException("AndroidKeyStore provider is unavailable.");
        keyStore.Load(null);
        return keyStore;
    }

    private static ISecretKey GetOrCreateSecretKey(KeyStore keyStore, string keyAlias)
    {
        if (keyStore.ContainsAlias(keyAlias))
        {
            if (keyStore.GetKey(keyAlias, null) is ISecretKey existing)
                return existing;

            throw new CryptographicException("Existing Android Keystore entry is invalid.");
        }

        using var keyGenerator = Javax.Crypto.KeyGenerator.GetInstance(
            KeyProperties.KeyAlgorithmAes,
            AndroidKeyStoreProvider)
            ?? throw new CryptographicException("AndroidKeyStore KeyGenerator is unavailable.");

        using var specBuilder = new KeyGenParameterSpec.Builder(
            keyAlias,
            KeyStorePurpose.Encrypt | KeyStorePurpose.Decrypt);
        specBuilder.SetBlockModes(KeyProperties.BlockModeGcm);
        specBuilder.SetEncryptionPaddings(KeyProperties.EncryptionPaddingNone);
        specBuilder.SetKeySize(AesKeyBits);
        specBuilder.SetRandomizedEncryptionRequired(true);

        using var spec = specBuilder.Build();
        keyGenerator.Init(spec);

        return keyGenerator.GenerateKey()
            ?? throw new CryptographicException("AndroidKeyStore failed to generate AES-256 key.");
    }
}
