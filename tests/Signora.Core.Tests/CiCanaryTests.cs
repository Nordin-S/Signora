namespace Signora.Core.Tests;

public sealed class CiCanaryTests
{
    [Fact]
    public void Deliberately_fails_to_prove_CI_catches_failures() => Assert.Fail("CI canary: this test must make the check fail.");
}
