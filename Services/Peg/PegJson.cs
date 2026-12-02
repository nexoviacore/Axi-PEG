using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;
using System.Text.Json;

namespace AxPeg.Services.Peg
{
    /// <summary>
    /// Delphi TJSONObject as the PEG units use it: pairs keep their insertion order,
    /// AddPair never replaces an existing name (duplicates are allowed), and ToString
    /// writes compact JSON. The exact escaping of the legacy RTL version still needs
    /// parity verification; quotes, backslashes and control characters are escaped here.
    /// </summary>
    public sealed class PegJsonObject
    {
        private readonly List<(string Name, string RawValue)> _pairs = new();

        public int Count => _pairs.Count;

        public bool Contains(string name) => _pairs.Exists(pair => pair.Name == name);

        public PegJsonObject Add(string name, string value)
        {
            _pairs.Add((name, Quote(value)));
            return this;
        }

        public PegJsonObject Add(string name, PegJsonObject value)
        {
            _pairs.Add((name, value.ToString()));
            return this;
        }

        /// <summary>Adds an already serialized JSON value.</summary>
        public PegJsonObject AddRaw(string name, string rawJson)
        {
            _pairs.Add((name, rawJson));
            return this;
        }

        public override string ToString()
        {
            var builder = new StringBuilder("{");
            for (int i = 0; i < _pairs.Count; i++)
            {
                if (i > 0)
                {
                    builder.Append(',');
                }

                builder.Append(Quote(_pairs[i].Name)).Append(':').Append(_pairs[i].RawValue);
            }

            return builder.Append('}').ToString();
        }

        /// <summary>
        /// TJSONObject.ParseJSONValue(text) as TJSONObject, re-serialized the way ToString
        /// writes it. Raises when the text is not a JSON object (the Pascal then failed on nil).
        /// </summary>
        public static string NormalizeObject(string json)
        {
            using JsonDocument document = JsonDocument.Parse(json, new JsonDocumentOptions { AllowTrailingCommas = false });
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                throw new FormatException("The data JSON is not a JSON object.");
            }

            var builder = new StringBuilder();
            Write(document.RootElement, builder);
            return builder.ToString();
        }

        public static string Quote(string value)
        {
            var builder = new StringBuilder("\"");
            foreach (char c in value ?? string.Empty)
            {
                switch (c)
                {
                    case '"': builder.Append("\\\""); break;
                    case '\\': builder.Append("\\\\"); break;
                    case '\b': builder.Append("\\b"); break;
                    case '\f': builder.Append("\\f"); break;
                    case '\n': builder.Append("\\n"); break;
                    case '\r': builder.Append("\\r"); break;
                    case '\t': builder.Append("\\t"); break;
                    default:
                        if (c < ' ')
                        {
                            builder.Append("\\u").Append(((int)c).ToString("x4", CultureInfo.InvariantCulture));
                        }
                        else
                        {
                            builder.Append(c);
                        }

                        break;
                }
            }

            return builder.Append('"').ToString();
        }

        private static void Write(JsonElement element, StringBuilder builder)
        {
            switch (element.ValueKind)
            {
                case JsonValueKind.Object:
                    builder.Append('{');
                    bool first = true;
                    foreach (JsonProperty property in element.EnumerateObject())
                    {
                        if (!first)
                        {
                            builder.Append(',');
                        }

                        first = false;
                        builder.Append(Quote(property.Name)).Append(':');
                        Write(property.Value, builder);
                    }

                    builder.Append('}');
                    break;
                case JsonValueKind.Array:
                    builder.Append('[');
                    bool firstItem = true;
                    foreach (JsonElement item in element.EnumerateArray())
                    {
                        if (!firstItem)
                        {
                            builder.Append(',');
                        }

                        firstItem = false;
                        Write(item, builder);
                    }

                    builder.Append(']');
                    break;
                case JsonValueKind.String:
                    builder.Append(Quote(element.GetString() ?? string.Empty));
                    break;
                default:
                    builder.Append(element.GetRawText());
                    break;
            }
        }
    }
}
