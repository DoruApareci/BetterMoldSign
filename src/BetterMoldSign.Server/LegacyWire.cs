using System.IO;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Xml;
using System.Text;
using BetterMoldSign.Core;

namespace BetterMoldSign.Server;

public static class LegacyWire
{
    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web) { MaxDepth = 32 };

    public static async Task<T> Read<T>(HttpRequest request, CancellationToken token) where T : class
    {
        string contentType = request.ContentType?.Split(';')[0].Trim().ToLowerInvariant() ?? "";
        if (contentType == "application/json")
            return await JsonSerializer.DeserializeAsync<T>(request.Body, Json, token) ?? throw new ArgumentException("Request body is required.");
        if (contentType is not ("application/xml" or "text/xml")) throw new BadHttpRequestException("Use application/json or application/xml.", 415);
        var settings = new XmlReaderSettings { Async = true, DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = ServerOptions.MaximumRequestBytes };
        using var reader = XmlReader.Create(request.Body, settings);
        await reader.MoveToContentAsync();
        var root = await ReadElement(reader, 0, token);
        if (root is not JsonObject) throw new ArgumentException("XML root object is required.");
        if (await reader.MoveToContentAsync() != XmlNodeType.None) throw new ArgumentException("Unexpected XML content.");
        return root.Deserialize<T>(Json) ?? throw new ArgumentException("Request body is required.");
    }

    private static async Task<JsonNode> ReadElement(XmlReader reader, int depth, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        if (depth > 32) throw new ArgumentException("XML exceeds maximum depth.");
        string name = reader.LocalName;
        if (reader.IsEmptyElement) { await reader.ReadAsync(); return JsonValue.Create("")!; }
        var result = new JsonObject();
        var text = new StringBuilder();
        await reader.ReadAsync();
        while (reader.NodeType != XmlNodeType.EndElement)
        {
            token.ThrowIfCancellationRequested();
            if (reader.EOF) throw new XmlException("Incomplete XML.");
            if (reader.NodeType == XmlNodeType.Element)
            {
                string childName = reader.LocalName;
                if (result.ContainsKey(childName)) throw new ArgumentException("Duplicate XML field.");
                result[childName] = await ReadElement(reader, depth + 1, token);
            }
            else
            {
                if (reader.NodeType is XmlNodeType.Text or XmlNodeType.CDATA or XmlNodeType.SignificantWhitespace) text.Append(reader.Value);
                await reader.ReadAsync();
            }
        }
        await reader.ReadAsync();
        if (result.Count > 0)
        {
            if (!string.IsNullOrWhiteSpace(text.ToString())) throw new ArgumentException("Mixed XML content is not supported.");
            return result;
        }
        string value = text.ToString();
        if (name is "authority" or "trusted" or "privateKeyPresent") return JsonValue.Create(XmlConvert.ToBoolean(value))!;
        if (name == "verified") return JsonValue.Create(XmlConvert.ToInt32(value))!;
        return JsonValue.Create(value)!;
    }

    public static IResult Result(HttpRequest request, object value, string rootName)
    {
        if (request.GetTypedHeaders().Accept?.Any(a => a.MediaType.Value is "application/xml" or "text/xml") != true)
            return Results.Json(value, Json);
        using var stream = new MemoryStream();
        using (var writer = XmlWriter.Create(stream, new XmlWriterSettings { Encoding = new System.Text.UTF8Encoding(false), CloseOutput = false }))
        {
            writer.WriteStartElement(rootName);
            WriteObject(writer, JsonSerializer.SerializeToElement(value, Json));
            writer.WriteEndElement();
        }
        return Results.Bytes(stream.ToArray(), "application/xml; charset=utf-8");
    }

    private static void WriteObject(XmlWriter writer, JsonElement element)
    {
        foreach (var property in element.EnumerateObject())
        {
            if (property.Value.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in property.Value.EnumerateArray())
                {
                    writer.WriteStartElement(property.Name);
                    if (item.ValueKind == JsonValueKind.Object) WriteObject(writer, item); else writer.WriteString(item.ToString());
                    writer.WriteEndElement();
                }
            }
            else
            {
                writer.WriteStartElement(property.Name);
                if (property.Value.ValueKind == JsonValueKind.Object) WriteObject(writer, property.Value);
                else if (property.Value.ValueKind == JsonValueKind.String) writer.WriteString(property.Value.GetString());
                else if (property.Value.ValueKind != JsonValueKind.Null) writer.WriteString(property.Value.GetRawText());
                writer.WriteEndElement();
            }
        }
    }
}
