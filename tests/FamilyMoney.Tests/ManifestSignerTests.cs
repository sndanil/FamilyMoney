using System.Text;
using FamilyMoney.Updates;
using Xunit;

namespace FamilyMoney.Tests;

public sealed class ManifestSignerTests
{
    [Fact]
    public void SignAndVerify_RoundTrips()
    {
        var (publicKey, privateKey) = ManifestSigner.GenerateKeyPair();
        var data = Encoding.UTF8.GetBytes("""{"schema":1,"version":"0.261207.1"}""");

        var signature = ManifestSigner.Sign(data, privateKey);

        Assert.True(ManifestSigner.Verify(data, signature, publicKey));
    }

    [Fact]
    public void Verify_RejectsTamperedManifest()
    {
        var (publicKey, privateKey) = ManifestSigner.GenerateKeyPair();
        var data = Encoding.UTF8.GetBytes("""{"schema":1,"version":"0.261207.1"}""");
        var signature = ManifestSigner.Sign(data, privateKey);

        var tampered = Encoding.UTF8.GetBytes("""{"schema":1,"version":"0.261207.2"}""");

        Assert.False(ManifestSigner.Verify(tampered, signature, publicKey));
    }

    [Fact]
    public void Verify_RejectsWrongKey()
    {
        var (_, privateKey) = ManifestSigner.GenerateKeyPair();
        var (otherPublicKey, _) = ManifestSigner.GenerateKeyPair();
        var data = Encoding.UTF8.GetBytes("manifest");
        var signature = ManifestSigner.Sign(data, privateKey);

        Assert.False(ManifestSigner.Verify(data, signature, otherPublicKey));
    }

    [Fact]
    public void Settings_WithoutConfiguredKey_DoesNotRequireSignature()
    {
        Assert.Equal(
            ManifestSignatureStatus.NotConfigured,
            ManifestSignatureSettings.Verify([1, 2, 3], signatureBase64: null));
    }
}
