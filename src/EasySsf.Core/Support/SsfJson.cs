using System.Buffers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace EasySsf.Core.Support;

/// <summary>
/// JSON helpers for the value objects of the protocol, which hold their raw claims as
/// <see cref="JsonElement"/>s: immutable, and cloned so that they outlive the document they
/// were parsed from.
/// </summary>
public static class SsfJson
{
    /// <summary>
    /// An empty JSON object.
    /// </summary>
    public static JsonElement EmptyObject { get; } = Parse("{}");

    /// <summary>
    /// Parses a JSON document into an element that does not depend on the document. Every string
    /// and member name of the element can be read: a document with text that is not Unicode is not
    /// parsed, see <see cref="Parse(ReadOnlyMemory{byte})"/>.
    /// </summary>
    /// <exception cref="JsonException">if the text is not valid JSON</exception>
    public static JsonElement Parse(string json)
    {
        ArgumentNullException.ThrowIfNull(json);
        return Parse(Encoding.UTF8.GetBytes(json));
    }

    /// <summary>
    /// Parses a JSON document into an element that does not depend on the document. Every string
    /// and member name of the element can be read: a document with text that is not Unicode, an
    /// escaped surrogate without its pair (RFC 8259, section 8.2) or bytes that are not UTF-8, is not
    /// parsed. <see cref="JsonDocument"/> takes such a document and only fails when the string is
    /// read, with an <see cref="InvalidOperationException"/> wherever that happens to be; what the
    /// receiver parses comes from outside and is rejected here instead, as a document that is not
    /// JSON.
    /// </summary>
    /// <exception cref="JsonException">if the text is not valid JSON</exception>
    public static JsonElement Parse(ReadOnlyMemory<byte> utf8Json)
    {
        using JsonDocument document = JsonDocument.Parse(utf8Json);
        CheckText(utf8Json.Span);
        return document.RootElement.Clone();
    }

    /// <summary>
    /// Reads every string and member name that is escaped or not ASCII once, which is where text
    /// that is not Unicode shows.
    /// </summary>
    private static void CheckText(ReadOnlySpan<byte> utf8Json)
    {
        Utf8JsonReader reader = new(utf8Json);
        char[]? buffer = null;
        try
        {
            while (reader.Read())
            {
                if (reader.TokenType is not (JsonTokenType.String or JsonTokenType.PropertyName))
                {
                    continue;
                }
                ReadOnlySpan<byte> text = reader.ValueSpan;
                if (!reader.ValueIsEscaped && Ascii.IsValid(text))
                {
                    continue;
                }
                // unescaped UTF-16 text is never longer than its UTF-8 bytes
                if (buffer is null || buffer.Length < text.Length)
                {
                    if (buffer is not null)
                    {
                        ArrayPool<char>.Shared.Return(buffer);
                    }
                    buffer = ArrayPool<char>.Shared.Rent(text.Length);
                }
                try
                {
                    reader.CopyString(buffer);
                }
                catch (InvalidOperationException ex)
                {
                    throw new JsonException("The JSON document contains text that is not Unicode (RFC 8259, section 8.2)", ex);
                }
            }
        }
        finally
        {
            if (buffer is not null)
            {
                ArrayPool<char>.Shared.Return(buffer);
            }
        }
    }

    /// <summary>
    /// Converts a node, for example a <see cref="JsonObject"/> built in code, to an element.
    /// </summary>
    /// <returns>the element, a JSON <c>null</c> for a <see langword="null"/> node</returns>
    public static JsonElement ToElement(JsonNode? node)
    {
        if (node is null)
        {
            return Parse("null");
        }
        ArrayBufferWriter<byte> buffer = new();
        using (Utf8JsonWriter writer = new(buffer))
        {
            node.WriteTo(writer);
        }
        return Parse(buffer.WrittenMemory);
    }

    /// <summary>
    /// Whether the element is a JSON object without members.
    /// </summary>
    public static bool IsEmptyObject(this JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.Object)
        {
            return false;
        }
        using JsonElement.ObjectEnumerator members = element.EnumerateObject();
        return !members.MoveNext();
    }

    /// <summary>
    /// Whether the element is a JSON object with at least one member.
    /// </summary>
    public static bool IsNonEmptyObject(this JsonElement element)
    {
        return element.ValueKind == JsonValueKind.Object && !element.IsEmptyObject();
    }

    /// <summary>
    /// Reads a member of a JSON object.
    /// </summary>
    /// <returns>
    /// the member, <see langword="null"/> if the element is not an object or has no such member
    /// </returns>
    public static JsonElement? Member(this JsonElement element, string name)
    {
        return (element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out JsonElement member))
            ? member : null;
    }

    /// <summary>
    /// Reads a member of a JSON object as text, whatever its type: a string as is, a number or
    /// boolean as written, an object or array as its JSON text.
    /// </summary>
    /// <returns>
    /// the text, <see langword="null"/> if the element is not an object, has no such member or the
    /// member is JSON <c>null</c>
    /// </returns>
    public static string? TextMember(this JsonElement element, string name)
    {
        JsonElement? member = element.Member(name);
        return member?.ValueKind switch
        {
            null or JsonValueKind.Null or JsonValueKind.Undefined => null,
            JsonValueKind.String => member.Value.GetString(),
            _ => member.Value.GetRawText(),
        };
    }

    /// <summary>
    /// Reads an array member of a JSON object, keeping its string elements.
    /// </summary>
    /// <returns>the strings, empty if the member is absent or not an array</returns>
    public static IReadOnlyList<string> StringArrayMember(this JsonElement element, string name)
    {
        if (element.Member(name) is not { ValueKind: JsonValueKind.Array } array)
        {
            return [];
        }
        List<string> values = [];
        foreach (JsonElement item in array.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String)
            {
                values.Add(item.GetString()!);
            }
        }
        return values.AsReadOnly();
    }

    /// <summary>
    /// Reads a string member of a JSON object.
    /// </summary>
    /// <returns>
    /// the value, <see langword="null"/> if the element is not an object, has no such member or
    /// the member is not a non-empty string
    /// </returns>
    public static string? StringMember(this JsonElement element, string name)
    {
        JsonElement? member = element.Member(name);
        if (member is not { ValueKind: JsonValueKind.String })
        {
            return null;
        }
        string? value = member.Value.GetString();
        return string.IsNullOrWhiteSpace(value) ? null : value;
    }
}
