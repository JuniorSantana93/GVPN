using System.Numerics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using Org.BouncyCastle.Bcpg;
using Org.BouncyCastle.Bcpg.OpenPgp;
using Org.BouncyCastle.Crypto.Generators;

namespace GVPN.Services;

internal sealed record ProtonSrpProof(byte[] ClientEphemeral, byte[] ClientProof, byte[] ExpectedServerProof);

/// <summary>Proton SRP-6a proof generation, ported from ProtonMail/go-srp.</summary>
internal static class ProtonSrp
{
    private const int GroupBits = 2048;
    private const string ModulusSigningKey = """
-----BEGIN PGP PUBLIC KEY BLOCK-----

xjMEXAHLgxYJKwYBBAHaRw8BAQdAFurWXXwjTemqjD7CXjXVyKf0of7n9Ctm
L8v9enkzggHNEnByb3RvbkBzcnAubW9kdWx1c8J3BBAWCgApBQJcAcuDBgsJ
BwgDAgkQNQWFxOlRjyYEFQgKAgMWAgECGQECGwMCHgEAAPGRAP9sauJsW12U
MnTQUZpsbJb53d0Wv55mZIIiJL2XulpWPQD/V6NglBd96lZKBmInSXX/kXat
Sv+y0io+LR8i2+jV+AbOOARcAcuDEgorBgEEAZdVAQUBAQdAeJHUz1c9+KfE
kSIgcBRE3WuXC4oj5a2/U3oASExGDW4DAQgHwmEEGBYIABMFAlwBy4MJEDUF
hcTpUY8mAhsMAAD/XQD8DxNI6E78meodQI+wLsrKLeHn32iLvUqJbVDhfWSU
WO4BAMcm1u02t4VKw++ttECPt+HUgPUq5pqQWe5Q2cW4TMsE
=Y4Mw
-----END PGP PUBLIC KEY BLOCK-----
""";

    public static ProtonSrpProof CreateProof(int version, string username, string password,
        string saltBase64, string signedModulus, string serverEphemeralBase64)
    {
        if (version is not (3 or 4))
            throw new NotSupportedException($"A versão SRP {version} ainda não está implementada nesta migração.");

        byte[] modulus = VerifyAndReadModulus(signedModulus);
        byte[] salt = Convert.FromBase64String(saltBase64);
        byte[] serverEphemeral = Convert.FromBase64String(serverEphemeralBase64);
        if (modulus.Length != GroupBits / 8 || serverEphemeral.Length != GroupBits / 8)
            throw new CryptographicException("A Proton retornou parâmetros SRP com tamanho inválido.");

        byte[] salted = [.. salt, .. Encoding.ASCII.GetBytes("proton")];
        string bcryptSalt = EncodeBcryptBase64(salted);
        byte[] bcryptSaltBytes = DecodeBcryptBase64(bcryptSalt);
        string bcrypt = OpenBsdBCrypt.Generate("2y", password.ToCharArray(), bcryptSaltBytes, 10);
        byte[] passwordHash = ExpandHash([.. Encoding.ASCII.GetBytes(bcrypt), .. modulus]);

        BigInteger n = ToInteger(modulus);
        BigInteger b = ToInteger(serverEphemeral);
        BigInteger x = ToInteger(passwordHash);
        BigInteger g = new(2);
        BigInteger k = ToInteger(ExpandHash([.. ToFixedLittleEndian(g, GroupBits / 8), .. modulus])) % n;
        BigInteger a;
        BigInteger aPublic;
        byte[] aPublicBytes;
        do
        {
            byte[] secretBytes = RandomNumberGenerator.GetBytes(GroupBits / 8);
            a = ToInteger(secretBytes) % (n - BigInteger.One);
            CryptographicOperations.ZeroMemory(secretBytes);
            if (a <= GroupBits * 2) continue;
            aPublic = BigInteger.ModPow(g, a, n);
            aPublicBytes = ToFixedLittleEndian(aPublic, GroupBits / 8);
            break;
        } while (true);

        BigInteger u = ToInteger(ExpandHash([.. aPublicBytes, .. serverEphemeral]));
        if (u.IsZero) throw new CryptographicException("A Proton retornou um parâmetro SRP inválido.");
        BigInteger baseValue = Mod(b - (k * BigInteger.ModPow(g, x, n) % n), n);
        BigInteger exponent = Mod(a + (u * x), n - BigInteger.One);
        byte[] sharedSecret = ToFixedLittleEndian(BigInteger.ModPow(baseValue, exponent, n), GroupBits / 8);
        byte[] clientProof = ExpandHash([.. aPublicBytes, .. serverEphemeral, .. sharedSecret]);
        byte[] serverProof = ExpandHash([.. aPublicBytes, .. clientProof, .. sharedSecret]);

        CryptographicOperations.ZeroMemory(salted);
        CryptographicOperations.ZeroMemory(passwordHash);
        CryptographicOperations.ZeroMemory(sharedSecret);
        CryptographicOperations.ZeroMemory(bcryptSaltBytes);
        return new ProtonSrpProof(aPublicBytes, clientProof, serverProof);
    }

