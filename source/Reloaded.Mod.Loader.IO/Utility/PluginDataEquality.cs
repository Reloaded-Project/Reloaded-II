namespace Reloaded.Mod.Loader.IO.Utility;

/// <summary>
/// Compares <c>PluginData</c> dictionaries by value.
/// Values read from JSON are <see cref="JsonElement"/>s, which compare by reference, so without this
/// two reads of the same unchanged config file would never be equal.
/// </summary>
internal static class PluginDataEquality
{
    public static bool Equals(Dictionary<string, object> left, Dictionary<string, object> right)
    {
        if (ReferenceEquals(left, right)) return true;
        if (left == null || right == null || left.Count != right.Count) return false;
        // JSON property names are ordinal even if a plugin supplied a different dictionary comparer.
        if (right.Comparer != EqualityComparer<string>.Default && right.Comparer != StringComparer.Ordinal)
            right = new Dictionary<string, object>(right, StringComparer.Ordinal);
        foreach (var pair in left)
            if (!right.TryGetValue(pair.Key, out var value) || !ValueEquals(pair.Value, value)) return false;
        return true;
    }

    private static bool ValueEquals(object left, object right)
    {
        if (ReferenceEquals(left, right)) return true;
        if (left == null || right == null) return false;
        if (left is JsonElement first && right is JsonElement second) return JsonEquals(first, second);
        // Values set at runtime by plugins use their own Equals; we don't serialize them to compare.
        return object.Equals(left, right);
    }

    private static bool JsonEquals(JsonElement left, JsonElement right)
    {
        if (left.ValueKind != right.ValueKind) return false;
        switch (left.ValueKind)
        {
            case JsonValueKind.Object:
                // Index the right side once; looking up each name with TryGetProperty would scan it every time.
                // Treat duplicate property names as a change rather than guessing which one wins.
                var others = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
                foreach (var property in right.EnumerateObject())
                    if (!others.TryAdd(property.Name, property.Value)) return false;
                foreach (var property in left.EnumerateObject())
                {
                    if (!others.Remove(property.Name, out var value) || !JsonEquals(property.Value, value)) return false;
                }
                return others.Count == 0;
            case JsonValueKind.Array:
                if (left.GetArrayLength() != right.GetArrayLength()) return false;
                var other = right.EnumerateArray();
                foreach (var value in left.EnumerateArray())
                    if (!other.MoveNext() || !JsonEquals(value, other.Current)) return false;
                return true;
            case JsonValueKind.String:
                return string.Equals(left.GetString(), right.GetString(), StringComparison.Ordinal);
            case JsonValueKind.Number:
                // Compare the raw text so large or high-precision numbers aren't rounded.
                return string.Equals(left.GetRawText(), right.GetRawText(), StringComparison.Ordinal);
            default:
                return true; // matching true/false/null/undefined kinds
        }
    }
}
