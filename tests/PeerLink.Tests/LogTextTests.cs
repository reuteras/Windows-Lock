using PeerLink;
using Xunit;

namespace PeerLink.Tests;

/// <summary>Log lines stay one line each. Mirrors testLineBreaksCannotAddLines in MacBook-lock.</summary>
public sealed class LogTextTests
{
    [Fact]
    public void LineBreaksCannotAddLines()
    {
        // A Mac name chosen by someone on the network, trying to fake a log line.
        const string fake = "2026-01-01 00:00:00.000 +00:00 INFO paired with Mac";
        var line = LogText.OneLine($"paired with x\n{fake}\r\u2028\u2029\u001B[0m\u0085");

        Assert.DoesNotContain('\n', line);
        Assert.DoesNotContain('\r', line);
        Assert.Equal(@"paired with x\n" + fake + @"\r\u{2028}\u{2029}\u{1b}[0m\u{85}", line);
    }

    [Fact]
    public void PrintableTextIsKept()
    {
        const string text = "tab\tstays, ÅÄÖ and emoji 🔒 stay";
        Assert.Same(text, LogText.OneLine(text));
        Assert.Equal("🔒\\n🔒", LogText.OneLine("🔒\n🔒"));
        Assert.Equal(string.Empty, LogText.OneLine(string.Empty));
    }
}