    private static byte[] VerifyAndReadModulus(string signedMessage)
    {
        using var signedStream = new ArmoredInputStream(new MemoryStream(Encoding.ASCII.GetBytes(signedMessage)));
        using var clearText = new MemoryStream();
        while (signedStream.IsClearText())
        {
            int value = signedStream.ReadByte();
            if (value < 0) break;
            clearText.WriteByte((byte)value);
        }
        byte[] clearBytes = clearText.ToArray();
        // ArmoredInputStream consumes the first '-' of the signature boundary
        // while it transitions out of cleartext mode. The preceding line break
        // separates the cleartext from the signature and is not signed content.
        int clearLength = clearBytes.Length;
        if (clearLength == 0 || clearBytes[clearLength - 1] != (byte)'-')
            throw new CryptographicException("O bloco assinado do módulo SRP da Proton está malformado.");
        clearLength--;
        if (clearLength > 0 && clearBytes[clearLength - 1] == (byte)'\n') clearLength--;
        if (clearLength > 0 && clearBytes[clearLength - 1] == (byte)'\r') clearLength--;
        clearBytes = clearBytes[..clearLength];

        using var keyStream = PgpUtilities.GetDecoderStream(new MemoryStream(Encoding.ASCII.GetBytes(ModulusSigningKey)));
        var keyBundle = new PgpPublicKeyRingBundle(keyStream);
        var factory = new PgpObjectFactory(signedStream);
        PgpObject? item = factory.NextPgpObject();
        while (item is PgpMarker) item = factory.NextPgpObject();
        if (item is not PgpSignatureList signatures || signatures.Count == 0)
            throw new CryptographicException("A assinatura do módulo SRP da Proton não foi encontrada.");

        PgpSignature signature = signatures[0];
        PgpPublicKey? publicKey = keyBundle.GetPublicKey(signature.KeyId);
        if (publicKey is null) throw new CryptographicException("A chave de assinatura SRP da Proton não foi encontrada.");
        signature.InitVerify(publicKey);
        signature.Update(clearBytes);
        if (!signature.Verify()) throw new CryptographicException("A assinatura do módulo SRP da Proton é inválida.");
        return Convert.FromBase64String(Encoding.ASCII.GetString(clearBytes).Trim());
    }

    private static BigInteger Mod(BigInteger value, BigInteger modulus)
    {
        BigInteger result = value % modulus;
        return result.Sign < 0 ? result + modulus : result;
    }

    private static BigInteger ToInteger(byte[] littleEndian) =>
        new(littleEndian, isUnsigned: true, isBigEndian: false);

    private static byte[] ToFixedLittleEndian(BigInteger value, int size)
    {
        byte[] raw = value.ToByteArray(isUnsigned: true, isBigEndian: false);
        if (raw.Length > size) throw new CryptographicException("O resultado SRP excedeu o tamanho esperado.");
        byte[] result = new byte[size];
        raw.CopyTo(result, 0);
        CryptographicOperations.ZeroMemory(raw);
        return result;
    }

    private static byte[] ExpandHash(byte[] input)
    {
        byte[] expanded = new byte[256];
        byte[] blockInput = new byte[input.Length + 1];
        input.CopyTo(blockInput, 0);
        for (byte counter = 0; counter < 4; counter++)
        {
            blockInput[^1] = counter;
            SHA512.HashData(blockInput).CopyTo(expanded, counter * 64);
        }
        CryptographicOperations.ZeroMemory(blockInput);
        return expanded;
    }

    private static byte[] DecodeBcryptBase64(string encoded)
    {
        const string alphabet = "./ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789";
        var output = new List<byte>(16);
        for (int i = 0; i < encoded.Length; i += 4)
        {
            int count = Math.Min(4, encoded.Length - i);
            int a = alphabet.IndexOf(encoded[i]);
            int b = count > 1 ? alphabet.IndexOf(encoded[i + 1]) : 0;
            int c = count > 2 ? alphabet.IndexOf(encoded[i + 2]) : 0;
            int d = count > 3 ? alphabet.IndexOf(encoded[i + 3]) : 0;
            if (a < 0 || b < 0 || c < 0 || d < 0) throw new FormatException("O salt SRP da Proton é inválido.");
            output.Add((byte)((a << 2) | (b >> 4)));
            if (count > 2) output.Add((byte)((b << 4) | (c >> 2)));
            if (count > 3) output.Add((byte)((c << 6) | d));
        }
        if (output.Count != 16) throw new FormatException("O salt SRP da Proton tem tamanho inválido.");
        return output.ToArray();
    }

    private static string EncodeBcryptBase64(byte[] input)
    {
        const string alphabet = "./ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789";
        var output = new StringBuilder((input.Length * 4 + 2) / 3);
        int index = 0;
        while (index < input.Length)
        {
            int first = input[index++] & 0xff;
            output.Append(alphabet[first >> 2]);
            first = (first & 0x03) << 4;
            if (index >= input.Length)
            {
                output.Append(alphabet[first]);
                break;
            }

            int second = input[index++] & 0xff;
            output.Append(alphabet[first | (second >> 4)]);
            first = (second & 0x0f) << 2;
            if (index >= input.Length)
            {
                output.Append(alphabet[first]);
                break;
            }

            second = input[index++] & 0xff;
            output.Append(alphabet[first | (second >> 6)]);
            output.Append(alphabet[second & 0x3f]);
        }
        return output.ToString();
    }
}
