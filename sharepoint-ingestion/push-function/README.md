# Keyless SharePoint push Function

Use a timer-triggered .NET isolated Azure Function to copy documents from **all document libraries and folders of one SharePoint site** into a dedicated Azure AI Search index. Query that index through an ACL-filtered knowledge base. This sample uses stable **Azure.Search.Documents 12.1.0**, Search API `2026-10-01`, and .NET 10.

Prefer the [built-in SharePoint indexer](https://learn.microsoft.com/azure/search/search-how-to-index-sharepoint-online) or [indexed SharePoint knowledge source](https://learn.microsoft.com/azure/search/agentic-knowledge-source-how-to-sharepoint-indexed) when it meets your needs. This sample demonstrates customer-owned ingestion, extraction, chunking, and permission mapping. It doesn't create an indexer, data source, or skillset.

This is the .NET equivalent of [Azure-Samples/azure-search-python-samples#199](https://github.com/Azure-Samples/azure-search-python-samples/pull/199), based on commit `dda6aef5a71a97adc4e7a5316cf352522d77c051`.

> [!WARNING]
> Use a small, controlled test site and a dedicated index. A refresh **deletes all existing index documents before reprocessing the site**, so queries can see an empty or partial index. This isn't a production synchronization service or a guarantee of current SharePoint access. Permission-only changes can remain undetected until the 12-hour refresh, plus execution and indexing latency.

## What the sample does

1. Enumerates every Graph document library of the configured site, including system libraries, and every nested folder. It follows all collection pages. It doesn't follow remote shortcuts, packages, subsites, lists, or ASPX pages.
1. Consumes each library's Graph delta feed, including empty intermediate pages. An added or removed library, any delta item, an expired cursor, or the absence of a checkpoint triggers a full site rebuild.
1. Forces a full rebuild at least every 12 hours to re-read permissions even when delta reports no content changes. A no-change check before then skips extraction, embeddings, and Search writes.
1. Reads each supported file's effective direct and inherited grants from its paginated Graph permissions endpoint. It doesn't traverse ancestors or expand groups itself.
1. Downloads each eligible file, extracts Markdown using Content Understanding `prebuilt-layout`, chunks it locally at heading/paragraph boundaries with a 500 `cl100k_base` token maximum, and requests 1,536-dimensional `text-embedding-3-small` vectors.
1. Rechecks the ETag and normalized grants before publishing. Uploads and deletes use batches of up to 64. A failed upload rolls back all prepared keys for that file.
1. Saves a scope-bound checkpoint in the private `<prefix>-state/checkpoint.json` blob in the identity-based host-storage account **only after successful processing**. Cursors are captured before ingestion so concurrent source changes remain visible next time.

The timer defaults to every 15 minutes using `SHAREPOINT_INGESTION_SCHEDULE=0 */15 * * * *`, with monitoring enabled and `RunOnStartup=false`. There is no HTTP ingestion endpoint.

### File eligibility and permissions

Files must be nonempty and no larger than **200 MiB**, checked both in Graph metadata and while streaming. The supported extensions are:

```text
.pdf .tiff .jpg .jpeg .jpe .png .bmp .heif .heic
.docx .xlsx .pptx .docm .xlsm .pptm .doc .xls .ppt
.odt .ods .odp .epub .txt .html .md .rtf .xml
.json .csv .tsv .kml .eml .msg
```

The sample maps:

- Entra user and group object IDs to `user_ids` and `group_ids`.
- Native SharePoint groups to `spg:<canonical-site-url>:<positive-numeric-principal-id>`. Query-time native group resolution uses the separate application registered on the index.

It skips the **whole file**, rather than dropping or guessing individual grants, when any grant contains a sharing link, invitation, expiration other than Graph's no-expiration sentinel, application/device principal, unsupported role, or unresolved principal. It accepts `read`, `write`, and `owner` roles with `grantedToV2` identities. It never substitutes email, display names, or site-user IDs for Entra object IDs. Empty supported grants or more than 1,000 users or 1,000 groups also skip the file. Content Understanding warnings or empty text skip a file.

Permanent skips are counted and permit checkpoint advancement. Transient processing failures are counted while the remaining files are processed, then fail the refresh without advancing the checkpoint. Enumeration, checkpoint, and Search cleanup errors also fail the run. Review skipped-file counts: a successful invocation doesn't mean every source document was eligible.

### Boundaries

- This is a sequential, in-memory full-refresh demonstration, not per-file incremental indexing. Delta feeds decide **whether** to rebuild, not which individual files to patch.
- Search writes aren't transactional. A failed refresh can leave a partial index even though its checkpoint isn't advanced. A rollback failure is explicitly logged.
- Functions scale-in, restarts, and platform updates can interrupt a refresh. An unlimited function timeout isn't durable execution.
- Graph delta doesn't guarantee immediate permission-change detection. The periodic refresh isn't a revocation SLA; there is no production freshness guarantee.
- The checkpoint contains opaque Graph cursors. Don't log it or make its container public. Malformed or cross-site/index checkpoints fail rather than being silently reset. Stop the Function before intentionally resetting its checkpoint.
- Timer monitoring coordinates invocations of this Function app, not independently deployed copies. Don't point multiple apps at the same prefix/index/checkpoint.
- The index hides permission, vector, site, and source-path fields from retrieval. Citations contain only title and document URL. Document content and URLs are still sensitive; protect the index and query output.
- Only the global Azure cloud, a single tenant, and canonical HTTPS service endpoints are supported.

## Project layout

| Project | Purpose |
|---|---|
| [Core](Core) | Source APIs, fail-closed grants, tokenizer, delta/full-refresh pipeline, and Blob checkpoint coordinator. |
| [Function](Function) | Timer entry point and managed-identity authentication. |
| [Cli](Cli) | Create-only setup, delegated-user query, and explicitly confirmed Search cleanup. |
| [Tests](Tests) | Offline executable tests using real SDK clients with in-memory HTTP fixtures; no Azure credentials or test framework packages. |

## Prerequisites and identities

Install the [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet/10.0) and [Azure CLI](https://learn.microsoft.com/cli/azure/install-azure-cli) locally. Install [Azure Functions Core Tools v4](https://learn.microsoft.com/azure/azure-functions/functions-run-local) for hosting/publishing.

Provide:

- A Basic-or-higher Search service in an [agentic retrieval-supported region](https://learn.microsoft.com/azure/search/search-region-support), with Entra data-plane authentication and a system-assigned managed identity.
- A model-hosting Foundry resource with deployments of `text-embedding-3-small` and knowledge base model `gpt-5.4-mini`.
- A Foundry resource in a [Content Understanding-supported region](https://learn.microsoft.com/azure/ai-services/content-understanding/language-region-support) providing `prebuilt-layout`. It can be the model resource only if both capabilities are available there.
- A dedicated Functions v4 app supporting [.NET 10 isolated worker](https://learn.microsoft.com/azure/azure-functions/dotnet-isolated-process-guide), a user-assigned managed identity, and identity-based host **and deployment** storage. Choose a hosting plan supporting `functionTimeout: "-1"`, such as Flex Consumption. Don't use Linux Consumption for .NET 10.
- Outbound connectivity to Entra, Microsoft Graph, SharePoint downloads, Foundry, Search, and Blob Storage.

The sample doesn't provision infrastructure, grant roles, or create application registrations.

### Roles and application permissions

Ask an authorized administrator to assign these permissions:

| Identity | Permission | Scope/purpose |
|---|---|---|
| Local setup user | **Search Service Contributor** | Search service: create and delete the three sample Search objects. |
| Local query user | **Search Index Data Reader** | [Knowledge base](https://learn.microsoft.com/azure/search/search-security-rbac#grant-access-to-a-single-knowledge-base) or Search service, not just the index. The user also needs matching SharePoint file grants. |
| Function managed identity | **Search Index Data Contributor** | Dedicated index: elevated read to enumerate existing keys, then delete and upload chunks. No Search schema-management role is required. |
| Function managed identity | **Cognitive Services Content Understanding Reader** | Extraction resource: submit analysis and read results. |
| Function managed identity | **Cognitive Services OpenAI User** | Model resource: embeddings. |
| Function managed identity | **Storage Blob Data Owner** | Host-storage account: timer host storage and the private checkpoint container. Add **Storage Table Data Contributor** for host diagnostic events. See [identity-based connection requirements](https://learn.microsoft.com/azure/azure-functions/functions-identity-based-connections-tutorial). |
| Function managed identity | **Storage Blob Data Contributor** | Separate deployment-storage account, if used. Host-storage configuration alone doesn't configure deployment storage. |
| SharePoint reader app | Microsoft Graph **application** `Files.Read.All` and `Sites.FullControl.All`, with admin consent | Enumerate libraries and read files/effective permissions, including native groups. |
| Search managed identity | **Cognitive Services OpenAI User** and **Cognitive Services User** | Model resource: query-time vectorization and knowledge base model access. |
| Query group-resolver app | SharePoint **application** `Sites.FullControl.All` and `User.Read.All`, with admin consent | Resolve native SharePoint group membership at query time. |

The broad reader permissions follow the [SharePoint ACL permission matrix](https://learn.microsoft.com/azure/search/search-indexer-sharepoint-access-control-lists#permissions-by-acl-scenario) for a disposable test configuration. They aren't a claim of least privilege for every tenant. Have your administrator evaluate `Sites.Selected` and explicit site grants before a scoped deployment.

Configure two separate [application-to-managed-identity trust relationships](https://learn.microsoft.com/entra/workload-id/workload-identity-federation-config-app-trust-managed-identity):

1. The **reader app** trusts the Function's user-assigned managed identity. Use the identity's **principal/object ID** as federation subject, its **client ID** for `FUNCTION_MANAGED_IDENTITY_CLIENT_ID`, and the reader app's client ID for `SHAREPOINT_APPLICATION_ID`. The Function obtains an `api://AzureADTokenExchange/.default` assertion and exchanges it through `ClientAssertionCredential` for Graph access.
1. The **query group-resolver app** trusts the Search managed identity. Set the app's client ID as `SHAREPOINT_QUERY_APPLICATION_ID` and the Search managed identity's **application/client ID** as `SHAREPOINT_QUERY_FEDERATED_APPLICATION_ID`. These populate `sharePointConnectorAppRegistration` on the index. Don't use the principal ID or federated credential record ID for the latter setting.

The Function directly uses its managed identity for Search, extraction, embeddings, and Blob Storage. There are no secrets, certificates, Search keys, model keys, or function-key ingestion calls. It doesn't attempt to use the Function's managed identity locally.

## Build and test locally

From this sample directory:

```powershell
dotnet build .\Cli\SharePointPush.Cli.csproj -c Release
dotnet publish .\Function\SharePointPush.Function.csproj -c Release
dotnet run --project .\Tests\SharePointPush.OfflineTests.csproj -c Release
```

Expected: successful builds and `22/22 offline tests passed.` The tests exercise ACL rejection, Unicode/token limits, paginated enumeration, delta expiration, exact 12-hour refresh timing, library changes, full rebuilds, batching, partial-upload rollback, checkpoint failures, ETag/grant changes, download credential isolation, stalled-response deadlines, and enrichment response validation.

The `cl100k_base` vocabulary is bundled in a NuGet package, so tokenization doesn't need a runtime vocabulary download.

These tests **don't validate hosted Functions execution, tenant consent, managed-identity federation, real extraction/embedding responses, or live retrieval**. Complete the hosted checks below before treating a deployment as tested.

## Run end to end

### 1. Configure and create the Search objects

From this sample directory:

```powershell
Copy-Item sample.env .env
az login --tenant <tenant-id>
```

Replace every placeholder in `.env`, including `QUERY`. Use the canonical SharePoint site URL without a trailing slash and an **unused** `RESOURCE_PREFIX`. Start with a small site containing controlled user, Entra-group, and native SharePoint-group grants, including a supported document in a nested folder.

If multiple Azure CLI sign-ins are cached, optionally set `AZURE_SUBSCRIPTION_ID` for the intended user's subscription. The query checks that its Search token is a delegated user token in `AZURE_TENANT_ID`; this preflight doesn't replace Search's token validation.

```powershell
dotnet run --project .\Cli -- setup
```

Expected: a new `<prefix>-index`, `<prefix>-ks`, and `<prefix>-kb`. Setup rejects existing names and rolls back its own creations if a later create fails. It never overwrites an existing index. The index initially has no documents. Grant the Function identity its index-scoped role.

### 2. Configure and publish the Function

In the dedicated Function app's environment variables, set these values from `.env`:

```text
AZURE_TENANT_ID
RESOURCE_PREFIX
FUNCTION_MANAGED_IDENTITY_CLIENT_ID
SHAREPOINT_INGESTION_SCHEDULE
SHAREPOINT_APPLICATION_ID
SHAREPOINT_SITE_URL
AZURE_SEARCH_ENDPOINT
AZURE_FOUNDRY_EXTRACTION_ENDPOINT
AZURE_FOUNDRY_ENDPOINT
AZURE_FOUNDRY_EMBEDDING_DEPLOYMENT
```

Configure the .NET isolated runtime using your hosting plan's [.NET stack settings](https://learn.microsoft.com/azure/azure-functions/dotnet-isolated-process-guide#deployment-requirements). Set `FUNCTIONS_WORKER_RUNTIME=dotnet-isolated` where required. For identity-based host storage, set:

```text
AzureWebJobsStorage__accountName=<host-storage-account>
AzureWebJobsStorage__credential=managedidentity
AzureWebJobsStorage__clientId=<function-user-assigned-managed-identity-client-id>
```

Don't leave an `AzureWebJobsStorage` connection string that overrides these settings. Configure [identity-based deployment storage](https://learn.microsoft.com/azure/azure-functions/flex-consumption-how-to#configure-deployment-settings) separately: select user-assigned managed identity authentication and the same identity, not a connection string. Host and deployment storage can share an account, but their authentication configuration is separate.

The Function doesn't load `.env`. Publish **only the Function project**, not the parent directory or the CLI configuration:

```powershell
Push-Location .\Function
try {
    func azure functionapp publish <function-app-name> --dotnet-isolated
}
finally {
    Pop-Location
}
```

### 3. Verify ingestion and synchronization

For a small test site, temporarily set `SHAREPOINT_INGESTION_SCHEDULE` to `0 */2 * * * *`. In the Azure portal, open **Functions** > **copy_site_documents** > **Monitor** and wait for a successful invocation.

Verify:

1. The first run logs `Site refresh: N files, M chunks, ...`, per-file document hashes, and skip counts, followed by `Site check completed; checkpoint saved.`
1. Counts match eligible documents across all libraries and nested folders. Investigate every failed or unexpectedly skipped file.
1. The private `<prefix>-state` container contains `checkpoint.json` with `scope`, per-drive `delta_links`, and numeric `last_full_refresh`. Don't print or share cursor values.
1. A second unchanged check logs `No content changes detected; the periodic permissions refresh isn't due.` and performs no enrichment or Search writes.
1. Add, update, and then delete a controlled source document, waiting for a successful check between operations. Confirm that retrieved content changes and deleted content stops appearing after Search indexing visibility catches up.
1. Test controlled permission changes separately, including a native SharePoint group and a user without a matching grant. Verify after the periodic full refresh; don't infer unchanged permissions from an unchanged delta result.

Restore the 15-minute schedule and ensure a full run fits the site's operational window. Don't treat an incomplete refresh or an empty/partial index during processing as successful end-to-end ingestion.

Default logs omit private source paths, document contents, bearer tokens, preauthenticated download URLs, and delta cursors. They include document hashes, failure types/statuses, and fixed skip reasons. Don't enable verbose HTTP diagnostics when processing private files.

### 4. Query as a delegated user

From the sample directory, with `QUERY` set to a question answerable from eligible source documents:

```powershell
dotnet run --project .\Cli -- query
```

Expected: a cited answer plus reference metadata. The CLI passes the signed-in user's Search token as `querySourceAuthorization`, requests activity and references, fails on activity errors or an uncited answer, and prints title/document URL source data. Source permission fields aren't included in citations.

If the index is still empty or Search writes aren't visible yet, wait for a successful refresh and rerun. Check user grants, native-group resolver consent/trust, model roles, and the question if retrieval produces no cited answer.

### 5. Clean up

Disable or stop the dedicated Function **before** deleting its index so its timer can't continue writing:

```powershell
dotnet run --project .\Cli -- cleanup --yes
```

Cleanup deletes only this prefix's knowledge base, knowledge source, and index; only HTTP 404 is treated as already absent. It doesn't delete the Function app, checkpoint container, hosting resources, identities, applications, or grants. Remove those separately when no longer needed. If reusing the prefix later, stop the Function and remove the old checkpoint intentionally so a recreated index receives an initial full rebuild.

## Logic Apps alternative

For workflow-oriented ingestion, consider [Azure Logic Apps integration with Azure AI Search](https://learn.microsoft.com/azure/search/search-how-to-index-logic-apps). Choose connectors and actions appropriate to your workload, and explicitly design permission propagation, source changes/deletions, checkpointing, and identity-based authentication. A workflow or push API doesn't automatically reproduce SharePoint ACL enforcement.
