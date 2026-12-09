using FluentAssertions;
using Pannella.Helpers;

namespace Pannella.Tests.Unit.Helpers;

public class AssetDigestTests : IDisposable
{
    // SHA-256 of the ASCII bytes "hello"
    private const string HELLO_SHA256 = "2cf24dba5fb0a30e26e83b2ac5b9e29e1b161e5c1fa7425e73043362938b9824";

    private readonly string path = Path.Combine(Path.GetTempPath(), $"digest-{Guid.NewGuid():N}.bin");

    public AssetDigestTests()
    {
        File.WriteAllText(path, "hello");
    }

    public void Dispose()
    {
        File.Delete(path);
    }

    [Fact]
    public void Valid_WhenDigestMatches()
    {
        Util.CheckAssetDigest(path, $"sha256:{HELLO_SHA256}").Should().Be(Util.DigestResult.Valid);
    }

    [Fact]
    public void Valid_IsCaseInsensitive()
    {
        Util.CheckAssetDigest(path, $"SHA256:{HELLO_SHA256.ToUpperInvariant()}").Should().Be(Util.DigestResult.Valid);
    }

    [Fact]
    public void Mismatch_WhenFileContentDiffers()
    {
        File.WriteAllText(path, "tampered");

        Util.CheckAssetDigest(path, $"sha256:{HELLO_SHA256}").Should().Be(Util.DigestResult.Mismatch);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void Missing_WhenNoDigestPublished(string digest)
    {
        Util.CheckAssetDigest(path, digest).Should().Be(Util.DigestResult.Missing);
    }

    [Fact]
    public void Unsupported_WhenAlgorithmIsNotSha256()
    {
        Util.CheckAssetDigest(path, "sha512:abcd").Should().Be(Util.DigestResult.Unsupported);
    }
}
