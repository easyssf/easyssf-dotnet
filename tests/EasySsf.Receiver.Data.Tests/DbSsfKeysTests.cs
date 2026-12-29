using EasySsf.Core.Data;

namespace EasySsf.Receiver.Data.Tests;

/// <summary>
/// The keys of rows, the SHA-256 of what they are looked up by, as the Java library makes them.
/// </summary>
public sealed class DbSsfKeysTests
{
    [Fact]
    public void PartsThatMakeTheSameTextAreKeptApart()
    {
        Assert.NotEqual(DbSsfKeys.Of("a", "bc"), DbSsfKeys.Of("ab", "c"));
        Assert.NotEqual(DbSsfKeys.Of("b", "a"), DbSsfKeys.Of("a", "b"));
        Assert.NotEqual(DbSsfKeys.Of("a"), DbSsfKeys.Of("A"));
    }

    [Fact]
    public void KeyIsTheSameForTheSamePartsAndLowerCaseHex()
    {
        string key = DbSsfKeys.Of("https://issuer.example", "acme");
        Assert.Equal(DbSsfKeys.Of("https://issuer.example", "acme"), key);
        Assert.Matches("^[0-9a-f]{64}$", key);
        // the length of each part and the part
        Assert.Equal(DbSsfKeys.OfText("2:ab1:c"), DbSsfKeys.Of("ab", "c"));
    }

    [Fact]
    public void KeyOfATextIsItsSha256()
    {
        Assert.Equal("ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad", DbSsfKeys.OfText("abc"));
        // in UTF-8
        Assert.Equal("4a99557e4033c3539de2eb65472017cad5f9557f7a0625a09f1c3f6e2ba69c4c", DbSsfKeys.OfText("\u00E9"));
    }

    [Fact]
    public void TextsThatDifferInASurrogateWithoutItsPairHaveTwoKeys()
    {
        // an encoder writes one replacement for each of them
        string[] keys = [DbSsfKeys.OfText("a\uD800"), DbSsfKeys.OfText("a\uD801"), DbSsfKeys.OfText("a?"), DbSsfKeys.OfText("a\uDC00"), DbSsfKeys.OfText("a\uFFFD")];
        Assert.Equal(keys.Length, keys.Distinct().Count());
        Assert.NotEqual(DbSsfKeys.Of("a?"), DbSsfKeys.Of("a\uD800"));
        // as the Java library writes it: the three bytes its number would have in UTF-8
        Assert.Equal(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData([(byte)'a', 0xED, 0xA0, 0x80])), DbSsfKeys.OfText("a\uD800"));
        // text that is Unicode has the key it had, a pair of surrogates among it
        Assert.Equal(Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes("a\U0001F511"))),
            DbSsfKeys.OfText("a\uD83D\uDD11"));
    }
}
