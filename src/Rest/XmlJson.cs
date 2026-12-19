using System.Text.Json.Nodes;
using System.Xml;
using System.Xml.Linq;

namespace Bridge.Rest;

/// <summary>
/// XML responses as JSON, so connectors treat them like any other result: an element becomes an object keyed by its children's local
/// names (namespaces dropped), repeated children become an array, attributes are <c>@name</c>, and text is the value itself for a leaf
/// without attributes, else <c>#text</c>. DTDs are refused.
/// </summary>
public static class XmlJson
{
    public static JsonNode? Parse(string xml)
    {
        var settings = new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null };
        using var reader = XmlReader.Create(new StringReader(xml), settings);
        var root = XDocument.Load(reader).Root;
        return root is null ? null : new JsonObject { [root.Name.LocalName] = Convert(root) };
    }

    public static bool LooksLikeXml(string? mediaType, string text) =>
        mediaType?.Contains("xml", StringComparison.OrdinalIgnoreCase) == true || text.TrimStart().StartsWith('<');

    private static JsonNode? Convert(XElement element)
    {
        var attributes = element.Attributes().Where(a => !a.IsNamespaceDeclaration).ToList();
        var children = element.Elements().ToList();
        if (attributes.Count == 0 && children.Count == 0) return element.IsEmpty ? null : JsonValue.Create(element.Value);

        var obj = new JsonObject();
        foreach (var attribute in attributes) obj["@" + attribute.Name.LocalName] = attribute.Value;
        foreach (var group in children.GroupBy(c => c.Name.LocalName))
        {
            var items = group.ToList();
            obj[group.Key] = items.Count == 1 ? Convert(items[0]) : new JsonArray([.. items.Select(Convert)]);
        }

        var text = string.Concat(element.Nodes().OfType<XText>().Select(t => t.Value)).Trim();
        if (text.Length > 0) obj["#text"] = text;
        return obj;
    }
}
