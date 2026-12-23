using System.Globalization;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Rewind.Core.Settings;

internal static class RegistryJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        Converters = { new ExactText() },
        // The default writes every "+" in base64 as six characters.
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        RespectNullableAnnotations = true,
        RespectRequiredConstructorParameters = true,
    };

    /// <summary>
    /// Registry names may hold half characters that JSON can't. Those are written as a marker and four hex digits,
    /// because a name that changes on the way would make undo delete the real one.
    /// </summary>
    private sealed class ExactText : JsonConverter<string>
    {
        private const char Marker = '\ufdd0';

        public override string Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
        {
            var text = reader.GetString() ?? throw new JsonException("Text is missing.");
            if (!text.Contains(Marker)) return text;
            var result = new StringBuilder(text.Length);
            for (var i = 0; i < text.Length; i++)
            {
                if (text[i] != Marker) { result.Append(text[i]); continue; }
                if (i + 4 >= text.Length || !ushort.TryParse(text.AsSpan(i + 1, 4), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var code))
                    throw new JsonException("Damaged name.");
                result.Append((char)code);
                i += 4;
            }
            return result.ToString();
        }

        public override void Write(Utf8JsonWriter writer, string value, JsonSerializerOptions options)
        {
            if (!value.AsSpan().ContainsAnyInRange('\ud800', '\udfff') && !value.Contains(Marker))
            {
                writer.WriteStringValue(value);
                return;
            }
            var result = new StringBuilder(value.Length + 8);
            for (var i = 0; i < value.Length; i++)
            {
                if (i + 1 < value.Length && char.IsSurrogatePair(value[i], value[i + 1])) result.Append(value[i]).Append(value[++i]);
                else if (char.IsSurrogate(value[i]) || value[i] == Marker) result.Append(Marker).Append(((int)value[i]).ToString("X4", CultureInfo.InvariantCulture));
                else result.Append(value[i]);
            }
            writer.WriteStringValue(result.ToString());
        }
    }
}
