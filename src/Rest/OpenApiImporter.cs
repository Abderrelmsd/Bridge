using System.Text.Json;
using System.Text.Json.Nodes;

namespace Bridge.Rest;

/// <summary>Imports an OpenAPI 3.x / Swagger 2.0 document (JSON) into a <see cref="ConnectorSchema"/> whose operations are directly executable.</summary>
internal static class OpenApiImporter
{
    private static readonly string[] Methods = ["get", "post", "put", "patch", "delete", "head", "options"];

    public static ConnectorSchema Import(string json)
    {
        JsonObject doc;
        try { doc = JsonNode.Parse(json, documentOptions: new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip })?.AsObject() ?? throw new ConnectorException("OpenAPI document is empty."); }
        catch (JsonException ex) { throw new ConnectorException("OpenAPI document must be valid JSON (YAML is not supported in v0.1): " + ex.Message, ex); }
        if (doc["openapi"] is null && doc["swagger"] is null) throw new ConnectorException("Not an OpenAPI/Swagger document.");

        var types = new Dictionary<string, TypeSchema>();
        var schemas = doc["components"]?["schemas"]?.AsObject() ?? doc["definitions"]?.AsObject() ?? [];
        foreach (var (name, node) in schemas)
            if (node is JsonObject s) types[name] = new TypeSchema(name, Fields(doc, s));

        var ops = new List<OperationSchema>();
        foreach (var (path, item) in doc["paths"]?.AsObject() ?? [])
        {
            if (item is not JsonObject pathItem) continue;
            var shared = pathItem["parameters"]?.AsArray() ?? [];
            foreach (var method in Methods)
            {
                if (pathItem[method] is not JsonObject op) continue;
                var name = op["operationId"]?.GetValue<string>() ?? $"{method}_{Sanitize(path)}";
                var inputs = new List<FieldSchema>();
                var query = new List<string>();

                foreach (var p in shared.Concat(op["parameters"]?.AsArray() ?? []).Select(p => Resolve(doc, p) as JsonObject).OfType<JsonObject>())
                {
                    var pname = p["name"]?.GetValue<string>(); var where = p["in"]?.GetValue<string>();
                    if (pname is null || where is "header" or "cookie") continue;
                    var schema = Resolve(doc, p["schema"]) as JsonObject ?? p;
                    inputs.Add(Field(doc, pname, schema, where == "path" || p["required"]?.GetValue<bool>() == true, p["description"]?.GetValue<string>()));
                    if (where == "query") query.Add(pname);
                }

                var bodySchema = Resolve(doc, op["requestBody"]?["content"]?["application/json"]?["schema"]) as JsonObject;
                string? bodyArg = null;
                if (bodySchema is not null)
                {
                    var props = Fields(doc, bodySchema);
                    if (props.Count > 0) inputs.AddRange(props);
                    else { bodyArg = "body"; inputs.Add(new FieldSchema("body", "object", true)); }
                }

                var output = OutputType(doc, op);
                var binding = new ConnectorOperation(name, op["summary"]?.GetValue<string>(), Rest: new RestBinding(method.ToUpperInvariant(), path, query, bodyArg));
                ops.Add(new OperationSchema(name, op["summary"]?.GetValue<string>() ?? op["description"]?.GetValue<string>(), inputs, output, binding, method is not ("get" or "head" or "options")));
            }
        }
        return new ConnectorSchema(ConnectorProtocol.Rest, ops, types);
    }

    private static string? OutputType(JsonObject doc, JsonObject op)
    {
        foreach (var (code, r) in op["responses"]?.AsObject() ?? [])
        {
            if (!code.StartsWith('2') || Resolve(doc, r) is not JsonObject resp) continue;
            var schema = resp["content"]?["application/json"]?["schema"] ?? resp["schema"];
            var reference = schema?["$ref"]?.GetValue<string>() ?? schema?["items"]?["$ref"]?.GetValue<string>();
            if (reference is not null) return reference.Split('/').Last();
            if (schema is JsonObject s) return Map(s["type"]?.GetValue<string>(), s["format"]?.GetValue<string>());
        }
        return null;
    }

    private static List<FieldSchema> Fields(JsonObject doc, JsonObject schema)
    {
        var fields = new List<FieldSchema>();
        var required = schema["required"]?.AsArray().Select(x => x?.GetValue<string>()).ToHashSet() ?? [];
        foreach (var part in (schema["allOf"]?.AsArray() ?? []).Select(p => Resolve(doc, p)).OfType<JsonObject>())
            fields.AddRange(Fields(doc, part));
        foreach (var (name, node) in schema["properties"]?.AsObject() ?? [])
            if (node is JsonObject p) fields.Add(Field(doc, name, p, required.Contains(name), p["description"]?.GetValue<string>()));
        return fields;
    }

    private static FieldSchema Field(JsonObject doc, string name, JsonObject schema, bool required, string? description)
    {
        var repeated = schema["type"]?.GetValue<string>() == "array";
        var inner = repeated ? schema["items"] as JsonObject ?? [] : schema;
        var reference = inner["$ref"]?.GetValue<string>();
        var type = reference is not null ? reference.Split('/').Last() : Map(inner["type"]?.GetValue<string>(), inner["format"]?.GetValue<string>());
        return new FieldSchema(name, type, required, repeated, description, NativeType: inner["format"]?.GetValue<string>() ?? inner["type"]?.GetValue<string>());
    }

    private static string Map(string? type, string? format) => type switch
    {
        "string" when format is "byte" or "binary" => "bytes",
        "string" => "string",
        "integer" => "integer",
        "number" => "number",
        "boolean" => "boolean",
        _ => "object",
    };

    private static JsonNode? Resolve(JsonObject doc, JsonNode? node)
    {
        for (var i = 0; i < 16 && node?["$ref"]?.GetValue<string>() is { } r && r.StartsWith("#/"); i++)
        {
            JsonNode? cur = doc;
            foreach (var seg in r[2..].Split('/')) cur = cur?[seg.Replace("~1", "/").Replace("~0", "~")];
            node = cur;
        }
        return node;
    }

    private static string Sanitize(string path) => System.Text.RegularExpressions.Regex.Replace(string.Concat(path.Select(ch => char.IsLetterOrDigit(ch) ? ch : '_')), "_+", "_").Trim('_');
}
