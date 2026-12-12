# Customized SharePoint ingestion with Azure AI Search

Build a custom Search index, SharePoint data source, skillset, and indexer when you need more control over the schema, chunking, or enrichment than the [managed indexed SharePoint knowledge source](https://learn.microsoft.com/azure/search/agentic-knowledge-source-how-to-sharepoint-indexed) provides.

The skillset uses Content Understanding to extract and split DOCX and PDF files in the site's default library and an embedding skill to vectorize each chunk. Index projections preserve user and group permissions and copy file metadata to each chunk. Query the index directly with a text-to-vector query, then use a `searchIndex` knowledge source to retrieve a cited answer with `file_extension`, `last_modified`, and `file_size_bytes` in the references.

The sample uses .NET 8, `Azure.Search.Documents` 12.1.0, and Search API `2026-10-01`. It creates six Search objects but doesn't create Azure services, grant permissions, or modify SharePoint. Extraction, embeddings, and retrieval can incur charges.

## Prerequisites

- The .NET 8 SDK or later and Azure CLI. Sign in as a user in the test tenant, not as a service principal. The user needs **Search Service Contributor** to create and inspect Search objects and **Search Index Data Reader** to query the secured index.
- An Azure AI Search service in a region that supports agentic retrieval, with role-based access and a system-assigned managed identity enabled.
- A small test SharePoint site with supported DOCX or PDF documents in its default library. Give the signed-in user access to the documents needed to answer your query.
- A SharePoint ingestion app with [permissions and admin consent](https://learn.microsoft.com/azure/search/search-indexer-sharepoint-access-control-lists#permissions-by-acl-scenario) for user and group ACL ingestion and [federated trust](https://learn.microsoft.com/azure/search/search-how-to-index-sharepoint-online#using-secretless-authentication-to-obtain-application-tokens) with the Search managed identity. Use the app's client ID for `SHAREPOINT_APPLICATION_ID` and the Search identity's **client ID**, not its object ID or the federated credential record ID, for `SHAREPOINT_FEDERATED_CREDENTIAL_APPLICATION_ID`.
- A [Foundry resource that supports Content Understanding](https://learn.microsoft.com/azure/search/cognitive-search-skill-content-understanding#supported-regions) for extraction. Assign **Cognitive Services User** to the Search identity on this resource.
- A Foundry resource hosting `text-embedding-3-small` (1,536 dimensions) and `gpt-5.4-mini`. Assign the Search identity **Cognitive Services User** and **Cognitive Services OpenAI User** on this resource. Both workloads can use the same resource, but their endpoint URLs can differ. Set `AZURE_FOUNDRY_EXTRACTION_ENDPOINT` to that resource's Content Understanding endpoint; the sample accepts both `cognitiveservices.azure.com` and `services.ai.azure.com` hosts. Don't derive it from the model endpoint.

## Run the sample

1. In `sharepoint-ingestion/customized-index`, copy the configuration template.

   ```powershell
   Copy-Item sample.env .env
   ```

1. Fill in `.env`. Choose an unused `RESOURCE_PREFIX` and set `QUERY` to a question answered by files the test user can access. Supply deployment names, which can differ from model names. If Azure CLI has multiple cached sign-ins, set `AZURE_SUBSCRIPTION_ID` to select the one associated with the intended user. Don't commit `.env`.
1. Sign in and run the sample:

   ```powershell
   az login --tenant <tenant-id>
   dotnet run -- --cleanup
   ```

   With `--cleanup`, the program deletes only the Search objects it created, in reverse creation order. Omit it to inspect the objects after the run. Add `--show-content` in a private terminal to see the answer and citation metadata; by default, the sample prints counts and field names, not document content.
1. Verify that ingestion produced chunks with zero failed items, the ACL-filtered vector query returned accessible chunks, and the retrieve response contained a reference with all three custom fields. This run verifies retrieval for the signed-in user, not isolation between different users.

## Customize the index

In `SharePointPipeline.cs`, add your field to `CustomFields` with its Search data type and the source metadata property. The sample uses that definition for the index schema, the chunk projection, and the knowledge source's citation fields. When projecting SharePoint columns, first verify that the indexer exposes the source property and that its values match the destination type. Keep the user, group, site URL, and item path mappings when changing the schema.

## Sample sources

- `Azure-Samples/azure-search-python-samples@b93f5dfd413ca28ddcf3b218b2c958a1f9de560a:sharepoint-ingestion/customized-index/customized_sharepoint_index.ipynb`
- `Azure/azure-sdk-for-net@Azure.Search.Documents_12.1.0:sdk/search/Azure.Search.Documents/samples/Sample10_KnowledgeBaseRetrieval.md`
- `Azure/azure-sdk-for-net@Azure.Search.Documents_12.1.0:sdk/search/Azure.Search.Documents/samples/Sample11_KnowledgeSourceOperations.md`

For details about the pipeline, see [Extract and enrich SharePoint documents](https://learn.microsoft.com/azure/search/search-how-to-use-content-understanding-sharepoint), [Configure SharePoint ACLs in index projections](https://learn.microsoft.com/azure/search/search-indexer-sharepoint-access-control-lists#3-configure-index-projections-in-your-skillset-if-applicable), and [Create a search index knowledge source](https://learn.microsoft.com/azure/search/agentic-knowledge-source-how-to-search-index).
