using Azure.Search.Documents.Indexes.Models;
using Azure.Search.Documents.KnowledgeBases.Models;

internal static class SharePointPipeline
{
    internal const string VectorField = "chunk_vector";
    private const string SemanticConfig = "sharepoint-semantic";
    private const string VectorProfile = "sharepoint-vector-profile";
    private const string VectorizerName = "sharepoint-vectorizer";
    private const string AlgorithmName = "sharepoint-hnsw";
    private const string ChildContext = "/document/text_sections/*";
    private const int Dimensions = 1536;
    private static readonly AzureOpenAIModelName EmbeddingModel = new("text-embedding-3-small");

    // Define each custom field once so the schema, projections, and citations stay in sync.
    private static readonly (string Name, SearchFieldDataType Type, string Source)[] CustomFields =
    [
        ("file_extension", SearchFieldDataType.String, "metadata_spo_item_extension"),
        ("last_modified", SearchFieldDataType.DateTimeOffset, "metadata_spo_item_last_modified"),
        ("file_size_bytes", SearchFieldDataType.Int64, "metadata_spo_item_size")
    ];

    internal static IEnumerable<string> CustomFieldNames => CustomFields.Select(field => field.Name);
    internal static IEnumerable<string> ReferenceFields => new[] { "title", "document_url" }.Concat(CustomFieldNames);

    internal static SearchIndex BuildIndex(string name, Guid tenant, Guid app, Guid federation, Uri models, string embedding)
    {
        SearchField[] fields =
        [
            new("chunk_id", SearchFieldDataType.String)
                { IsKey = true, IsSearchable = true, IsFilterable = true, AnalyzerName = LexicalAnalyzerName.Keyword },
            new("parent_id", SearchFieldDataType.String) { IsFilterable = true },
            new("title", SearchFieldDataType.String) { IsSearchable = true },
            new("chunk", SearchFieldDataType.String) { IsSearchable = true },
            new("document_url", SearchFieldDataType.String),
            new(VectorField, SearchFieldDataType.Collection(SearchFieldDataType.Single))
                { IsSearchable = true, IsHidden = true, VectorSearchDimensions = Dimensions, VectorSearchProfileName = VectorProfile },
            new("metadata_spo_item_path", SearchFieldDataType.String) { IsHidden = true },
            new("sharepoint_site_url", SearchFieldDataType.String)
                { SharepointSiteUrl = true, IsFilterable = true, IsHidden = true },
            new("user_ids", SearchFieldDataType.Collection(SearchFieldDataType.String))
                { PermissionFilter = PermissionFilter.UserIds, IsFilterable = true, IsHidden = true },
            new("group_ids", SearchFieldDataType.Collection(SearchFieldDataType.String))
                { PermissionFilter = PermissionFilter.GroupIds, IsFilterable = true, IsHidden = true },
            .. CustomFields.Select(field => new SearchField(field.Name, field.Type)
                { IsHidden = false, IsFilterable = true, IsSearchable = false })
        ];

        return new SearchIndex(name, fields)
        {
            PermissionFilterOption = SearchIndexPermissionFilterOption.Enabled,
            SharePointConnectorAppRegistration = new(app, federation) { TenantId = tenant },
            VectorSearch = new()
            {
                Algorithms = { new HnswAlgorithmConfiguration(AlgorithmName) { Parameters = new() { Metric = VectorSearchAlgorithmMetric.Cosine } } },
                Profiles = { new VectorSearchProfile(VectorProfile, AlgorithmName) { VectorizerName = VectorizerName } },
                Vectorizers =
                {
                    new AzureOpenAIVectorizer(VectorizerName)
                    {
                        Parameters = new() { ResourceUri = models, DeploymentName = embedding, ModelName = EmbeddingModel }
                    }
                }
            },
            SemanticSearch = new()
            {
                DefaultConfigurationName = SemanticConfig,
                Configurations =
                {
                    new SemanticConfiguration(SemanticConfig, new()
                    {
                        TitleField = new("title"),
                        ContentFields = { new SemanticField("chunk") }
                    })
                }
            }
        };
    }

