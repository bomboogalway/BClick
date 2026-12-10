using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;

namespace BClick.Core.Security;

/// <summary>
/// Provides authenticated mutual handshake (PBKDF2 + HMAC-SHA256) and
/// AES-256-GCM authenticated encryption for both TCP frames and UDP datagrams.
/// </summary>
public sealed class CryptoSession : IDisposable
{
    public const int NonceSize = 12;
    public const int TagSize = 16;
    private const int KeySize = 32;
    private const int HandshakeNonceSize = 32;
    private const int Pbkdf2Iterations = 100_000;

    private static readonly byte[] PskSalt = Encoding.UTF8.GetBytes("BClick-LAN-PSK-v1");
    private static readonly byte[] ClientProofLabel = Encoding.UTF8.GetBytes("BClick-Client-Proof");
    private static readonly byte[] HostProofLabel = Encoding.UTF8.GetBytes("BClick-Host-Proof");

    private readonly AesGcm _tcpTxAes;
    private readonly AesGcm _tcpRxAes;
    private readonly AesGcm _udpTxAes;
    private readonly AesGcm _udpRxAes;
    private readonly byte _txDirectionByte;
    private readonly byte _rxDirectionByte;
    private long _tcpTxCounter;
    private long _udpTxCounter;
    private bool _disposed;

    private CryptoSession(byte[] tcpTxKey, byte[] tcpRxKey, byte[] udpKey, bool isHost)
    {
        _tcpTxAes = new AesGcm(tcpTxKey, TagSize);
        _tcpRxAes = new AesGcm(tcpRxKey, TagSize);
        _udpTxAes = new AesGcm(udpKey, TagSize);
        _udpRxAes = new AesGcm(udpKey, TagSize);
        _txDirectionByte = isHost ? (byte)0x01 : (byte)0x02;
        _rxDirectionByte = isHost ? (byte)0x02 : (byte)0x01;
    }

    public static byte[] DeriveMasterKey(string pairingCode)
    {
        if (string.IsNullOrWhiteSpace(pairingCode))
            throw new ArgumentException("Pairing code cannot be empty.", nameof(pairingCode));

        return Rfc2898DeriveBytes.Pbkdf2(
            Encoding.UTF8.GetBytes(pairingCode.Trim()),
            PskSalt,
            Pbkdf2Iterations,
            HashAlgorithmName.SHA256,
            KeySize);
    }

    /// <summary>
    /// Host-side mutual challenge-response handshake over a newly accepted TCP stream.
    /// </summary>
    public static async Task<CryptoSession> PerformHostHandshakeAsync(
        Stream stream,
        string pairingCode,
        CancellationToken ct)
    {
        byte[] masterKey = DeriveMasterKey(pairingCode);
        byte[] hostNonce = RandomNumberGenerator.GetBytes(HandshakeNonceSize);

        // 1. Send magic + protocol version + hostNonce
        byte[] hello = new byte[4 + 1 + HandshakeNonceSize];
        Encoding.ASCII.GetBytes("BCLK", hello.AsSpan(0, 4));
        hello[4] = 1;
        Buffer.BlockCopy(hostNonce, 0, hello, 5, HandshakeNonceSize);
        await stream.WriteAsync(hello, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);

        // 2. Read clientNonce (32) + clientProof (32)
        byte[] clientReply = new byte[HandshakeNonceSize + 32];
        await ReadExactAsync(stream, clientReply, ct).ConfigureAwait(false);

        byte[] clientNonce = clientReply[..HandshakeNonceSize];
        byte[] clientProof = clientReply[HandshakeNonceSize..];
        byte[] expectedClientProof = ComputeProof(masterKey, ClientProofLabel, hostNonce, clientNonce);

        if (!CryptographicOperations.FixedTimeEquals(clientProof, expectedClientProof))
        {
            // Send rejection byte
            await stream.WriteAsync(new byte[] { 0x00 }, ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);
            throw new UnauthorizedAccessException("Client failed pairing code authentication.");
        }

        // 3. Send acceptance byte (0x01) + hostProof (32)
        byte[] hostProof = ComputeProof(masterKey, HostProofLabel, hostNonce, clientNonce);
        byte[] acceptMsg = new byte[1 + 32];
        acceptMsg[0] = 0x01;
        Buffer.BlockCopy(hostProof, 0, acceptMsg, 1, 32);
        await stream.WriteAsync(acceptMsg, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);

        return CreateSessionFromNonces(masterKey, hostNonce, clientNonce, isHost: true);
    }

