using ETL_SQL.Core.Common;
using Xunit;

namespace ETL_SQL.Tests.Security;

/// <summary>
/// User-controlled values written to logs and the console stay on one line and cannot carry
/// terminal escape sequences or bidirectional overrides.
/// </summary>
public sealed class LogSanitizerTests
{
    [Theory]
    [InlineData("job-1", "job-1")]                                   // clean text is returned as is
    [InlineData("a\r\nFAKE ENTRY", "aFAKE ENTRY")]                    // line breaks are removed
    [InlineData("a\tb", "a b")]                                       // a tab becomes a space
    [InlineData("x\u001b[2Jy", "x?[2Jy")]                             // ESC cannot start a sequence
    [InlineData("x\u009b2Jy", "x?2Jy")]                               // nor can the C1 CSI
    [InlineData("a\u0007\u007fb", "a??b")]                            // BEL and DEL
    [InlineData("a\u2028b\u2029c", "a?b?c")]                          // Unicode line/paragraph separators
    [InlineData("invoice\u202Etxt.exe", "invoice?txt.exe")]           // right-to-left override
    [InlineData("a\u2066b\u2069c\u200Fd", "a?b?c?d")]                 // isolates and marks
    [InlineData("Café 数据", "Café 数据")]                             // ordinary non-ASCII text is kept
    public void CleanKeepsOneSafeLine(string input, string expected) =>
        Assert.Equal(expected, LogSanitizer.Clean(input));

    [Fact]
    public void NullAndEmptyPassThrough()
    {
        Assert.Null(LogSanitizer.Clean((string?)null));
        Assert.Equal("", LogSanitizer.Clean(""));
    }
}
