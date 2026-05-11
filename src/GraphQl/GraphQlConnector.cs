using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Wire;
using Wire.GraphQl;

namespace Bridge.GraphQl;

internal sealed class GraphQlConnector(IWireGraphQlClient client, AuthHeaderBuilder auth) : IConnectorProtocol
{
    public ConnectorProtocol Protocol => ConnectorProtocol.GraphQl;

    public async Task<ConnectorResult> ExecuteAsync(ConnectorDefinition c, ConnectorOperation op, JsonObject args, CancellationToken ct = default)
    {
        var b = op.GraphQl ?? throw new ConnectorException($"Operation '{op.Name}' has no GraphQL binding.");
        var headers = await auth.BuildAsync(c, ct).ConfigureAwait(false);
        var res = await client.ExecuteAsync<JsonNode>(new Uri(c.Endpoint), new GraphQlRequest(b.Document, args, b.OperationName), headers,
            new WireCallOptions { PolicyName = c.PolicyName }, ct).ConfigureAwait(false);

        return res.HasErrors
            ? new ConnectorResult(false, null, res.Data, string.Join("; ", res.Errors.Select(e => e.Message)))
            : new ConnectorResult(true, 200, res.Data);
    }

    public async Task<ConnectorSchema> DiscoverAsync(ConnectorDefinition c, SchemaSource? source = null, CancellationToken ct = default)
    {
        JsonNode? introspection;
        if (source?.Content is { } inline)
            introspection = JsonNode.Parse(inline)?["data"] ?? JsonNode.Parse(inline);
        else
        {
            var headers = await auth.BuildAsync(c, ct).ConfigureAwait(false);
            var res = await client.ExecuteAsync<JsonNode>(new Uri(c.Endpoint), new GraphQlRequest(IntrospectionImporter.Query, null, "IntrospectionQuery"), headers,
                new WireCallOptions { PolicyName = c.PolicyName, Idempotent = true }, ct).ConfigureAwait(false);
            introspection = res.EnsureNoErrors();
        }
        return IntrospectionImporter.Import(introspection ?? throw new ConnectorException("Introspection returned no data."));
    }
}

/// <summary>Turns an <c>__schema</c> introspection result into a <see cref="ConnectorSchema"/> with generated, runnable documents.</summary>
internal static class IntrospectionImporter
{
    public const string Query = """
        query IntrospectionQuery { __schema { queryType { name } mutationType { name }
          types { kind name description
            fields(includeDeprecated: true) { name description args { name description type { ...T } } type { ...T } }
            inputFields { name description type { ...T } }
            enumValues(includeDeprecated: true) { name } } } }
        fragment T on __Type { kind name ofType { kind name ofType { kind name ofType { kind name ofType { kind name } } } } }
        """;

    public static ConnectorSchema Import(JsonNode data)
    {
        var schema = data["__schema"] ?? throw new ConnectorException("Missing __schema in introspection result.");
        var byName = schema["types"]!.AsArray().Where(t => t is not null).ToDictionary(t => t!["name"]!.GetValue<string>(), t => t!);
        var types = new Dictionary<string, TypeSchema>();
        foreach (var (name, t) in byName)
        {
            if (name.StartsWith("__")) continue;
            var kind = t["kind"]!.GetValue<string>();
            if (kind is "OBJECT" or "INPUT_OBJECT" or "INTERFACE")
            {
                var isQueryRoot = name == schema["queryType"]?["name"]?.GetValue<string>() || name == schema["mutationType"]?["name"]?.GetValue<string>();
                if (isQueryRoot) continue;
                var fields = (t["fields"] ?? t["inputFields"])?.AsArray().Select(f => ToField(f!, f!["type"]!, null)).ToList() ?? [];
                types[name] = new TypeSchema(name, fields);
            }
            else if (kind == "ENUM")
                types[name] = new TypeSchema(name, [], t["enumValues"]?.AsArray().Select(v => v!["name"]!.GetValue<string>()).ToList());
        }

        var ops = new List<OperationSchema>();
        foreach (var (rootKey, keyword) in new[] { ("queryType", "query"), ("mutationType", "mutation") })
        {
            var rootName = schema[rootKey]?["name"]?.GetValue<string>();
            if (rootName is null || !byName.TryGetValue(rootName, out var root)) continue;
            foreach (var f in root["fields"]?.AsArray() ?? [])
            {
                var fname = f!["name"]!.GetValue<string>();
                var args = f["args"]!.AsArray().Select(a => ToField(a!, a!["type"]!, null)).ToList();
                var (outName, _, _) = Unwrap(f["type"]!);
                var doc = BuildDocument(keyword, fname, f["args"]!.AsArray(), outName, types);
                ops.Add(new OperationSchema(fname, f["description"]?.GetValue<string>(), args, outName,
                    new ConnectorOperation(fname, f["description"]?.GetValue<string>(), GraphQl: new GraphQlBinding(doc, fname)), keyword == "mutation"));
            }
        }
        return new ConnectorSchema(ConnectorProtocol.GraphQl, ops, types);
    }

    private static FieldSchema ToField(JsonNode node, JsonNode type, string? _)
    {
        var (name, required, repeated) = Unwrap(type);
        return new FieldSchema(node["name"]!.GetValue<string>(), MapScalar(name), required, repeated, node["description"]?.GetValue<string>(), NativeType: name);
    }

    /// <summary>Returns (named type, required (outer NON_NULL), isList).</summary>
    private static (string Name, bool Required, bool List) Unwrap(JsonNode type)
    {
        var required = type["kind"]!.GetValue<string>() == "NON_NULL";
        var cur = required ? type["ofType"]! : type;
        var list = false;
        while (cur["kind"]!.GetValue<string>() is "LIST" or "NON_NULL") { list |= cur["kind"]!.GetValue<string>() == "LIST"; cur = cur["ofType"]!; }
        return (cur["name"]!.GetValue<string>(), required, list);
    }

    private static string Print(JsonNode type) => type["kind"]!.GetValue<string>() switch
    {
        "NON_NULL" => Print(type["ofType"]!) + "!",
        "LIST" => "[" + Print(type["ofType"]!) + "]",
        _ => type["name"]!.GetValue<string>(),
    };

    private static string MapScalar(string n) => n switch
    {
        "String" or "ID" => "string", "Int" => "integer", "Float" => "number", "Boolean" => "boolean", _ => n,
    };

    private static string BuildDocument(string keyword, string field, JsonArray args, string outType, Dictionary<string, TypeSchema> types)
    {
        var sb = new StringBuilder(keyword).Append(' ').Append(char.ToUpperInvariant(field[0])).Append(field, 1, field.Length - 1);
        if (args.Count > 0) sb.Append('(').Append(string.Join(", ", args.Select(a => $"${a!["name"]}: {Print(a["type"]!)}"))).Append(')');
        sb.Append(" { ").Append(field);
        if (args.Count > 0) sb.Append('(').Append(string.Join(", ", args.Select(a => $"{a!["name"]}: ${a["name"]}"))).Append(')');
        if (types.TryGetValue(outType, out var t) && t.EnumValues is null)
        {
            var scalars = t.Fields.Where(f => !types.ContainsKey(f.Type)).Select(f => f.Name).ToList();
            sb.Append(" { ").Append(scalars.Count > 0 ? string.Join(' ', scalars) : "__typename").Append(" }");
        }
        return sb.Append(" }").ToString();
    }
}
