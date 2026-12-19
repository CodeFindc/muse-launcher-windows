using System.Numerics;
using System.Security.Cryptography;
using System.Text;

namespace MuseLauncher.Core;

/// <summary>
/// 纯 C# 实现 Noise_XX_25519_AESGCM_SHA256（零额外三方依赖，与 Android NoiseXX.java 协议字节级对齐）：
/// - X25519：严格遵循 RFC 7748 Montgomery ladder（p = 2^255 - 19，含小阶点全零输出校验）；
/// - CipherState：复用 AesGcm 实例且仅在加解密成功后递增 nonce，异常绝不造成发送/接收端错位；
/// - 完整支持 Initiator 与 Responder 双向握手，便于纯 JVM/.NET 单元测试全链路验证。
/// </summary>
public sealed class NoiseXX
{
    public const int KeyBytes = 32;
    public const int TagBytes = 16;

    private static readonly byte[] ProtocolName = Encoding.ASCII.GetBytes("Noise_XX_25519_AESGCM_SHA256");

    public sealed class KeyPair
    {
        public byte[] PrivateKey { get; }
        public byte[] PublicKey { get; }

        public KeyPair(byte[] privateKey, byte[] publicKey)
        {
            PrivateKey = privateKey;
            PublicKey = publicKey;
        }
    }

    public sealed class CipherState : IDisposable
    {
        private byte[]? key;
        private AesGcm? aesGcm;
        internal long Nonce;

        public bool HasKey => key != null;

        public void InitializeKey(byte[]? newKey)
        {
            aesGcm?.Dispose();
            aesGcm = null;
            if (newKey == null)
            {
                key = null;
            }
            else
            {
                if (newKey.Length != KeyBytes)
                    throw new ArgumentException("AES-256 key must be 32 bytes.", nameof(newKey));
                key = (byte[])newKey.Clone();
                aesGcm = new AesGcm(key, TagBytes);
            }
            Nonce = 0;
        }

        private static void FillNonce(long n, Span<byte> iv)
        {
            iv.Clear();
            var un = (ulong)n;
            iv[4] = (byte)(un >> 56);
            iv[5] = (byte)(un >> 48);
            iv[6] = (byte)(un >> 40);
            iv[7] = (byte)(un >> 32);
            iv[8] = (byte)(un >> 24);
            iv[9] = (byte)(un >> 16);
            iv[10] = (byte)(un >> 8);
            iv[11] = (byte)un;
        }

        public byte[] EncryptWithAd(byte[] ad, byte[] plaintext)
        {
            if (aesGcm == null) return (byte[])plaintext.Clone();
            Span<byte> iv = stackalloc byte[12];
            FillNonce(Nonce, iv);
            var output = new byte[plaintext.Length + TagBytes];
            aesGcm.Encrypt(iv, plaintext, output.AsSpan(0, plaintext.Length), output.AsSpan(plaintext.Length, TagBytes), ad);
            // 严格在加密成功后递增 nonce，异常绝不造成状态错位
            Nonce++;
            return output;
        }

        public byte[] DecryptWithAd(byte[] ad, byte[] ciphertext)
        {
            if (aesGcm == null) return (byte[])ciphertext.Clone();
            if (ciphertext.Length < TagBytes)
                throw new CryptographicException("Noise ciphertext shorter than GCM tag.");
            Span<byte> iv = stackalloc byte[12];
            FillNonce(Nonce, iv);
            var plainLen = ciphertext.Length - TagBytes;
            var plaintext = new byte[plainLen];
            aesGcm.Decrypt(
                iv,
                ciphertext.AsSpan(0, plainLen),
                ciphertext.AsSpan(plainLen, TagBytes),
                plaintext,
                ad);
            // 严格在认证解密成功后递增 nonce，篡改密文抛错绝不推进 nonce
            Nonce++;
            return plaintext;
        }

