# C# samples for Azure AI Search

This repository contains C# code samples used in Azure AI Search documentation. Unless noted otherwise, all samples run on the shared (free) pricing tier of an [Azure AI Search service](https://learn.microsoft.com/azure/search/search-create-service-portal).

## In this repository

| Sample | Related article | Description |
|--------|------------------------|-------------|
| quickstart-agentic-retrieval | [Quickstart: Agentic retrieval](https://learn.microsoft.com/azure/search/search-get-started-agentic-retrieval?pivots=programming-language-csharp) | Sets up a knowledge base in Azure AI Search to integrate LLM reasoning into query planning. |
| quickstart-keyword-search | [Quickstart: Full-text search](https://learn.microsoft.com/azure/search/search-get-started-text?tabs=keyless%2Cwindows&pivots=csharp) | Learn the fundamental tasks of working with a search index: create, load, and query for full-text search scenarios. This quickstart is a console application. The index is modeled on a subset of the Hotels dataset, widely used in Azure AI Search samples, but reduced to just four hotels for readability and comprehension. |
| quickstart-semantic-ranking | [Quickstart: Semantic ranking](https://learn.microsoft.com/azure/search/search-get-started-semantic?pivots=csharp) | Adds semantic ranking to an existing hotels-sample index and formulates semantic queries. |
| quickstart-vector-search | [Quickstart: Vector search](https://learn.microsoft.com/azure/search/search-get-started-vector?tabs=keyless&pivots=csharp) | Creates a small hotels index that includes vectorized descriptions and formulates vector queries. |
| embedding-model-migration | [Tutorial: Embedding model migration](embedding-model-migration/README.md) | Creates a strict baseline backup/restore, supports additive in-place migration, and supports regeneration/restore to a new target index. |
| sharepoint-ingestion/customized-index | [Extract and enrich SharePoint documents](https://learn.microsoft.com/azure/search/search-how-to-use-content-understanding-sharepoint) | Builds a custom SharePoint ingestion pipeline with document-level permissions, then retrieves cited answers enriched with file metadata. |
| tutorial-ai-enrichment | [C# Tutorial: Use skillsets to generate searchable content](https://learn.microsoft.com/azure/search/cognitive-search-tutorial-blob-dotnet) | Creates an AI enrichment pipeline consisting of an index, indexer, data source, and skillset. The skillset calls Azure AI Services image analysis and OCR, and natural language processing, extract information and structure from heterogeneous blob content, making it searchable in Azure AI Search. |
| image-serving-example | [Surface document-embedded images in agentic retrieval (preview)](https://learn.microsoft.com/azure/search/agentic-retrieval-how-to-image-serving) | Runs managed ingestion, compares retrieval with image serving disabled and enabled, and independently queries and downloads an indexed image asset from Azure Blob Storage. |
| sharepoint-ingestion/indexed-sharepoint | [Create an indexed SharePoint knowledge source](https://learn.microsoft.com/azure/search/agentic-knowledge-source-how-to-sharepoint-indexed) | Indexes a SharePoint document library with user and group permissions, then queries its knowledge base using the .NET SDK and the Model Context Protocol (MCP) endpoint. |
| sharepoint-ingestion/push-function | [SharePoint push Function (fallback only)](sharepoint-ingestion/push-function/README.md) | Demonstrates a customer-managed path that pushes supported documents across a site's libraries and subfolders, preserving direct and inherited grants, when built-in SharePoint ingestion isn't suitable. |

## More resources

+ See [Vector samples in Azure AI Search](https://github.com/Azure/azure-search-vector-samples/tree/main/demo-dotnet) for code samples that call the Azure SDK for .NET.

+ See [.NET samples in Azure AI Search](https://learn.microsoft.com/azure/search/samples-dotnet) for a comprehensive list of all Azure AI Search code samples that run on .NET.

+ See [Azure AI Search documentation](https://learn.microsoft.com/azure/search) for product documentation.
