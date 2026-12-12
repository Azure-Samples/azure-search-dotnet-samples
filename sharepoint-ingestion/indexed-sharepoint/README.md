# Indexed SharePoint knowledge source in .NET

Index the default document library of a SharePoint site using standard extraction and keyless authentication. Verify that ingestion preserves user and group access control lists (ACLs) and source context, then query the knowledge base through both the .NET retrieve client and the Model Context Protocol (MCP) endpoint.

The sample uses .NET 8, `Azure.Search.Documents` 12.1.0, and the stable Search API version `2026-10-01`. It creates a knowledge source and a knowledge base, not an Azure service. Ingestion, embeddings, and model-backed retrieval can incur charges.

## Prerequisites

- An Azure AI Search service that supports [indexed SharePoint knowledge sources](https://learn.microsoft.com/azure/search/agentic-knowledge-source-how-to-sharepoint-indexed#prerequisites), with role-based access and a system-assigned managed identity enabled.
- A test SharePoint site with supported documents in its default document library. Grant the signed-in test user access to a document that answers the test question.
- A SharePoint ingestion app with the required [application permissions and admin consent](https://learn.microsoft.com/azure/search/search-indexer-sharepoint-access-control-lists#permissions-by-acl-scenario). Configure [federated trust](https://learn.microsoft.com/azure/search/search-how-to-index-sharepoint-online#using-secretless-authentication-to-obtain-application-tokens) with the Search service's managed identity. Set `SHAREPOINT_APPLICATION_ID` to the ingestion app's client ID and `SHAREPOINT_FEDERATED_CREDENTIAL_APPLICATION_ID` to the managed identity's **client ID**, not its object ID or the federated credential record ID.
- A Foundry resource in a region that supports Content Understanding for standard extraction. Assign **Cognitive Services User** to the Search identity on that resource. On the Foundry resource that hosts the embedding and chat deployments, assign the Search identity **Cognitive Services User** and **Cognitive Services OpenAI User**. The resources can be the same if one supports all requirements. Image verbalization is disabled.
- An embedding deployment such as `text-embedding-3-small` and a [supported knowledge base chat deployment](https://learn.microsoft.com/azure/search/agentic-retrieval-how-to-create-knowledge-base), such as `gpt-5.4-mini`.
- The .NET 8 SDK or later, Azure CLI, and an Azure CLI user sign-in in the configured tenant. Assign the test user **Search Service Contributor** and **Search Index Data Contributor** on the Search service to create and inspect the indexed knowledge source and generated objects. Data Contributor also includes query access; **Search Index Data Reader** is sufficient for query-only callers. Use a user sign-in, not a service principal: retrieval sends the delegated user token for SharePoint permission evaluation.

## Run and verify

1. In `sharepoint-ingestion/indexed-sharepoint`, copy the configuration template.

   ```powershell
   Copy-Item sample.env .env
   ```

1. In `.env`, replace the placeholders and choose unused resource names. Set `QUERY` to a question answered by the test documents the signed-in user can access. Set each deployment name separately from its model name. If Azure CLI has multiple cached sign-ins, set `AZURE_SUBSCRIPTION_ID` to select the subscription associated with the intended user. Don't commit `.env` or paste tokens into it.
1. Sign in and run the sample. `--cleanup` deletes the sample's knowledge base, then the knowledge source and its generated Search objects. Omit the option if you want to inspect those resources after the run. The sample never modifies the SharePoint documents.

   ```powershell
   az login --tenant <tenant-id>
   dotnet run -- --cleanup
   ```

1. Verify that the program reports no failed items, confirms the generated ACL and source-context mappings, and finds at least one searchable chunk for the signed-in user. Then check that retrieve returns at least one reference and `knowledge_base_retrieve` on the MCP endpoint returns content. The program doesn't display SharePoint content by default. Add `--show-content` to inspect the answer and MCP tool output in a private terminal.

A positive run verifies the configured permission fields and retrieval for the signed-in test user. It doesn't prove that a different user is denied access. If ingestion fails or times out, inspect synchronization status and the generated indexer's execution history before rerunning with unused resource names. If no chunk becomes searchable within two minutes, check the indexer history, the library's supported files, and the signed-in user's SharePoint access. If retrieval returns no references, check that the question matches content the user can access.

## Sample sources

- `Azure-Samples/azure-search-python-samples@fb47bdd09e0f6513cc6184a61fdde13f1a416993:sharepoint-ingestion/indexed-sharepoint/indexed_sharepoint.ipynb`
- `Azure/azure-sdk-for-net@Azure.Search.Documents_12.1.0:sdk/search/Azure.Search.Documents/samples/Sample10_KnowledgeBaseRetrieval.md`
- `Azure/azure-sdk-for-net@Azure.Search.Documents_12.1.0:sdk/search/Azure.Search.Documents/samples/Sample11_KnowledgeSourceOperations.md`
- `modelcontextprotocol/csharp-sdk@v2.4.1:src/ModelContextProtocol.Core/Client/HttpClientTransportOptions.cs`