        public void Dispose()
        {
            aesGcm?.Dispose();
            aesGcm = null;
            if (key != null)
            {
                CryptographicOperations.ZeroMemory(key);
                key = null;
            }
        }
    }

    private readonly CipherState cipher = new();
    private byte[] ck;
    private byte[] h;

    private readonly KeyPair s;
    private KeyPair? e;
    private byte[]? re;
    private byte[]? rs;

    public byte[]? RemoteStaticPublic => rs == null ? null : (byte[])rs.Clone();

    public NoiseXX(KeyPair? staticKeyPair = null)
    {
        s = staticKeyPair ?? GenerateKeyPair();
        h = new byte[32];
        if (ProtocolName.Length <= 32)
        {
            Array.Copy(ProtocolName, 0, h, 0, ProtocolName.Length);
        }
        else
        {
            h = SHA256.HashData(ProtocolName);
        }
        ck = (byte[])h.Clone();
        // 空 prologue
        MixHash(Array.Empty<byte>());
    }

    public static byte[] RandomBytes(int n)
    {
        var b = new byte[n];
        RandomNumberGenerator.Fill(b);
        return b;
    }

    public static KeyPair GenerateKeyPair()
    {
        var priv = RandomBytes(KeyBytes);
        var pub = X25519.ScalarMultBase(priv);
        return new KeyPair(priv, pub);
    }

    private void MixHash(byte[] data)
    {
        var combined = new byte[h.Length + data.Length];
        Array.Copy(h, 0, combined, 0, h.Length);
        Array.Copy(data, 0, combined, h.Length, data.Length);
        h = SHA256.HashData(combined);
    }

    private void MixKey(byte[] ikm)
    {
        var (nextCk, tempK) = Hkdf2(ck, ikm);
        ck = nextCk;
        cipher.InitializeKey(tempK);
    }

    private byte[] EncryptAndHash(byte[] plaintext)
    {
        var ct = cipher.EncryptWithAd(h, plaintext);
        MixHash(ct);
        return ct;
    }

    private byte[] DecryptAndHash(byte[] ciphertext)
    {
        var pt = cipher.DecryptWithAd(h, ciphertext);
        MixHash(ciphertext);
        return pt;
    }

    // ------------------- Initiator ------------------- //

    /** Initiator message 1: -> e, payload（明文） */
    public byte[] WriteMessage1(byte[]? payload)
    {
        e = GenerateKeyPair();
        MixHash(e.PublicKey);
        var p = payload ?? Array.Empty<byte>();
        var enc = EncryptAndHash(p);
        var outBuf = new byte[KeyBytes + enc.Length];
        Array.Copy(e.PublicKey, 0, outBuf, 0, KeyBytes);
        Array.Copy(enc, 0, outBuf, KeyBytes, enc.Length);
        return outBuf;
    }

    /** Initiator message 2: <- e, ee, s, es, payload */
    public byte[] ReadMessage2(byte[] message)
    {
        if (e == null) throw new InvalidOperationException("WriteMessage1 must be called first.");
        if (message.Length < KeyBytes + KeyBytes + TagBytes + TagBytes)
            throw new CryptographicException($"Noise message 2 too short: {message.Length}");

        re = new byte[KeyBytes];
        Array.Copy(message, 0, re, 0, KeyBytes);
        MixHash(re);
        MixKey(X25519.ScalarMult(e.PrivateKey, re));

        var encS = new byte[KeyBytes + TagBytes];
        Array.Copy(message, KeyBytes, encS, 0, encS.Length);
        rs = DecryptAndHash(encS);
        MixKey(X25519.ScalarMult(e.PrivateKey, rs));

        var encPayload = new byte[message.Length - KeyBytes - encS.Length];
        Array.Copy(message, KeyBytes + encS.Length, encPayload, 0, encPayload.Length);
        return DecryptAndHash(encPayload);
    }

