// ContextColony on Azure Container Apps.
//
//   az group create -n rg-contextcolony -l westeurope
//   az deployment group create -g rg-contextcolony -f deploy/azure/main.bicep -p deploy/azure/main.parameters.json \
//     -p postgresAdminPassword=<strong-password>
//
// Resources: Log Analytics, Container Apps environment, user-assigned managed identity,
// Azure Database for PostgreSQL Flexible Server (vector + pg_trgm allow-listed), API Container App
// (external HTTPS ingress -> 8080), optional dedicated worker Container App, optional Azure Files
// share for the repository clone cache.

targetScope = 'resourceGroup'

@description('Azure region for all resources.')
param location string = resourceGroup().location

@description('Short prefix used in resource names (lowercase letters, digits, hyphens).')
@minLength(3)
@maxLength(16)
param namePrefix string = 'contextcolony'

@description('Container image to run. Replace OWNER with the GitHub user/organization that publishes it.')
param image string = 'ghcr.io/OWNER/contextcolony:latest'

@description('Optional private registry server (e.g. ghcr.io or myregistry.azurecr.io). Leave empty for public images.')
param registryServer string = ''

@description('Registry user name (for GHCR: a GitHub user; ignored when registryServer is empty).')
param registryUsername string = ''

@description('Registry password / token (for GHCR: a token with read:packages).')
@secure()
param registryPassword string = ''

@description('PostgreSQL administrator login.')
param postgresAdminLogin string = 'colonyadmin'

@description('PostgreSQL administrator password (letters and digits recommended, it is embedded in a connection string).')
@secure()
@minLength(12)
param postgresAdminPassword string

@description('PostgreSQL major version.')
@allowed([ '16', '17' ])
param postgresVersion string = '17'

@description('PostgreSQL compute SKU, e.g. Standard_B1ms (Burstable), Standard_D2ds_v5 (GeneralPurpose).')
param postgresSkuName string = 'Standard_B2s'

@description('PostgreSQL compute tier matching postgresSkuName.')
@allowed([ 'Burstable', 'GeneralPurpose', 'MemoryOptimized' ])
param postgresSkuTier string = 'Burstable'

@description('PostgreSQL storage size in GiB.')
param postgresStorageSizeGB int = 32

@description('Backup retention for PostgreSQL in days (7-35).')
@minValue(7)
@maxValue(35)
param postgresBackupRetentionDays int = 14

@description('Database name.')
param databaseName string = 'contextcolony'

@description('Public URL override (e.g. https://colony.example.com when you bind a custom domain). Empty = the Container App default URL.')
param publicUrl string = ''

@description('Deploy a dedicated worker Container App. When true, the API does not run background jobs.')
param deployWorker bool = true

@description('Minimum / maximum worker replicas.')
@minValue(1)
param workerMinReplicas int = 1
@minValue(1)
param workerMaxReplicas int = 3

@description('API replicas. Keep 1 unless sticky sessions are configured (SignalR and MCP sessions are per replica).')
@minValue(1)
param apiMinReplicas int = 1
@minValue(1)
param apiMaxReplicas int = 1

@description('Persist the repository clone cache on an Azure Files share. When false, clones live on ephemeral storage and are re-cloned after restarts (safe: all knowledge is in PostgreSQL).')
param useAzureFiles bool = false

@description('Optional unattended first-run admin (leave empty to use the onboarding wizard).')
param bootstrapAdminEmail string = ''
@secure()
param bootstrapAdminPassword string = ''

@description('Optional AI provider API keys, exposed to the app as environment variables (OPENAI_API_KEY, ...). Prefer storing keys in the dashboard (encrypted in the database).')
@secure()
param openAiApiKey string = ''
@secure()
param anthropicApiKey string = ''
@secure()
param geminiApiKey string = ''
@secure()
param azureOpenAiApiKey string = ''

@description('MCP tool calls per agent key per minute.')
param mcpRateLimitPerMinute int = 120

@description('Resource tags.')
param tags object = {
  application: 'contextcolony'
}

