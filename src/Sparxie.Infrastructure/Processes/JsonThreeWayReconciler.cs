using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Sparxie.Infrastructure.Processes;

/// <summary>
/// JSON 打包型注册表值的三方比对（before / after / live），参考 Foundation Sunshine 的 <c>restore_value</c>：
/// 仅还原运行期间未改动的字段或数组项，支持嵌套 JSON 字符串与按 <c>entryType</c> / <c>key</c> 标识的对象数组。
/// </summary>
internal static class JsonThreeWayReconciler
{
    private static readonly string[] IdentityKeys = ["entryType", "key"];

    private static readonly JsonSerializerOptions CompactJson = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    public static bool TryReconcileText(string beforeText, string afterText, string liveText, out string reconciledText, out bool changed)
    {
        reconciledText = liveText;
        changed = false;

        var before = TryParseContainer(beforeText);
        var after = TryParseContainer(afterText);
        var live = TryParseContainer(liveText);
        if (before is null || after is null || live is null)
        {
            return false;
        }

        var merged = Reconcile(before, after, live);
        if (JsonNode.DeepEquals(merged, live))
        {
            return true;
        }

        reconciledText = merged?.ToJsonString(CompactJson) ?? liveText;
        changed = true;
        return true;
    }

    public static JsonNode? Reconcile(JsonNode? before, JsonNode? after, JsonNode? live)
    {
        if (JsonNode.DeepEquals(before, after))
        {
            return live?.DeepClone();
        }

        if (JsonNode.DeepEquals(live, after))
        {
            return before?.DeepClone();
        }

        if (before is JsonValue bv && after is JsonValue av && live is JsonValue lv
            && bv.TryGetValue<string>(out var bs) && av.TryGetValue<string>(out var aStr) && lv.TryGetValue<string>(out var ls))
        {
            var bJson = TryParseContainer(bs);
            var aJson = TryParseContainer(aStr);
            var lJson = TryParseContainer(ls);
            if (bJson is not null && aJson is not null && lJson is not null)
            {
                return JsonValue.Create(Reconcile(bJson, aJson, lJson)?.ToJsonString(CompactJson) ?? ls);
            }

            return live.DeepClone();
        }

        if (before is JsonObject bObj && after is JsonObject aObj && live is JsonObject lObj)
        {
            return ReconcileObject(bObj, aObj, lObj);
        }

        if (before is JsonArray bArr && after is JsonArray aArr && live is JsonArray lArr)
        {
            return ReconcileArray(bArr, aArr, lArr);
        }

        return live?.DeepClone();
    }

    private static JsonObject ReconcileObject(JsonObject before, JsonObject after, JsonObject live)
    {
        var result = live.DeepClone().AsObject();
        foreach (var key in before.Select(kv => kv.Key).Union(after.Select(kv => kv.Key), StringComparer.Ordinal))
        {
            if (!after.TryGetPropertyValue(key, out var aVal))
            {
                continue;
            }

            var hasBefore = before.TryGetPropertyValue(key, out var bVal);
            var hasLive = live.TryGetPropertyValue(key, out var lVal);
            if (!hasBefore)
            {
                // 启动时新增的字段：仅在游戏未改动时删除
                if (hasLive && JsonNode.DeepEquals(lVal, aVal))
                {
                    result.Remove(key);
                }

                continue;
            }

            if (hasLive)
            {
                result[key] = Reconcile(bVal, aVal, lVal);
            }
        }

        return result;
    }

    private static JsonArray ReconcileArray(JsonArray before, JsonArray after, JsonArray live)
    {
        var idKey = FindIdentityKey(before.Count > 0 ? before : after);
        if (idKey is null || !HasIdentityKey(after, idKey) || (live.Count > 0 && !HasIdentityKey(live, idKey)))
        {
            return live.DeepClone().AsArray();
        }

        var result = live.DeepClone().AsArray();
        var ids = new List<JsonNode?>();
        foreach (var array in new[] { before, after })
        {
            foreach (var item in array)
            {
                if (item is JsonObject obj && obj.TryGetPropertyValue(idKey, out var id)
                    && !ids.Any(existing => JsonNode.DeepEquals(existing, id)))
                {
                    ids.Add(id);
                }
            }
        }

        foreach (var id in ids)
        {
            var aIdx = IndexOfId(after, idKey, id);
            if (aIdx < 0)
            {
                continue;
            }

            var bIdx = IndexOfId(before, idKey, id);
            var lIdx = IndexOfId(live, idKey, id);
            var rIdx = IndexOfId(result, idKey, id);
            if (bIdx < 0)
            {
                if (lIdx >= 0 && rIdx >= 0 && JsonNode.DeepEquals(live[lIdx], after[aIdx]))
                {
                    result.RemoveAt(rIdx);
                }

                continue;
            }

            if (lIdx >= 0 && rIdx >= 0)
            {
                result[rIdx] = Reconcile(before[bIdx], after[aIdx], live[lIdx]);
            }
        }

        return result;
    }

    private static JsonNode? TryParseContainer(string? text)
    {
        var trimmed = text?.Trim();
        if (trimmed is null || trimmed.Length < 2 || (trimmed[0] != '{' && trimmed[0] != '['))
        {
            return null;
        }

        try
        {
            var node = JsonNode.Parse(trimmed);
            return node is JsonObject or JsonArray ? node : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? FindIdentityKey(JsonArray array) =>
        IdentityKeys.FirstOrDefault(key => HasIdentityKey(array, key));

    private static bool HasIdentityKey(JsonArray array, string key) =>
        array.Count > 0 && array.All(item => item is JsonObject obj && obj.ContainsKey(key));

    private static int IndexOfId(JsonArray array, string idKey, JsonNode? id)
    {
        for (var i = 0; i < array.Count; i++)
        {
            if (array[i] is JsonObject obj && obj.TryGetPropertyValue(idKey, out var candidate) && JsonNode.DeepEquals(candidate, id))
            {
                return i;
            }
        }

        return -1;
    }
}