    /** Initiator message 3: -> s, se, payload（se 使用服务端临时公钥 re） */
    public byte[] WriteMessage3(byte[]? payload)
    {
        if (re == null) throw new InvalidOperationException("ReadMessage2 must be called first.");
        var encS = EncryptAndHash(s.PublicKey);
        MixKey(X25519.ScalarMult(s.PrivateKey, re));
        var encPayload = EncryptAndHash(payload ?? Array.Empty<byte>());
        var outBuf = new byte[encS.Length + encPayload.Length];
        Array.Copy(encS, 0, outBuf, 0, encS.Length);
        Array.Copy(encPayload, 0, outBuf, encS.Length, encPayload.Length);
        return outBuf;
    }

    // ------------------- Responder (便于端到端协议互测) ------------------- //

    /** Responder message 1: <- e, payload */
    public byte[] ReadMessage1(byte[] message)
    {
        if (message.Length < KeyBytes)
            throw new CryptographicException($"Noise message 1 too short: {message.Length}");
        re = new byte[KeyBytes];
        Array.Copy(message, 0, re, 0, KeyBytes);
        MixHash(re);
        var encPayload = new byte[message.Length - KeyBytes];
        Array.Copy(message, KeyBytes, encPayload, 0, encPayload.Length);
        return DecryptAndHash(encPayload);
    }

    /** Responder message 2: -> e, ee, s, es, payload */
    public byte[] WriteMessage2(byte[]? payload)
    {
        if (re == null) throw new InvalidOperationException("ReadMessage1 must be called first.");
        e = GenerateKeyPair();
        MixHash(e.PublicKey);
        MixKey(X25519.ScalarMult(e.PrivateKey, re));

        var encS = EncryptAndHash(s.PublicKey);
        MixKey(X25519.ScalarMult(s.PrivateKey, re));

        var encPayload = EncryptAndHash(payload ?? Array.Empty<byte>());
        var outBuf = new byte[KeyBytes + encS.Length + encPayload.Length];
        Array.Copy(e.PublicKey, 0, outBuf, 0, KeyBytes);
        Array.Copy(encS, 0, outBuf, KeyBytes, encS.Length);
        Array.Copy(encPayload, 0, outBuf, KeyBytes + encS.Length, encPayload.Length);
        return outBuf;
    }

    /** Responder message 3: <- s, se, payload */
    public byte[] ReadMessage3(byte[] message)
    {
        if (e == null) throw new InvalidOperationException("WriteMessage2 must be called first.");
        if (message.Length < KeyBytes + TagBytes + TagBytes)
            throw new CryptographicException($"Noise message 3 too short: {message.Length}");
        var encS = new byte[KeyBytes + TagBytes];
        Array.Copy(message, 0, encS, 0, encS.Length);
        rs = DecryptAndHash(encS);
        MixKey(X25519.ScalarMult(e.PrivateKey, rs));

        var encPayload = new byte[message.Length - encS.Length];
        Array.Copy(message, encS.Length, encPayload, 0, encPayload.Length);
        return DecryptAndHash(encPayload);
    }

    /** 握手完成后切分传输密钥：Initiator 返回 [send, recv]；Responder 反向使用 [recv, send]。 */
    public (CipherState First, CipherState Second) Split()
    {
        var (k1, k2) = Hkdf2(ck, Array.Empty<byte>());
        var c1 = new CipherState();
        var c2 = new CipherState();
        c1.InitializeKey(k1);
        c2.InitializeKey(k2);
        cipher.Dispose();
        CryptographicOperations.ZeroMemory(k1);
        CryptographicOperations.ZeroMemory(k2);
        return (c1, c2);
    }

    private static (byte[] Out1, byte[] Out2) Hkdf2(byte[] chainingKey, byte[] input)
    {
        var tempKey = HMACSHA256.HashData(chainingKey, input);
        var out1 = HMACSHA256.HashData(tempKey, new byte[] { 0x01 });
        var buf = new byte[out1.Length + 1];
        Array.Copy(out1, 0, buf, 0, out1.Length);
        buf[^1] = 0x02;
        var out2 = HMACSHA256.HashData(tempKey, buf);
        CryptographicOperations.ZeroMemory(tempKey);
        CryptographicOperations.ZeroMemory(buf);
        return (out1, out2);
    }

