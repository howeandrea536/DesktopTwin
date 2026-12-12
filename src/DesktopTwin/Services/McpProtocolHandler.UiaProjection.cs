using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json.Nodes;

namespace DesktopTwin.Services;

internal sealed partial class McpProtocolHandler
{
    private static JsonObject ApplyUiaQuery(
        JsonObject uia,
        string query,
        out int matched)
    {
        matched = 0;
        if (uia["nodes"] is not JsonArray nodes || nodes.Count == 0)
        {
            return uia;
        }

        var include = new HashSet<int>();
        var stack = new List<int>();
        for (var index = 0; index < nodes.Count; index++)
        {
            if (nodes[index] is not JsonObject node)
            {
                continue;
            }

            var depth = (int)(ReadInteger(node["depth"]) ?? 0);
            if (depth < 0)
            {
                continue;
            }

            // 正常输出是从 0 开始、无跳级的先序深度；遇到异常深度时夹到当前
            // 栈深度，避免索引越界把整次观察变成内部错误。
            if (depth > stack.Count)
            {
                depth = stack.Count;
            }

            while (stack.Count > depth)
            {
                stack.RemoveAt(stack.Count - 1);
            }

            if (stack.Count == depth)
            {
                stack.Add(index);
            }
            else
            {
                stack[depth] = index;
            }

            if (!MatchesUiaQuery(node, query))
            {
                continue;
            }

            matched++;
            for (var level = 0; level < stack.Count; level++)
            {
                include.Add(stack[level]);
            }
        }

        var filtered = new JsonArray();
        for (var index = 0; index < nodes.Count; index++)
        {
            if (include.Contains(index) && nodes[index] is { } node)
            {
                filtered.Add(node.DeepClone());
            }
        }

        var result = new JsonObject();
        foreach (var pair in uia)
        {
            if (pair.Key is not ("nodes" or "count"))
            {
                result[pair.Key] = pair.Value?.DeepClone();
            }
        }

        result["nodes"] = filtered;
        result["count"] = filtered.Count;
        result["totalCount"] = nodes.Count;
        result["query"] = query;
        result["matched"] = matched;
        result["filtered"] = true;
        return result;
    }

    private static bool MatchesUiaQuery(JsonObject node, string query)
    {
        foreach (var key in new[]
                 {
                     "name", "automationId", "className", "controlType", "localizedControlType"
                 })
        {
            var value = ReadNullableString(node[key]);
            if (!string.IsNullOrEmpty(value)
                && value.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0)
            {
                return true;
            }
        }

        return false;
    }

    private static JsonObject ApplyUiaCollapse(
        JsonObject uia,
        int threshold,
        out int collapsedSiblings)
    {
        collapsedSiblings = 0;
        if (uia["nodes"] is not JsonArray nodes || nodes.Count == 0)
        {
            return uia;
        }

        var depths = new int[nodes.Count];
        var parents = new int[nodes.Count];
        var stack = new List<int>();
        for (var index = 0; index < nodes.Count; index++)
        {
            if (nodes[index] is not JsonObject node)
            {
                depths[index] = -1;
                parents[index] = -1;
                continue;
            }

            var depth = (int)(ReadInteger(node["depth"]) ?? 0);
            depths[index] = depth;
            while (stack.Count > depth)
            {
                stack.RemoveAt(stack.Count - 1);
            }

            parents[index] = depth > 0 && stack.Count > 0
                ? stack[stack.Count - 1]
                : -1;
            if (stack.Count == depth)
            {
                stack.Add(index);
            }
            else
            {
                stack[depth] = index;
            }
        }

        var groups = new Dictionary<int, Dictionary<string, List<int>>>();
        for (var index = 0; index < nodes.Count; index++)
        {
            if (nodes[index] is not JsonObject node || depths[index] < 0)
            {
                continue;
            }

            var controlType = ReadNullableString(node["controlType"]) ?? string.Empty;
            if (controlType.Length == 0)
            {
                continue;
            }

            var parent = parents[index];
            if (!groups.TryGetValue(parent, out var byType))
            {
                byType = new Dictionary<string, List<int>>(StringComparer.Ordinal);
                groups[parent] = byType;
            }

            if (!byType.TryGetValue(controlType, out var siblings))
            {
                siblings = new List<int>();
                byType[controlType] = siblings;
            }

            siblings.Add(index);
        }

        var drop = new HashSet<int>();
        var collapsedByParent = new Dictionary<int, List<JsonObject>>();
        foreach (var parentPair in groups)
        {
            foreach (var typePair in parentPair.Value)
            {
                var siblings = typePair.Value;
                if (siblings.Count <= threshold)
                {
                    continue;
                }

                for (var position = threshold; position < siblings.Count; position++)
                {
                    var droppedIndex = siblings[position];
                    var droppedDepth = depths[droppedIndex];
                    drop.Add(droppedIndex);
                    for (var next = droppedIndex + 1; next < nodes.Count; next++)
                    {
                        if (depths[next] <= droppedDepth)
                        {
                            break;
                        }

                        if (depths[next] > droppedDepth)
                        {
                            drop.Add(next);
                        }
                    }
                }

                collapsedSiblings += siblings.Count - threshold;
                if (!collapsedByParent.TryGetValue(parentPair.Key, out var entries))
                {
                    entries = new List<JsonObject>();
                    collapsedByParent[parentPair.Key] = entries;
                }

                entries.Add(new JsonObject
                {
                    ["controlType"] = typePair.Key,
                    ["total"] = siblings.Count,
                    ["kept"] = threshold
                });
            }
        }

        if (drop.Count == 0)
        {
            return uia;
        }

        var kept = new JsonArray();
        for (var index = 0; index < nodes.Count; index++)
        {
            if (drop.Contains(index) || nodes[index] is not { } node)
            {
                continue;
            }

            var clone = node.DeepClone();
            if (collapsedByParent.TryGetValue(index, out var entries))
            {
                clone["collapsed"] = new JsonArray(entries
                    .Select(entry => (JsonNode)entry.DeepClone())
                    .ToArray());
            }

            kept.Add(clone);
        }

        var result = new JsonObject();
        foreach (var pair in uia)
        {
            if (pair.Key is not ("nodes" or "count"))
            {
                result[pair.Key] = pair.Value?.DeepClone();
            }
        }

        result["nodes"] = kept;
        result["count"] = kept.Count;
        result["totalCount"] = nodes.Count;
        result["collapsedSiblings"] = collapsedSiblings;
        result["collapseThreshold"] = threshold;
        if (collapsedByParent.TryGetValue(-1, out var rootEntries))
        {
            result["collapsed"] = new JsonArray(rootEntries
                .Select(entry => (JsonNode)entry.DeepClone())
                .ToArray());
        }

        return result;
    }
}