    /// <summary>
    /// Client-side mutual challenge-response handshake over a newly connected TCP stream.
    /// </summary>
    public static async Task<CryptoSession> PerformClientHandshakeAsync(
        Stream stream,
        string pairingCode,
        CancellationToken ct)
    {
        byte[] masterKey = DeriveMasterKey(pairingCode);

        // 1. Read magic (4) + version (1) + hostNonce (32)
        byte[] hello = new byte[4 + 1 + HandshakeNonceSize];
        await ReadExactAsync(stream, hello, ct).ConfigureAwait(false);

        if (Encoding.ASCII.GetString(hello, 0, 4) != "BCLK")
            throw new InvalidDataException("Invalid BClick protocol header.");
        if (hello[4] != 1)
            throw new NotSupportedException($"Unsupported BClick protocol version {hello[4]}.");

        byte[] hostNonce = hello[5..];
        byte[] clientNonce = RandomNumberGenerator.GetBytes(HandshakeNonceSize);
        byte[] clientProof = ComputeProof(masterKey, ClientProofLabel, hostNonce, clientNonce);

        // 2. Send clientNonce + clientProof
        byte[] reply = new byte[HandshakeNonceSize + 32];
        Buffer.BlockCopy(clientNonce, 0, reply, 0, HandshakeNonceSize);
        Buffer.BlockCopy(clientProof, 0, reply, HandshakeNonceSize, 32);
        await stream.WriteAsync(reply, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);

        // 3. Read host status byte
        byte[] status = new byte[1];
        await ReadExactAsync(stream, status, ct).ConfigureAwait(false);
        if (status[0] != 0x01)
            throw new UnauthorizedAccessException("Host rejected pairing code.");

        // 4. Verify host proof (mutual authentication)
        byte[] hostProof = new byte[32];
        await ReadExactAsync(stream, hostProof, ct).ConfigureAwait(false);
        byte[] expectedHostProof = ComputeProof(masterKey, HostProofLabel, hostNonce, clientNonce);
        if (!CryptographicOperations.FixedTimeEquals(hostProof, expectedHostProof))
            throw new UnauthorizedAccessException("Host failed mutual authentication check.");

        return CreateSessionFromNonces(masterKey, hostNonce, clientNonce, isHost: false);
    }

    /// <summary>
    /// Helper for unit tests to create a paired (host, client) session directly from nonces.
    /// </summary>
    public static (CryptoSession Host, CryptoSession Client) CreatePairedForTesting(string pairingCode)
    {
        byte[] masterKey = DeriveMasterKey(pairingCode);
        byte[] hostNonce = RandomNumberGenerator.GetBytes(HandshakeNonceSize);
        byte[] clientNonce = RandomNumberGenerator.GetBytes(HandshakeNonceSize);
        return (
            CreateSessionFromNonces(masterKey, hostNonce, clientNonce, isHost: true),
            CreateSessionFromNonces(masterKey, hostNonce, clientNonce, isHost: false)
        );
    }

    private static CryptoSession CreateSessionFromNonces(byte[] masterKey, byte[] hostNonce, byte[] clientNonce, bool isHost)
    {
        byte[] salt = new byte[hostNonce.Length + clientNonce.Length];
        Buffer.BlockCopy(hostNonce, 0, salt, 0, hostNonce.Length);
        Buffer.BlockCopy(clientNonce, 0, salt, hostNonce.Length, clientNonce.Length);

        byte[] hostToClientKey = HKDF.DeriveKey(HashAlgorithmName.SHA256, masterKey, KeySize, salt, Encoding.UTF8.GetBytes("tcp-h2c"));
        byte[] clientToHostKey = HKDF.DeriveKey(HashAlgorithmName.SHA256, masterKey, KeySize, salt, Encoding.UTF8.GetBytes("tcp-c2h"));
        byte[] udpKey = HKDF.DeriveKey(HashAlgorithmName.SHA256, masterKey, KeySize, salt, Encoding.UTF8.GetBytes("udp-ptr"));

        return isHost
            ? new CryptoSession(hostToClientKey, clientToHostKey, udpKey, isHost: true)
            : new CryptoSession(clientToHostKey, hostToClientKey, udpKey, isHost: false);
    }

    private static byte[] ComputeProof(byte[] masterKey, byte[] label, byte[] hostNonce, byte[] clientNonce)
    {
        byte[] input = new byte[label.Length + hostNonce.Length + clientNonce.Length];
        Buffer.BlockCopy(label, 0, input, 0, label.Length);
        Buffer.BlockCopy(hostNonce, 0, input, label.Length, hostNonce.Length);
        Buffer.BlockCopy(clientNonce, 0, input, label.Length + hostNonce.Length, clientNonce.Length);
        return HMACSHA256.HashData(masterKey, input);
    }

