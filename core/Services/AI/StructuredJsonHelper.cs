using System.Text.Json;

namespace Pigeon_Uno.Core.Services.AI;

/// <summary>
/// Shared helper for normalizing LLM structured JSON output (stripping markdown fences and surrounding prose).
/// </summary>
internal static class StructuredJsonHelper
{
    public static string StripMarkdownCodeBlocks(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return text;
        }

        var trimmed = text.Trim();
        if (trimmed.StartsWith("```json", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed[7..];
        }
        else if (trimmed.StartsWith("```", StringComparison.Ordinal))
        {
            trimmed = trimmed[3..];
        }

        if (trimmed.EndsWith("```", StringComparison.Ordinal))
        {
            trimmed = trimmed[..^3];
        }

        return trimmed.Trim();
    }

    public static string NormalizeStructuredJson(string text)
    {
        var stripped = StripMarkdownCodeBlocks(text);
        if (string.IsNullOrWhiteSpace(stripped) || IsValidJson(stripped))
        {
            return stripped;
        }

        var objectStart = stripped.IndexOf('{');
        var objectEnd = stripped.LastIndexOf('}');
        if (objectStart >= 0 && objectEnd > objectStart)
        {
            var objectCandidate = stripped.Substring(objectStart, objectEnd - objectStart + 1);
            if (IsValidJson(objectCandidate))
            {
                return objectCandidate;
            }
        }

        var arrayStart = stripped.IndexOf('[');
        var arrayEnd = stripped.LastIndexOf(']');
        if (arrayStart >= 0 && arrayEnd > arrayStart)
        {
            var arrayCandidate = stripped.Substring(arrayStart, arrayEnd - arrayStart + 1);
            if (IsValidJson(arrayCandidate))
            {
                return arrayCandidate;
            }
        }

        return stripped;
    }

    private static bool IsValidJson(string payload)
    {
        try
        {
            using var _ = JsonDocument.Parse(payload);
            return true;
        }
        catch
        {
            return false;
        }
    }
}
