using System.Reflection;
using System.Security.Cryptography;

namespace FamilyMoney.Updates;

public enum ManifestSignatureStatus
{
    NotConfigured,
    Missing,
    Valid,
    Invalid,
}

/// <summary>
/// ECDSA P-256 подпись update.json. Отдельный offline-ключ не дает подменить
/// манифест даже при компрометации GitHub-релиза; APK/zip остаются привязаны
/// к хешам из подписанного манифеста.
/// </summary>
public static class ManifestSigner
{
    public const string SignatureAssetName = "update.json.sig";

    public static (string PublicKey, string PrivateKey) GenerateKeyPair()
    {
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        return (
            Convert.ToBase64String(key.ExportSubjectPublicKeyInfo()),
            Convert.ToBase64String(key.ExportPkcs8PrivateKey()));
    }

    public static string Sign(ReadOnlySpan<byte> data, string privateKeyBase64)
    {
        using var key = ECDsa.Create();
        key.ImportPkcs8PrivateKey(Convert.FromBase64String(privateKeyBase64), out _);
        var signature = key.SignData(
            data,
            HashAlgorithmName.SHA256,
            DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        return Convert.ToBase64String(signature);
    }

    public static bool Verify(
        ReadOnlySpan<byte> data,
        string signatureBase64,
        string publicKeyBase64)
    {
        try
        {
            using var key = ECDsa.Create();
            key.ImportSubjectPublicKeyInfo(Convert.FromBase64String(publicKeyBase64), out _);
            return key.VerifyData(
                data,
                Convert.FromBase64String(signatureBase64),
                HashAlgorithmName.SHA256,
                DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        }
        catch (Exception)
        {
            return false;
        }
    }
}

/// <summary>
/// Публичный ключ зашивается в сборку через -p:ManifestPublicKey=...
/// Локальная сборка без ключа работает без подписи; релизная — требует её.
/// </summary>
public static class ManifestSignatureSettings
{
    public const string PublicKeyMetadata = "FamilyMoney.ManifestPublicKey";

    public static string? PublicKey { get; } = LoadPublicKey();

    public static bool IsConfigured => !string.IsNullOrWhiteSpace(PublicKey);

    public static ManifestSignatureStatus Verify(byte[] manifest, string? signatureBase64)
    {
        if (!IsConfigured)
        {
            return ManifestSignatureStatus.NotConfigured;
        }

        if (string.IsNullOrWhiteSpace(signatureBase64))
        {
            return ManifestSignatureStatus.Missing;
        }

        return ManifestSigner.Verify(manifest, signatureBase64, PublicKey!)
            ? ManifestSignatureStatus.Valid
            : ManifestSignatureStatus.Invalid;
    }

    private static string? LoadPublicKey()
    {
        var metadata = typeof(ManifestSignatureSettings).Assembly
            .GetCustomAttributes<AssemblyMetadataAttribute>();
        return metadata
            .FirstOrDefault(attribute => attribute.Key == PublicKeyMetadata)
            ?.Value
            ?.Trim();
    }
}
