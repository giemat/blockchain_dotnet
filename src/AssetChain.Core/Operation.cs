using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace AssetChain.Core;

public static class OpType
{
    public const string Register = "REGISTER";
    public const string Issue = "ISSUE";
    public const string Transfer = "TRANSFER";
    public const string Redeem = "REDEEM";
    public const string Noop = "NOOP";
}

public sealed class Operation
{
    public string Type { get; set; } = "";
    public string OpId { get; set; } = "";
    public string? AssetId { get; set; }
    public string? From { get; set; }
    public string? To { get; set; }
    public string? Prev { get; set; }
    public string? PublicKey { get; set; }
    public string? Table { get; set; }
    public string? Slot { get; set; }
    public string? Price { get; set; }
    public string? Signature { get; set; }

    public byte[] SigningBytes() => Encoding.UTF8.GetBytes(string.Join("\n",
        "assetchain-v2", Type, OpId, AssetId ?? "", From ?? "", To ?? "", Prev ?? "", PublicKey ?? "",
        Table ?? "", Slot ?? "", Price ?? ""));
}

public static class Json
{
    public static readonly JsonSerializerOptions Options = new(JsonSerializerDefaults.Web) { WriteIndented = true };
}

public static class Crypto
{
    public static (string PrivatePem, string PublicKey) NewKey()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        return (key.ExportPkcs8PrivateKeyPem(), PublicKeyOf(key));
    }

    public static string PublicKeyFromPem(string privatePem)
    {
        using var key = ECDsa.Create();
        key.ImportFromPem(privatePem);
        return PublicKeyOf(key);
    }

    public static string Sign(string privatePem, byte[] data)
    {
        using var key = ECDsa.Create();
        key.ImportFromPem(privatePem);
        return Convert.ToBase64String(key.SignData(data, HashAlgorithmName.SHA256));
    }

    public static bool Verify(string publicKey, byte[] data, string? signature)
    {
        if (string.IsNullOrEmpty(signature)) return false;
        try
        {
            using var key = ECDsa.Create();
            key.ImportSubjectPublicKeyInfo(Convert.FromBase64String(publicKey), out _);
            return key.VerifyData(data, Convert.FromBase64String(signature), HashAlgorithmName.SHA256);
        }
        catch (FormatException) { return false; }
        catch (CryptographicException) { return false; }
    }

    public static string Sha256Hex(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

    static string PublicKeyOf(ECDsa key) => Convert.ToBase64String(key.ExportSubjectPublicKeyInfo());
}
