using System.Text;
using PeerLink;
using Xunit;

namespace PeerLink.Tests;

public sealed class PairingCodeTests
{
    private readonly PairingCode _code = new(Guid.NewGuid(), PeerFrame.MakeKey());

    [Fact]
    public void Crc16CheckValue() => Assert.Equal(0x29B1, PairingCode.Crc16("123456789"u8));

    [Theory]
    [InlineData("", "")]
    [InlineData("f", "MY")]
    [InlineData("fo", "MZXQ")] // codespell:ignore fo
    [InlineData("foo", "MZXW6")]
    [InlineData("foob", "MZXW6YQ")]
    [InlineData("fooba", "MZXW6YTB")]
    [InlineData("foobar", "MZXW6YTBOI")]
    public void Base32Rfc4648Vectors(string plain, string encoded)
    {
        Assert.Equal(encoded, Base32.Encode(Encoding.ASCII.GetBytes(plain)));
        Assert.Equal(Encoding.ASCII.GetBytes(plain), Base32.Decode(encoded));
    }

    [Fact]
    public void Base32RejectsBadInput()
    {
        Assert.Null(Base32.Decode("MZXW1"));
        // Non-zero trailing bits are not a canonical encoding.
        Assert.Null(Base32.Decode("MZ"));
    }

    [Fact]
    public void Shape()
    {
        var text = _code.ToString();
        Assert.StartsWith("mbl1:", text, StringComparison.Ordinal);
        var groups = text[5..].Split('-');
        Assert.Equal(20, groups.Length);
        Assert.All(groups, group => Assert.Equal(4, group.Length));
        Assert.Equal(104, text.Length);
    }

    [Fact]
    public void RoundTripIgnoresCaseSpacesAndDashes()
    {
        var messy = "  " + _code.ToString().ToLowerInvariant().Replace("-", " \r\n", StringComparison.Ordinal) + "\n";
        foreach (var input in new[] { _code.ToString(), messy, "MBL1:" + _code.ToString()[5..] })
        {
            Assert.True(PairingCode.TryParse(input, out var parsed, out var error), error.ToString());
            Assert.Equal(_code.SenderId, parsed!.SenderId);
            Assert.Equal(_code.Key, parsed.Key);
        }
    }

    [Fact]
    public void TypoIsCaught()
    {
        var characters = _code.ToString().ToCharArray();
        characters[10] = characters[10] == 'A' ? 'B' : 'A';
        Assert.False(PairingCode.TryParse(new string(characters), out _, out var error));
        Assert.Equal(PairingCode.DecodeError.ChecksumMismatch, error);
    }

    [Fact]
    public void Errors()
    {
        Assert.False(PairingCode.TryParse("ABCD-EFGH", out _, out var error));
        Assert.Equal(PairingCode.DecodeError.MissingPrefix, error);
        Assert.False(PairingCode.TryParse("mbl1:" + new string('A', 79) + "0", out _, out error));
        Assert.Equal(PairingCode.DecodeError.BadCharacter, error);
        Assert.False(PairingCode.TryParse(_code.ToString()[..^4], out _, out error));
        Assert.Equal(PairingCode.DecodeError.BadLength, error);
    }
}