    /// <summary>Encrypts a TCP payload into [12-byte nonce][ciphertext][16-byte tag].</summary>
    public byte[] EncryptTcp(ReadOnlySpan<byte> plaintext)
    {
        long counter = Interlocked.Increment(ref _tcpTxCounter);
        var output = new byte[NonceSize + plaintext.Length + TagSize];
        Span<byte> nonce = output.AsSpan(0, NonceSize);
        nonce[0] = _txDirectionByte;
        nonce[1] = 0x54; // 'T' for TCP
        nonce[2] = 0;
        nonce[3] = 0;
        BinaryPrimitives.WriteInt64LittleEndian(nonce[4..], counter);

        Span<byte> ciphertext = output.AsSpan(NonceSize, plaintext.Length);
        Span<byte> tag = output.AsSpan(NonceSize + plaintext.Length, TagSize);
        _tcpTxAes.Encrypt(nonce, plaintext, ciphertext, tag);
        return output;
    }

    /// <summary>Decrypts a TCP packet formatted as [12-byte nonce][ciphertext][16-byte tag].</summary>
    public byte[] DecryptTcp(ReadOnlySpan<byte> encrypted)
    {
        if (encrypted.Length < NonceSize + TagSize)
            throw new CryptographicException("Encrypted TCP packet too short.");

        ReadOnlySpan<byte> nonce = encrypted[..NonceSize];
        if (nonce[0] != _rxDirectionByte || nonce[1] != 0x54)
            throw new CryptographicException("Unexpected TCP nonce header.");

        int cipherLen = encrypted.Length - NonceSize - TagSize;
        ReadOnlySpan<byte> ciphertext = encrypted.Slice(NonceSize, cipherLen);
        ReadOnlySpan<byte> tag = encrypted.Slice(NonceSize + cipherLen, TagSize);

        var plaintext = new byte[cipherLen];
        _tcpRxAes.Decrypt(nonce, ciphertext, tag, plaintext);
        return plaintext;
    }

    /// <summary>Encrypts a UDP datagram into [12-byte nonce][ciphertext][16-byte tag].</summary>
    public byte[] EncryptUdp(ReadOnlySpan<byte> plaintext)
    {
        long counter = Interlocked.Increment(ref _udpTxCounter);
        var output = new byte[NonceSize + plaintext.Length + TagSize];
        Span<byte> nonce = output.AsSpan(0, NonceSize);
        nonce[0] = _txDirectionByte;
        nonce[1] = 0x55; // 'U' for UDP
        nonce[2] = 0;
        nonce[3] = 0;
        BinaryPrimitives.WriteInt64LittleEndian(nonce[4..], counter);

        Span<byte> ciphertext = output.AsSpan(NonceSize, plaintext.Length);
        Span<byte> tag = output.AsSpan(NonceSize + plaintext.Length, TagSize);
        _udpTxAes.Encrypt(nonce, plaintext, ciphertext, tag);
        return output;
    }

    /// <summary>Decrypts a UDP datagram formatted as [12-byte nonce][ciphertext][16-byte tag].</summary>
    public byte[] DecryptUdp(ReadOnlySpan<byte> encrypted)
    {
        if (encrypted.Length < NonceSize + TagSize)
            throw new CryptographicException("Encrypted UDP datagram too short.");

        ReadOnlySpan<byte> nonce = encrypted[..NonceSize];
        if (nonce[0] != _rxDirectionByte || nonce[1] != 0x55)
            throw new CryptographicException("Unexpected UDP nonce header.");

        int cipherLen = encrypted.Length - NonceSize - TagSize;
        ReadOnlySpan<byte> ciphertext = encrypted.Slice(NonceSize, cipherLen);
        ReadOnlySpan<byte> tag = encrypted.Slice(NonceSize + cipherLen, TagSize);

        var plaintext = new byte[cipherLen];
        _udpRxAes.Decrypt(nonce, ciphertext, tag, plaintext);
        return plaintext;
    }

    private static async Task ReadExactAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        int offset = 0;
        while (offset < buffer.Length)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(offset, buffer.Length - offset), ct).ConfigureAwait(false);
            if (read == 0)
                throw new EndOfStreamException("Connection closed during handshake.");
            offset += read;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _tcpTxAes.Dispose();
        _tcpRxAes.Dispose();
        _udpTxAes.Dispose();
        _udpRxAes.Dispose();
    }
}
