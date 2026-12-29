using System.Text;
using System.Text.Json;

using EasySsf.Core.Support;

namespace EasySsf.Core.Tests;

public class SsfUnicodeTests
{
    [Fact]
    public void TextWithASurrogateWithoutItsPairIsNotUnicode()
    {
        Assert.False(SsfUnicode.IsWellFormed("a\uD800b"));
        Assert.False(SsfUnicode.IsWellFormed("\uDC00"));
        Assert.False(SsfUnicode.IsWellFormed("\uDC00\uD800"));
        Assert.False(SsfUnicode.IsWellFormed("a\uD83D"));
        Assert.True(SsfUnicode.IsWellFormed("a\U0001F600b"));
        Assert.True(SsfUnicode.IsWellFormed("order-\0-1"));
        Assert.True(SsfUnicode.IsWellFormed(""));
        Assert.True(SsfUnicode.IsWellFormed(null));
    }

    [Fact]
    public void UnpairedSurrogatesAreWrittenAsTheEscapesTheyCameAs()
    {
        Assert.Equal("\"a\\uD800b\"", SsfUnicode.ToJsonString("a\uD800b"));
        Assert.Equal("\"\\uDC00\\uD800\"", SsfUnicode.ToJsonString("\uDC00\uD800"));
        // what is Unicode is a JSON string any reader takes
        foreach (string text in new[] { "plain", "quote\" and \\ and \n", "smile \U0001F600", "nul \0", "" })
        {
            Assert.Equal(text, JsonDocument.Parse(SsfUnicode.ToJsonString(text)).RootElement.GetString());
        }
    }

    [Fact]
    public void TextThatIsNotUnicodeIsReadAsItIsWritten()
    {
        foreach (string json in new[] { "\"a\\uD800b\"", "\"\\uDC00\\uD800 \\\" \\\\ \\/ \\n \\t \\u0041\"", "\"plain\"", "\"smile \\uD83D\\uDE00\"" })
        {
            Utf8JsonReader reader = new(Encoding.UTF8.GetBytes(json));
            Assert.True(reader.Read());
            string text = SsfUnicode.ReadText(ref reader);
            // written again it is the same text
            Utf8JsonReader again = new(Encoding.UTF8.GetBytes(SsfUnicode.ToJsonString(text)));
            Assert.True(again.Read());
            Assert.Equal(text, SsfUnicode.ReadText(ref again));
        }
        Utf8JsonReader lone = new(Encoding.UTF8.GetBytes("\"a\\uD800b\""));
        lone.Read();
        Assert.Equal("a\uD800b", SsfUnicode.ReadText(ref lone));
    }

    [Fact]
    public void TextForAPersonIsMadeFitForADatabase()
    {
        Assert.Equal("order-\uFFFD-1", SsfUnicode.Storable("order-\0-1"));
        Assert.Equal("order-\uFFFD-2", SsfUnicode.Storable("order-\uD800-2"));
        Assert.Equal("\uFFFD\uFFFD", SsfUnicode.Storable("\uDC00\uD800"));
        string fine = "smile \U0001F600";
        Assert.Same(fine, SsfUnicode.Storable(fine));
        Assert.Null(SsfUnicode.Storable(null));
    }
}
