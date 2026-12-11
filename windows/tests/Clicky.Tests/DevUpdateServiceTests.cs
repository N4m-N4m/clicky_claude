using Clicky.App;
using Xunit;

namespace Clicky.Tests;

public class DevUpdateServiceTests
{
    [Theory]
    [InlineData("bbb", "aaa", null, 0, true)]   // HEAD moved past the running build (local commit or pull)
    [InlineData("aaa", "aaa", null, 0, false)]  // up to date
    [InlineData("bbb", "aaa", "bbb", 3, false)] // that commit already failed to build: don't loop
    [InlineData("bbb", null, null, 0, false)]   // a build from before build-commit.txt, nothing pulled
    [InlineData("bbb", null, null, 2, true)]    // ...but replaced once something new was pulled
    [InlineData("BBB", "bbb", null, 0, false)]  // case-insensitive hashes
    public void NeedsRebuild(string head, string? built, string? failed, int pulled, bool expected) =>
        Assert.Equal(expected, DevUpdateService.NeedsRebuild(head, built, failed, pulled));
}