var suffix = uniqueString(resourceGroup().id, namePrefix)
var apiAppName = '${namePrefix}-api'
var workerAppName = '${namePrefix}-worker'
var postgresServerName = '${namePrefix}-pg-${suffix}'
var storageAccountName = take('cc${replace(namePrefix, '-', '')}${suffix}', 24)
var shareName = 'repos'
var envStorageName = 'repos'

// ---------------------------------------------------------------------------------------------
// Observability
// ---------------------------------------------------------------------------------------------
resource logAnalytics 'Microsoft.OperationalInsights/workspaces@2023-09-01' = {
  name: '${namePrefix}-logs-${suffix}'
  location: location
  tags: tags
  properties: {
    sku: { name: 'PerGB2018' }
    retentionInDays: 30
  }
}

// ---------------------------------------------------------------------------------------------
// Identity (used by the Container Apps; grant it access to Key Vault / ACR as needed)
// ---------------------------------------------------------------------------------------------
resource identity 'Microsoft.ManagedIdentity/userAssignedIdentities@2023-01-31' = {
  name: '${namePrefix}-id'
  location: location
  tags: tags
}

// ---------------------------------------------------------------------------------------------
// PostgreSQL Flexible Server + pgvector / pg_trgm
// ---------------------------------------------------------------------------------------------
resource postgres 'Microsoft.DBforPostgreSQL/flexibleServers@2024-08-01' = {
  name: postgresServerName
  location: location
  tags: tags
  sku: {
    name: postgresSkuName
    tier: postgresSkuTier
  }
  properties: {
    version: postgresVersion
    administratorLogin: postgresAdminLogin
    administratorLoginPassword: postgresAdminPassword
    storage: {
      storageSizeGB: postgresStorageSizeGB
      autoGrow: 'Enabled'
    }
    backup: {
      backupRetentionDays: postgresBackupRetentionDays
      geoRedundantBackup: 'Disabled'
    }
    highAvailability: {
      mode: 'Disabled'
    }
    network: {
      publicNetworkAccess: 'Enabled'
    }
    authConfig: {
      activeDirectoryAuth: 'Disabled'
      passwordAuth: 'Enabled'
    }
  }
}

// Extensions must be allow-listed before CREATE EXTENSION (run by the app's migrations).
resource postgresExtensions 'Microsoft.DBforPostgreSQL/flexibleServers/configurations@2024-08-01' = {
  parent: postgres
  name: 'azure.extensions'
  properties: {
    value: 'VECTOR,PG_TRGM'
    source: 'user-override'
  }
}

resource postgresDatabase 'Microsoft.DBforPostgreSQL/flexibleServers/databases@2024-08-01' = {
  parent: postgres
  name: databaseName
  properties: {
    charset: 'UTF8'
    collation: 'en_US.utf8'
  }
  dependsOn: [ postgresExtensions ]
}

// Allows connections from Azure services (including Container Apps). For stricter isolation,
// deploy the environment into a VNet and use private access instead (see README).
resource postgresFirewallAzure 'Microsoft.DBforPostgreSQL/flexibleServers/firewallRules@2024-08-01' = {
  parent: postgres
  name: 'AllowAzureServices'
  properties: {
    startIpAddress: '0.0.0.0'
    endIpAddress: '0.0.0.0'
  }
}

var connectionString = 'Host=${postgres.properties.fullyQualifiedDomainName};Port=5432;Database=${databaseName};Username=${postgresAdminLogin};Password=${postgresAdminPassword};SSL Mode=Require;Maximum Pool Size=50'

// ---------------------------------------------------------------------------------------------
// Optional Azure Files share for /data/repos
// ---------------------------------------------------------------------------------------------
resource storage 'Microsoft.Storage/storageAccounts@2023-05-01' = if (useAzureFiles) {
  name: storageAccountName
  location: location
  tags: tags
  kind: 'StorageV2'
  sku: { name: 'Standard_LRS' }
  properties: {
    minimumTlsVersion: 'TLS1_2'
    allowBlobPublicAccess: false
    supportsHttpsTrafficOnly: true
  }
}

