# Deploying ContextColony to Azure Container Apps

This folder contains a Bicep template that deploys ContextColony as a shared, HTTPS-enabled
team server on [Azure Container Apps](https://learn.microsoft.com/azure/container-apps/).
Azure is one supported option; the platform is cloud-agnostic (see [../vps/README.md](../vps/README.md)
for any Docker host).

## What gets deployed

| Resource | Purpose |
|---|---|
| Log Analytics workspace | Container logs (structured JSON from the app) |
| Container Apps environment (Consumption) | Hosts the apps |
| User-assigned managed identity | Attached to both apps; grant it Key Vault / ACR access if you use them |
| Azure Database for PostgreSQL Flexible Server | All ContextColony data. `vector` and `pg_trgm` are allow-listed via the `azure.extensions` server parameter; the app's migrations create them |
| Container App `<prefix>-api` | Dashboard, REST API, SignalR, MCP Streamable HTTP (`/mcp`). External HTTPS ingress to port 8080, health probes on `/health/live` and `/health/ready` |
| Container App `<prefix>-worker` (optional, default on) | Background jobs: indexing, embeddings, consolidation, reevaluation. No ingress. Runs `dotnet /app/worker/ContextColony.Worker.dll` from the same image |
| Storage account + Azure Files share (optional, default off) | Persistent clone cache for remote repositories at `/data/repos` |

Secrets (database connection string, optional bootstrap admin password, optional AI provider keys,
optional registry password) are stored as Container App secrets and referenced from environment
variables; they never appear in plain text in the app configuration.

**Repository clone cache.** Remote repositories are cloned into `/data/repos`. By default this is
ephemeral storage: after a restart or new revision, repositories are re-cloned on the next sync.
That is safe because every piece of knowledge, index data and setting lives in PostgreSQL. Set
`useAzureFiles=true` if you index very large repositories and want to avoid re-cloning.
Local-folder repositories (`/repos/...`) are a local Docker feature and are not available here;
register GitHub, Azure DevOps or generic Git repositories instead.

## Prerequisites

- Azure CLI 2.60+ (`az version`) with Bicep (`az bicep install`)
- A resource group and permission to create the resources above
- A published image. Releases are pushed to `ghcr.io/OWNER/contextcolony:<version>` by the release
  workflow (replace `OWNER` with the GitHub user/organization that publishes the image). If the
  package is private, pass `registryServer=ghcr.io`, `registryUsername` and a `registryPassword`
  token with `read:packages`.

## Deploy

```bash
az login
az group create --name rg-contextcolony --location westeurope

# Edit main.parameters.json first (image, sizes, worker on/off, ...).
az deployment group create \
  --resource-group rg-contextcolony \
  --template-file deploy/azure/main.bicep \
  --parameters deploy/azure/main.parameters.json \
  --parameters postgresAdminPassword="$(openssl rand -base64 36 | tr -dc 'A-Za-z0-9' | head -c 32)"
```

PowerShell:

```powershell
$pw = -join ((48..57) + (65..90) + (97..122) | Get-Random -Count 32 | ForEach-Object { [char]$_ })
az deployment group create `
  --resource-group rg-contextcolony `
  --template-file deploy/azure/main.bicep `
  --parameters deploy/azure/main.parameters.json `
  --parameters postgresAdminPassword=$pw
```

Keep the generated password in your secret store; you need it for manual database access and
restores.

Optional parameters you can add with `--parameters name=value`:

| Parameter | Default | Notes |
|---|---|---|
| `image` | `ghcr.io/OWNER/contextcolony:latest` | Pin a version tag in production |
| `deployWorker` | `true` | `false` runs background jobs inside the API app |
| `workerMinReplicas` / `workerMaxReplicas` | `1` / `3` | Jobs are claimed with `FOR UPDATE SKIP LOCKED`, so replicas never process the same job |
| `apiMinReplicas` / `apiMaxReplicas` | `1` / `1` | Keep the API at one replica unless you configure session affinity: SignalR connections and MCP sessions are held per replica |
| `useAzureFiles` | `false` | Persistent clone cache |
| `publicUrl` | Container App URL | Set to `https://colony.example.com` after binding a custom domain |
| `bootstrapAdminEmail` / `bootstrapAdminPassword` | empty | Unattended creation of the first admin account |
| `openAiApiKey`, `anthropicApiKey`, `geminiApiKey`, `azureOpenAiApiKey` | empty | Exposed as `OPENAI_API_KEY` etc. Alternatively store keys in the dashboard (encrypted in the database) |
| `postgresSkuName` / `postgresSkuTier` | `Standard_B2s` / `Burstable` | Use GeneralPurpose for larger teams |
| `mcpRateLimitPerMinute` | `120` | Per agent key |

The deployment outputs `apiUrl` and `mcpUrl`:

```bash
az deployment group show -g rg-contextcolony -n main --query properties.outputs
```

Open `apiUrl`, complete onboarding (or sign in with the bootstrap admin), register repositories and
create agent keys. Engineers connect with:

```bash
claude mcp add --transport http contextcolony https://<api-fqdn>/mcp \
  --header "Authorization: Bearer <YOUR_API_KEY>"
```

Database migrations are applied automatically when the API starts.

## Custom domain and HTTPS

Container Apps ingress serves HTTPS with a managed certificate for the default `*.azurecontainerapps.io`
host. For your own domain:

```bash
az containerapp hostname add -g rg-contextcolony -n contextcolony-api --hostname colony.example.com
az containerapp hostname bind -g rg-contextcolony -n contextcolony-api --hostname colony.example.com \
  --environment contextcolony-env --validation-method CNAME
```

Then redeploy with `--parameters publicUrl=https://colony.example.com` so generated links,
webhook URLs and agent setup snippets use the custom domain.

## Upgrades

```bash
az containerapp update -g rg-contextcolony -n contextcolony-api    --image ghcr.io/OWNER/contextcolony:<new-version>
az containerapp update -g rg-contextcolony -n contextcolony-worker --image ghcr.io/OWNER/contextcolony:<new-version>
```

Update the API first (it applies migrations), then the worker. Or change `image` in
`main.parameters.json` and re-run the deployment.

## Backups

Azure Database for PostgreSQL takes automatic backups (`postgresBackupRetentionDays`, default 14)
with point-in-time restore (`az postgres flexible-server restore`). For portable logical backups:

```bash
pg_dump "host=<server>.postgres.database.azure.com port=5432 dbname=contextcolony user=colonyadmin sslmode=require" \
  -Fc --no-owner --no-privileges -f contextcolony.dump
```

Your client IP must be allowed in the server firewall
(`az postgres flexible-server firewall-rule create ...`). The backup contains everything, including the
Data Protection keys that encrypt stored credentials: protect it like a secret. See
[../../docs/operations.md](../../docs/operations.md).

## Hardening

- The template allows connections to PostgreSQL from Azure services (`0.0.0.0` firewall rule) and
  requires TLS. For stricter isolation deploy the Container Apps environment into a VNet and use
  PostgreSQL private access (VNet integration) instead.
- Restrict ingress with IP restrictions (`az containerapp ingress access-restriction set`) if the server
  only serves your corporate network.
- Move secrets to Azure Key Vault and reference them from the Container Apps using the managed
  identity (`keyVaultUrl` + `identity` on each secret).
- Pin the image to a version tag (or digest) rather than `latest`.

## Remove

```bash
az group delete --name rg-contextcolony
```
