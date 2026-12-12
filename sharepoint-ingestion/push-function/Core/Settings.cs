using System.Text.RegularExpressions;

namespace SharePointPush;

public sealed record Settings(Guid TenantId, Guid ApplicationId, Uri Site, Uri SearchEndpoint,
    string Prefix, Uri ExtractionEndpoint, Uri ModelEndpoint, string EmbeddingDeployment)
{
    public string IndexName => $"{Prefix}-index";
    public const long MaxFileBytes = 200L * 1024 * 1024;
    public const int BatchSize = 64;

    public static Settings FromEnvironment()
    {
        string prefix = Required("RESOURCE_PREFIX");
        if (prefix.Length > 40 || !Regex.IsMatch(prefix, @"\A[a-z0-9]+(?:-[a-z0-9]+)*\z"))
            throw new ArgumentException("RESOURCE_PREFIX must contain up to 40 lowercase letters, digits, and single hyphens between words.");
        return new(GuidSetting("AZURE_TENANT_ID"), GuidSetting("SHAREPOINT_APPLICATION_ID"),
            Endpoint("SHAREPOINT_SITE_URL", ".sharepoint.com", true),
            Endpoint("AZURE_SEARCH_ENDPOINT", ".search.windows.net"), prefix,
            Endpoint("AZURE_FOUNDRY_EXTRACTION_ENDPOINT", ".services.ai.azure.com"),
            Endpoint("AZURE_FOUNDRY_ENDPOINT", ".services.ai.azure.com"),
            Required("AZURE_FOUNDRY_EMBEDDING_DEPLOYMENT"));
    }

    public static string Required(string name)
    {
        string? value = Environment.GetEnvironmentVariable(name)?.Trim();
        return string.IsNullOrWhiteSpace(value) || value.Contains('<') || value.Contains('>') || value == "REPLACE_WITH_YOUR_QUERY"
            ? throw new ArgumentException($"Configure {name} before running the sample.") : value;
    }

    public static Guid GuidSetting(string name) =>
        Guid.TryParse(Required(name), out var id) && id != Guid.Empty
            ? id : throw new ArgumentException($"{name} must be a nonempty GUID.");

    private static Uri Endpoint(string name, string suffix, bool allowPath = false)
    {
        if (!Uri.TryCreate(Required(name).TrimEnd('/'), UriKind.Absolute, out var uri) ||
            uri.Scheme != "https" || !uri.IsDefaultPort || uri.UserInfo.Length != 0 ||
            uri.Query.Length != 0 || uri.Fragment.Length != 0 || uri.AbsoluteUri.Contains(';') ||
            !uri.Host.EndsWith(suffix, StringComparison.OrdinalIgnoreCase) || (!allowPath && uri.AbsolutePath != "/"))
            throw new ArgumentException($"{name} must be an HTTPS resource URL at {suffix}.");
        return uri;
    }
}

public sealed class SkippedFileException(string reason) : Exception(reason);

public sealed class SourceRequestException(int statusCode)
    : InvalidOperationException($"Source or enrichment request failed with HTTP {statusCode}. No URL or response body logged.")
{
    public int StatusCode { get; } = statusCode;
}
