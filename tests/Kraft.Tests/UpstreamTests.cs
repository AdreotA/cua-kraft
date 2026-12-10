using Kraft;
using Xunit;
using Sig = Kraft.Decide.Signature;

namespace Kraft.Tests;

/// Passthrough sends the elevated agent's calls (including secrets) to the cua-driver pipe: only the expected
/// cua-driver.exe, elevated, of the agent's own account, with a valid signature may receive them.
public class UpstreamTests
{
    const string Expected = @"C:\Users\user\AppData\Local\Programs\Cua\cua-driver\bin\cua-driver.exe";
    const string Me = "S-1-5-21-1000-2000-3000-1001";

    // sameFile: what Native.SameFile reports (file identity); here simply the text comparison, like a test without links
    static string Check(string path = Expected, string owner = Me, int il = 0x3000, Sig sig = Sig.Valid, bool allowUnsigned = false,
                        bool? sameFile = null) =>
        Decide.UpstreamServer(path, Expected, sameFile ?? string.Equals(path, Expected, StringComparison.OrdinalIgnoreCase),
                              owner, Me, il, sig, allowUnsigned);

    [Fact]
    public void ExpectedDriverIsAccepted() => Assert.Null(Check());

    [Fact]
    public void PathComparisonIgnoresCase() => Assert.Null(Check(path: Expected.ToUpperInvariant()));

    // the installer links ...\cua-driver\bin to ...\.cua-driver\packages\releases\<version>: the process reports the
    // resolved path, which is accepted when it is the same file
    [Fact]
    public void ResolvedPathOfTheSameFileIsAccepted() =>
        Assert.Null(Check(path: @"C:\Users\user\.cua-driver\packages\releases\0.34.0\cua-driver.exe", sameFile: true));

    [Fact]
    public void SameFileNameInAnotherFolderIsRejected() =>
        Assert.Contains("not the expected", Check(path: @"C:\Users\Public\cua-driver.exe"));

    [Fact]
    public void OtherAccountIsRejected() =>
        Assert.Contains("account", Check(owner: "S-1-5-21-1000-2000-3000-1002"));

    [Fact]
    public void UnknownOwnerIsRejected() => Assert.NotNull(Check(owner: null));

    [Fact]
    public void NotElevatedIsRejected() => Assert.Contains("elevated", Check(il: 0x2000));

    [Fact]
    public void InvalidSignatureIsRejected() => Assert.Contains("signature", Check(sig: Sig.Invalid));

    [Fact]
    public void UnsignedIsRejectedUnlessAllowed()
    {
        Assert.Contains("not signed", Check(sig: Sig.Unsigned));
        Assert.Null(Check(sig: Sig.Unsigned, allowUnsigned: true));
        Assert.NotNull(Check(sig: Sig.Invalid, allowUnsigned: true));   // a broken signature is never accepted
    }
}