resource fileService 'Microsoft.Storage/storageAccounts/fileServices@2023-05-01' = if (useAzureFiles) {
  parent: storage
  name: 'default'
}

resource share 'Microsoft.Storage/storageAccounts/fileServices/shares@2023-05-01' = if (useAzureFiles) {
  parent: fileService
  name: shareName
  properties: {
    shareQuota: 100
  }
}

// ---------------------------------------------------------------------------------------------
// Container Apps environment
// ---------------------------------------------------------------------------------------------
resource environment 'Microsoft.App/managedEnvironments@2024-03-01' = {
  name: '${namePrefix}-env'
  location: location
  tags: tags
  properties: {
    appLogsConfiguration: {
      destination: 'log-analytics'
      logAnalyticsConfiguration: {
        customerId: logAnalytics.properties.customerId
        sharedKey: logAnalytics.listKeys().primarySharedKey
      }
    }
    workloadProfiles: [
      {
        name: 'Consumption'
        workloadProfileType: 'Consumption'
      }
    ]
  }
}

resource environmentStorage 'Microsoft.App/managedEnvironments/storages@2024-03-01' = if (useAzureFiles) {
  parent: environment
  name: envStorageName
  properties: {
    azureFile: {
      accountName: storageAccountName
      accountKey: storage!.listKeys().keys[0].value
      shareName: shareName
      accessMode: 'ReadWrite'
    }
  }
  dependsOn: [ share ]
}

var effectivePublicUrl = empty(publicUrl) ? 'https://${apiAppName}.${environment.properties.defaultDomain}' : publicUrl

var registries = empty(registryServer) ? [] : [
  {
    server: registryServer
    username: registryUsername
    passwordSecretRef: 'registry-password'
  }
]

var secrets = concat(
  [
    { name: 'colony-db', value: connectionString }
  ],
  empty(registryServer) ? [] : [ { name: 'registry-password', value: registryPassword } ],
  empty(bootstrapAdminPassword) ? [] : [ { name: 'bootstrap-admin-password', value: bootstrapAdminPassword } ],
  empty(openAiApiKey) ? [] : [ { name: 'openai-api-key', value: openAiApiKey } ],
  empty(anthropicApiKey) ? [] : [ { name: 'anthropic-api-key', value: anthropicApiKey } ],
  empty(geminiApiKey) ? [] : [ { name: 'gemini-api-key', value: geminiApiKey } ],
  empty(azureOpenAiApiKey) ? [] : [ { name: 'azure-openai-api-key', value: azureOpenAiApiKey } ]
)

var commonEnv = concat(
  [
    { name: 'ConnectionStrings__Colony', secretRef: 'colony-db' }
    { name: 'App__PublicUrl', value: effectivePublicUrl }
    { name: 'Storage__RepositoriesPath', value: '/data/repos' }
    { name: 'Mcp__RateLimitPerMinute', value: string(mcpRateLimitPerMinute) }
    { name: 'ASPNETCORE_FORWARDEDHEADERS_ENABLED', value: 'true' }
    { name: 'OTEL_SERVICE_NAME', value: 'contextcolony' }
  ],
  empty(bootstrapAdminEmail) ? [] : [ { name: 'Auth__BootstrapAdminEmail', value: bootstrapAdminEmail } ],
  empty(bootstrapAdminPassword) ? [] : [ { name: 'Auth__BootstrapAdminPassword', secretRef: 'bootstrap-admin-password' } ],
  empty(openAiApiKey) ? [] : [ { name: 'OPENAI_API_KEY', secretRef: 'openai-api-key' } ],
  empty(anthropicApiKey) ? [] : [ { name: 'ANTHROPIC_API_KEY', secretRef: 'anthropic-api-key' } ],
  empty(geminiApiKey) ? [] : [ { name: 'GEMINI_API_KEY', secretRef: 'gemini-api-key' } ],
  empty(azureOpenAiApiKey) ? [] : [ { name: 'AZURE_OPENAI_API_KEY', secretRef: 'azure-openai-api-key' } ]
)