    internal static SearchIndexerDataSourceConnection BuildDataSource(string name, Uri site, Guid tenant, Guid app, Guid federation) =>
        new(name, SearchIndexerDataSourceType.SharePoint,
            $"SharePointOnlineEndpoint={site.AbsoluteUri.TrimEnd('/')};ApplicationId={app};" +
            $"FederatedCredentialApplicationId={federation};TenantId={tenant}",
            new("defaultSiteLibrary"))
        {
            IndexerPermissionOptions = [IndexerPermissionOption.UserIds, IndexerPermissionOption.GroupIds]
        };

    internal static SearchIndexerSkillset BuildSkillset(string name, string index, Uri extraction, Uri models, string embedding)
    {
        InputFieldMappingEntry[] projections =
        [
            new("chunk") { Source = $"{ChildContext}/content" },
            new(VectorField) { Source = $"{ChildContext}/text_vector" },
            new("title") { Source = "/document/metadata_spo_item_name" },
            new("document_url") { Source = "/document/metadata_spo_item_weburi" },
            new("metadata_spo_item_path") { Source = "/document/metadata_spo_item_path" },
            new("sharepoint_site_url") { Source = "/document/metadata_spo_site_url" },
            new("user_ids") { Source = "/document/metadata_user_ids" },
            new("group_ids") { Source = "/document/metadata_group_ids" },
            .. CustomFields.Select(field => new InputFieldMappingEntry(field.Name) { Source = $"/document/{field.Source}" })
        ];
        return new SearchIndexerSkillset(name,
        [
            new ContentUnderstandingSkill(
                [new("file_data") { Source = "/document/file_data" }],
                [new("text_sections") { TargetName = "text_sections" }])
            {
                Name = "extract-and-chunk",
                Context = "/document",
                ChunkingProperties = new()
                {
                    Method = ContentUnderstandingSkillChunkingMethod.Semantic,
                    Unit = ContentUnderstandingSkillChunkingUnit.Tokens,
                    MaximumLength = 500
                }
            },
            new AzureOpenAIEmbeddingSkill(
                [new("text") { Source = $"{ChildContext}/content" }],
                [new("embedding") { TargetName = "text_vector" }])
            {
                Name = "embed-chunks",
                Context = ChildContext,
                ResourceUri = models,
                DeploymentName = embedding,
                ModelName = EmbeddingModel,
                Dimensions = Dimensions
            }
        ])
        {
            CognitiveServicesAccount = new AIServicesAccountIdentity(extraction),
            IndexProjection = new([new SearchIndexerIndexProjectionSelector(index, "parent_id", ChildContext, projections)])
            {
                Parameters = new() { ProjectionMode = IndexProjectionMode.SkipIndexingParentDocuments }
            }
        };
    }

    internal static SearchIndexer BuildIndexer(string name, string source, string index, string skills) =>
        new(name, source, index)
        {
            SkillsetName = skills,
            Parameters = new()
            {
                MaxFailedItems = 0,
                MaxFailedItemsPerBatch = 0,
                IndexingParametersConfiguration = new()
                {
                    AllowSkillsetToReadFileData = true,
                    DataToExtract = BlobIndexerDataToExtract.ContentAndMetadata,
                    IndexedFileNameExtensions = ".docx,.pdf"
                }
            }
        };

    internal static SearchIndexKnowledgeSource BuildKnowledgeSource(string name, string index)
    {
        var parameters = new SearchIndexKnowledgeSourceParameters(index) { SemanticConfigurationName = SemanticConfig };
        foreach (string field in ReferenceFields)
            parameters.SourceDataFields.Add(new SearchIndexFieldReference(field));
        return new SearchIndexKnowledgeSource(name, parameters);
    }

    internal static KnowledgeBase BuildKnowledgeBase(string name, string source, Uri models, string chat) =>
        new(name, [new KnowledgeSourceReference(source)])
        {
            Models =
            {
                new KnowledgeBaseAzureOpenAIModel(new()
                    { ResourceUri = models, DeploymentName = chat, ModelName = new AzureOpenAIModelName("gpt-5.4-mini") })
            },
            OutputMode = KnowledgeRetrievalOutputMode.AnswerSynthesis,
            RetrievalReasoningEffort = new KnowledgeRetrievalLowReasoningEffort(),
            AnswerInstructions = "Answer only from retrieved SharePoint content. Cite your sources. If evidence is insufficient, say so."
        };
}