    /// <summary>纯 C# RFC 7748 X25519 标量乘法实现（GF(2^255 - 19) Montgomery ladder）。</summary>
    public static class X25519
    {
        private static readonly BigInteger P = (BigInteger.One << 255) - 19;
        private static readonly BigInteger A24 = 121665;
        private static readonly BigInteger PMinus2 = P - 2;
        private static readonly byte[] BasePoint = CreateBasePoint();

        private static byte[] CreateBasePoint()
        {
            var b = new byte[32];
            b[0] = 9;
            return b;
        }

        public static byte[] ScalarMultBase(byte[] scalar) => ScalarMult(scalar, BasePoint, checkZero: false);

        public static byte[] ScalarMult(byte[] scalar, byte[] uCoordinate) => ScalarMult(scalar, uCoordinate, checkZero: true);

        private static byte[] ScalarMult(byte[] scalar, byte[] uCoordinate, bool checkZero)
        {
            if (scalar == null || scalar.Length != 32)
                throw new ArgumentException("X25519 scalar must be 32 bytes.", nameof(scalar));
            if (uCoordinate == null || uCoordinate.Length != 32)
                throw new ArgumentException("X25519 u-coordinate must be 32 bytes.", nameof(uCoordinate));

            var k = (byte[])scalar.Clone();
            k[0] &= 248;
            k[31] &= 127;
            k[31] |= 64;

            var u = (byte[])uCoordinate.Clone();
            u[31] &= 127;
            var x1 = Mod(new BigInteger(u, isUnsigned: true, isBigEndian: false));

            BigInteger x2 = BigInteger.One;
            BigInteger z2 = BigInteger.Zero;
            BigInteger x3 = x1;
            BigInteger z3 = BigInteger.One;
            var swap = 0;

            for (var t = 254; t >= 0; t--)
            {
                var kt = (k[t >> 3] >> (t & 7)) & 1;
                swap ^= kt;
                if (swap != 0)
                {
                    (x2, x3) = (x3, x2);
                    (z2, z3) = (z3, z2);
                }
                swap = kt;

                var a = Mod(x2 + z2);
                var aa = Mod(a * a);
                var b = Mod(x2 - z2);
                var bb = Mod(b * b);
                var e = Mod(aa - bb);
                var c = Mod(x3 + z3);
                var d = Mod(x3 - z3);
                var da = Mod(d * a);
                var cb = Mod(c * b);

                var dapcb = Mod(da + cb);
                var damcb = Mod(da - cb);
                x3 = Mod(dapcb * dapcb);
                z3 = Mod(x1 * Mod(damcb * damcb));
                x2 = Mod(aa * bb);
                z2 = Mod(e * Mod(aa + Mod(A24 * e)));
            }

            if (swap != 0)
            {
                (x2, x3) = (x3, x2);
                (z2, z3) = (z3, z2);
            }

            var invZ2 = BigInteger.ModPow(z2, PMinus2, P);
            var res = Mod(x2 * invZ2);
            var raw = res.ToByteArray(isUnsigned: true, isBigEndian: false);
            var outBytes = new byte[32];
            Array.Copy(raw, 0, outBytes, 0, Math.Min(raw.Length, 32));

            if (checkZero)
            {
                byte acc = 0;
                for (var i = 0; i < 32; i++) acc |= outBytes[i];
                if (acc == 0)
                    throw new CryptographicException("X25519 produced all-zero shared secret.");
            }
            return outBytes;
        }

        private static BigInteger Mod(BigInteger v)
        {
            var r = v % P;
            return r.Sign < 0 ? r + P : r;
        }
    }
}
