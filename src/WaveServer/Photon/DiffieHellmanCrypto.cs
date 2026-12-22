using System.Globalization;
using System.Numerics;
using System.Security.Cryptography;

namespace WaveServer.Photon;

/// <summary>
/// Clean-room implementation of RFC 2409 Group 1 (768-bit MODP) Diffie-Hellman key exchange
/// with generator 22 and AES-256-CBC (zero IV, PKCS7 padding) payload encryption.
/// </summary>
public sealed class DiffieHellmanCrypto : IDisposable
{
    // RFC 2409 Section 6.1 (First Oakley Group, 768-bit MODP prime)
    private const string Rfc2409Group1PrimeHex =
        "00" +
        "FFFFFFFFFFFFFFFFC90FDAA22168C234C4C6628B80DC1CD1" +
        "29024E088A67CC74020BBEA63B139B22514A08798E3404DD" +
        "EF9519B3CD3A431B302B0A6DF25F14374FE1356D6D51C245" +
        "E485B576625E7EC6F44C42E9A63A3620FFFFFFFFFFFFFFFF";

    private static readonly BigInteger Prime = BigInteger.Parse(Rfc2409Group1PrimeHex, NumberStyles.HexNumber);
    private static readonly BigInteger Generator = new(22);

    private readonly BigInteger _privateKey;
    private readonly BigInteger _publicKey;
    private Aes? _aes;

    public bool IsInitialized => _aes is not null;

    public byte[] PublicKeyBytes => _publicKey.ToByteArray(isUnsigned: true, isBigEndian: true);

    public DiffieHellmanCrypto()
    {
        Span<byte> secretBytes = stackalloc byte[20]; // 160-bit exponent
        do
        {
            RandomNumberGenerator.Fill(secretBytes);
            _privateKey = new BigInteger(secretBytes, isUnsigned: true, isBigEndian: true);
        } while (_privateKey <= 1 || _privateKey >= Prime - 1);

        _publicKey = BigInteger.ModPow(Generator, _privateKey, Prime);
    }

    public void DeriveSharedKey(byte[] clientPublicKeyBigEndian)
    {
        var clientPub = new BigInteger(clientPublicKeyBigEndian, isUnsigned: true, isBigEndian: true);
        var sharedSecret = BigInteger.ModPow(clientPub, _privateKey, Prime);
        var sharedBytes = sharedSecret.ToByteArray(isUnsigned: true, isBigEndian: true);
        var aesKey = SHA256.HashData(sharedBytes);

        _aes?.Dispose();
        _aes = Aes.Create();
        _aes.KeySize = 256;
        _aes.Mode = CipherMode.CBC;
        _aes.Padding = PaddingMode.PKCS7;
        _aes.Key = aesKey;
        _aes.IV = new byte[16];
    }

    public byte[] Encrypt(byte[] plaintext, int offset, int count)
    {
        if (_aes is null) throw new InvalidOperationException("Encryption not initialized.");
        using var enc = _aes.CreateEncryptor();
        return enc.TransformFinalBlock(plaintext, offset, count);
    }

    public byte[] Decrypt(byte[] ciphertext, int offset, int count)
    {
        if (_aes is null) throw new InvalidOperationException("Encryption not initialized.");
        using var dec = _aes.CreateDecryptor();
        return dec.TransformFinalBlock(ciphertext, offset, count);
    }

    public void Dispose()
    {
        _aes?.Dispose();
        _aes = null;
    }
}