var dataVolume = useAzureFiles ? {
  name: 'repos'
  storageType: 'AzureFile'
  storageName: envStorageName
  // The image runs as uid/gid 1654 (non-root "app" user).
  mountOptions: 'uid=1654,gid=1654,dir_mode=0750,file_mode=0640,nobrl'
} : {
  name: 'repos'
  storageType: 'EmptyDir'
}

// ---------------------------------------------------------------------------------------------
// API (dashboard + REST + SignalR + MCP Streamable HTTP)
// ---------------------------------------------------------------------------------------------
resource api 'Microsoft.App/containerApps@2024-03-01' = {
  name: apiAppName
  location: location
  tags: tags
  identity: {
    type: 'UserAssigned'
    userAssignedIdentities: {
      '${identity.id}': {}
    }
  }
  properties: {
    environmentId: environment.id
    workloadProfileName: 'Consumption'
    configuration: {
      activeRevisionsMode: 'Single'
      ingress: {
        external: true
        targetPort: 8080
        transport: 'auto'
        allowInsecure: false
      }
      registries: registries
      secrets: secrets
    }
    template: {
      containers: [
        {
          name: 'api'
          image: image
          resources: {
            cpu: json('1.0')
            memory: '2Gi'
          }
          env: concat(commonEnv, [
            { name: 'Workers__Enabled', value: deployWorker ? 'false' : 'true' }
          ])
          volumeMounts: [
            { volumeName: 'repos', mountPath: '/data/repos' }
          ]
          probes: [
            {
              type: 'Startup'
              httpGet: { path: '/health/live', port: 8080 }
              initialDelaySeconds: 5
              periodSeconds: 5
              failureThreshold: 30
            }
            {
              type: 'Liveness'
              httpGet: { path: '/health/live', port: 8080 }
              periodSeconds: 30
              failureThreshold: 3
            }
            {
              type: 'Readiness'
              httpGet: { path: '/health/ready', port: 8080 }
              periodSeconds: 15
              failureThreshold: 3
            }
          ]
        }
      ]
      scale: {
        minReplicas: apiMinReplicas
        maxReplicas: apiMaxReplicas
      }
      volumes: [ dataVolume ]
    }
  }
  dependsOn: [ postgresDatabase, postgresFirewallAzure, environmentStorage ]
}

// ---------------------------------------------------------------------------------------------
// Worker (indexing, embeddings, consolidation, reevaluation). No ingress.
// ---------------------------------------------------------------------------------------------
resource worker 'Microsoft.App/containerApps@2024-03-01' = if (deployWorker) {
  name: workerAppName
  location: location
  tags: tags
  identity: {
    type: 'UserAssigned'
    userAssignedIdentities: {
      '${identity.id}': {}
    }
  }
  properties: {
    environmentId: environment.id
    workloadProfileName: 'Consumption'
    configuration: {
      activeRevisionsMode: 'Single'
      registries: registries
      secrets: secrets
    }
    template: {
      containers: [
        {
          name: 'worker'
          image: image
          command: [ 'dotnet', '/app/worker/ContextColony.Worker.dll' ]
          resources: {
            cpu: json('1.0')
            memory: '2Gi'
          }
          env: concat(commonEnv, [
            { name: 'Workers__Enabled', value: 'true' }
          ])
          volumeMounts: [
            { volumeName: 'repos', mountPath: '/data/repos' }
          ]
        }
      ]
      scale: {
        minReplicas: workerMinReplicas
        maxReplicas: workerMaxReplicas
      }
      volumes: [ dataVolume ]
    }
  }
  // The API applies database migrations on startup; start it first.
  dependsOn: [ api ]
}

output apiUrl string = effectivePublicUrl
output mcpUrl string = '${effectivePublicUrl}/mcp'
output apiFqdn string = api.properties.configuration.ingress.fqdn
output postgresServer string = postgres.properties.fullyQualifiedDomainName
output managedIdentityPrincipalId string = identity.properties.principalId
output managedIdentityClientId string = identity.properties.clientId
