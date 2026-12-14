using Azure.Search.Documents.Indexes.Models;
using Azure.Search.Documents.KnowledgeBases.Models;
using SharePointPush;

internal static class Definitions
{
    internal static SearchIndex Index(Settings settings)
    {
        Guid app = Settings.GuidSetting("SHAREPOINT_QUERY_APPLICATION_ID");
        Guid federation = Settings.GuidSetting("SHAREPOINT_QUERY_FEDERATED_APPLICATION_ID");
        if (app == settings.ApplicationId || app == federation)
            throw new ArgumentException("Use separate reader and query resolver applications; the query federation ID must identify Search.");
        SearchField[] fields =
        [
            new("id", SearchFieldDataType.String) { IsKey = true },
            new("title", SearchFieldDataType.String) { IsSearchable = true },
            new("content", SearchFieldDataType.String) { IsSearchable = true },
            new("document_url", SearchFieldDataType.String),
            new("content_vector", SearchFieldDataType.Collection(SearchFieldDataType.Single))
                { IsSearchable = true, IsHidden = true, VectorSearchDimensions = 1536, VectorSearchProfileName = "text-profile" },
            new("metadata_spo_item_path", SearchFieldDataType.String) { IsHidden = true },
            new("sharepoint_site_url", SearchFieldDataType.String) { SharepointSiteUrl = true, IsFilterable = true, IsHidden = true },
            new("user_ids", SearchFieldDataType.Collection(SearchFieldDataType.String))
                { PermissionFilter = PermissionFilter.UserIds, IsFilterable = true, IsHidden = true },
            new("group_ids", SearchFieldDataType.Collection(SearchFieldDataType.String))
                { PermissionFilter = PermissionFilter.GroupIds, IsFilterable = true, IsHidden = true }
        ];
        return new(settings.IndexName, fields)
        {
            PermissionFilterOption = SearchIndexPermissionFilterOption.Enabled,
            SharePointConnectorAppRegistration = new(app, federation) { TenantId = settings.TenantId },
            SemanticSearch = new()
            {
                DefaultConfigurationName = "text-semantic",
                Configurations =
                {
                    new SemanticConfiguration("text-semantic", new()
                    {
                        TitleField = new("title"), ContentFields = { new SemanticField("content") }
                    })
                }
            },
            VectorSearch = new()
            {
                Algorithms = { new HnswAlgorithmConfiguration("text-hnsw") { Parameters = new() { Metric = VectorSearchAlgorithmMetric.Cosine } } },
                Profiles = { new VectorSearchProfile("text-profile", "text-hnsw") { VectorizerName = "text-vectorizer" } },
                Vectorizers =
                {
                    new AzureOpenAIVectorizer("text-vectorizer")
                    {
                        Parameters = new()
                        {
                            ResourceUri = settings.ModelEndpoint, DeploymentName = settings.EmbeddingDeployment,
                            ModelName = new AzureOpenAIModelName("text-embedding-3-small")
                        }
                    }
                }
            }
        };
    }

    internal static SearchIndexKnowledgeSource Source(Settings settings) => new($"{settings.Prefix}-ks",
        new(settings.IndexName)
        {
            SemanticConfigurationName = "text-semantic",
            SourceDataFields = { new("title"), new("document_url") }
        })
    {
        Description = "Site-wide customer-managed document push example; prefer the built-in SharePoint connector."
    };

    internal static KnowledgeBase Base(Settings settings) =>
        new($"{settings.Prefix}-kb", [new KnowledgeSourceReference($"{settings.Prefix}-ks")])
        {
            Models =
            {
                new KnowledgeBaseAzureOpenAIModel(new()
                {
                    ResourceUri = settings.ModelEndpoint,
                    DeploymentName = Settings.Required("AZURE_FOUNDRY_CHAT_DEPLOYMENT"),
                    ModelName = new AzureOpenAIModelName("gpt-5.4-mini")
                })
            },
            OutputMode = KnowledgeRetrievalOutputMode.AnswerSynthesis,
            RetrievalReasoningEffort = new KnowledgeRetrievalLowReasoningEffort(),
            AnswerInstructions = "Use only retrieved content. Cite the sources used. Say when evidence is insufficient."
        };
}
