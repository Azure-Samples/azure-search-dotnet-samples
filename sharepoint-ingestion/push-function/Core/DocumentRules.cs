using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Microsoft.ML.Tokenizers;

namespace SharePointPush;

public static class DocumentRules
{
    public const int MaxChunkTokens = 500;
    private static readonly Lazy<TiktokenTokenizer> Tokenizer = new(() => TiktokenTokenizer.CreateForEncoding("cl100k_base"));
    public static readonly IReadOnlySet<string> Extensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        ".pdf", ".tiff", ".jpg", ".jpeg", ".jpe", ".png", ".bmp", ".heif", ".heic",
        ".docx", ".xlsx", ".pptx", ".docm", ".xlsm", ".pptm", ".doc", ".xls", ".ppt",
        ".odt", ".ods", ".odp", ".epub", ".txt", ".html", ".md", ".rtf", ".xml",
        ".json", ".csv", ".tsv", ".kml", ".eml", ".msg"
    };

    public sealed record Grants(string[] Users, string[] Groups);

    public static Grants PermissionIds(IEnumerable<JsonObject> permissions, string site)
    {
        var users = new SortedSet<string>(StringComparer.Ordinal);
        var groups = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var permission in permissions)
        {
            if (permission["link"] is not null) throw new SkippedFileException("sharing link grant");
            if (permission["invitation"] is not null) throw new SkippedFileException("invitation grant");
            if (permission["expirationDateTime"] is { } expiry && String(expiry) != "0001-01-01T00:00:00Z")
                throw new SkippedFileException("expiring grant");
            if (permission["roles"] is not JsonArray roles || roles.Count == 0 ||
                roles.Any(role => String(role) is not ("read" or "write" or "owner")))
                throw new SkippedFileException("unsupported grant role");
            if (permission["grantedToV2"] is not JsonObject principal)
                throw new SkippedFileException("grant without grantedToV2 identity");
            if (principal["application"] is not null || principal["device"] is not null)
                throw new SkippedFileException("application or device grant");
            if (principal["user"] is JsonObject user) users.Add(EntraId(user));
            else if (principal["group"] is JsonObject group) groups.Add(EntraId(group));
            else if ((principal["sharePointGroup"] ?? principal["siteGroup"]) is JsonObject native)
            {
                string? id = String(principal["sharePointGroup"] is not null ? native["principalId"] : native["id"]);
                if (id is null || !Regex.IsMatch(id, @"\A[1-9][0-9]*\z"))
                    throw new SkippedFileException("SharePoint group without numeric site principal ID");
                groups.Add($"spg:{site}:{id}");
            }
            else throw new SkippedFileException("unresolved principal");
        }
        if (users.Count + groups.Count == 0) throw new SkippedFileException("no supported grants");
        if (Math.Max(users.Count, groups.Count) > 1000) throw new SkippedFileException("more than 1,000 users or groups");
        return new(users.ToArray(), groups.ToArray());

        static string EntraId(JsonObject principal) =>
            Guid.TryParse(String(principal["id"]), out var id) && id != Guid.Empty
                ? id.ToString() : throw new SkippedFileException("principal without a valid Entra object ID");
    }

    private static string? String(JsonNode? value) =>
        value is JsonValue scalar && scalar.TryGetValue<string>(out var text) ? text : null;

    public static int TokenCount(string text) => Tokenizer.Value.CountTokens(text);

    public static IReadOnlyList<string> Chunks(string markdown)
    {
        var chunks = new List<string>();
        string current = "";
        foreach (string paragraph in Regex.Split(markdown.Trim(), @"\r?\n\s*\r?\n"))
        {
            if (string.IsNullOrWhiteSpace(paragraph)) continue;
            if (TokenCount(paragraph) > MaxChunkTokens)
            {
                if (current.Length > 0) { chunks.Add(current); current = ""; }
                for (int start = 0; start < paragraph.Length;)
                {
                    int end = Math.Min(paragraph.Length - start, MaxChunkTokens);
                    while (true)
                    {
                        if (start + end < paragraph.Length && char.IsHighSurrogate(paragraph[start + end - 1]) && char.IsLowSurrogate(paragraph[start + end]))
                            end--;
                        if (end > 0 && TokenCount(paragraph.Substring(start, end)) <= MaxChunkTokens) break;
                        end = Math.Max(1, end / 2);
                    }
                    chunks.Add(paragraph.Substring(start, end));
                    start += end;
                }
                continue;
            }
            string combined = current.Length == 0 ? paragraph : $"{current}\n\n{paragraph}";
            if (current.Length > 0 && (Regex.IsMatch(paragraph, @"^#{1,6}\s") || TokenCount(combined) > MaxChunkTokens))
            {
                chunks.Add(current);
                current = paragraph;
            }
            else current = combined;
        }
        if (current.Length > 0) chunks.Add(current);
        if (chunks.Count == 0) throw new SkippedFileException("no extractable text");
        return chunks;
    }
}
