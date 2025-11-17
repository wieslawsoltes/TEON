// TeonJson.cs
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Teon
{
    public static class TeonJson
    {
        public static JsonDocument ConvertToJsonDocument(TeonNode node)
        {
            var n = ToJsonNode(node);
            return JsonDocument.Parse(n.ToJsonString(new JsonSerializerOptions { WriteIndented = false }));
        }

        public static JsonNode ToJsonNode(TeonNode node)
        {
            return node.Type switch
            {
                TeonNodeType.Object => ObjectToJson((TeonObject)node),
                TeonNodeType.Array => ArrayToJson((TeonArray)node),
                TeonNodeType.String => JsonValue.Create(((TeonString)node).Value)!,
                TeonNodeType.Number => ((TeonNumber)node).IsInteger
                    ? JsonValue.Create(((TeonNumber)node).Int64)!
                    : JsonValue.Create(((TeonNumber)node).Double)!,
                TeonNodeType.Boolean => JsonValue.Create(((TeonBoolean)node).Value)!,
                TeonNodeType.Null => JsonValue.Create((string?)null)!,
                _ => JsonValue.Create((string?)null)!
            };
        }

        private static JsonObject ObjectToJson(TeonObject o)
        {
            var jo = new JsonObject();
            foreach (var (k, v) in o) jo[k] = ToJsonNode(v);
            return jo;
        }

        private static JsonArray ArrayToJson(TeonArray a)
        {
            var ja = new JsonArray();
            foreach (var v in a) ja.Add(ToJsonNode(v));
            return ja;
        }

        public static TeonNode ConvertFromJsonDocument(JsonDocument doc) => FromJsonElement(doc.RootElement);

        private static TeonNode FromJsonElement(JsonElement e)
        {
            return e.ValueKind switch
            {
                JsonValueKind.Object => FromObject(e),
                JsonValueKind.Array => FromArray(e),
                JsonValueKind.String => new TeonString(e.GetString()!),
                JsonValueKind.Number => e.TryGetInt64(out var l) ? new TeonNumber(l) : new TeonNumber(e.GetDouble()),
                JsonValueKind.True => TeonBoolean.True,
                JsonValueKind.False => TeonBoolean.False,
                JsonValueKind.Null or JsonValueKind.Undefined => TeonNull.Instance,
                _ => TeonNull.Instance
            };
        }

        private static TeonNode FromObject(JsonElement e)
        {
            var o = new TeonObject();
            foreach (var p in e.EnumerateObject())
                o.Add(p.Name, FromJsonElement(p.Value));
            return o;
        }

        private static TeonNode FromArray(JsonElement e)
        {
            var a = new TeonArray();
            foreach (var it in e.EnumerateArray())
                a.Add(FromJsonElement(it));
            return a;
        }
    }
}
