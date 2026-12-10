targetScope = 'resourceGroup'

@description('Azure region for Container Apps and Log Analytics.')
param location string = resourceGroup().location

@description('Azure region for Azure SQL (cmdemo1 uses centralus due to subscription regional SQL rules).')
param sqlLocation string = 'centralus'

@description('Full container image reference in ACR (acrcmdemo1chu4gq.azurecr.io/cmdemo1/digitaltwin:<tag>).')
param containerImage string

@description('ACR login server.')
param acrServer string = 'acrcmdemo1chu4gq.azurecr.io'

@description('ACR username (admin user enabled via Contributor).')
param acrUsername string = 'acrcmdemo1chu4gq'

@secure()
param acrPassword string

@description('Service principal object ID granted Key Vault secret access policy.')
param deployerObjectId string = deployer().objectId

@secure()
param sqlAdminPassword string

param azureClientId string
@secure()
param azureClientSecret string
param azureTenantId string
param azureSubscriptionId string
param octopusUrl string
@secure()
param octopusApiKey string
@secure()
param gitHubPat string
@secure()
param webhookSecret string
@secure()
param twinApiKey string

@description('Intake queue: AzureServiceBus (needs deployServiceBus) or SqlServer, the fallback in the twin database. Set SqlServer to switch back without removing the namespace.')
@allowed([
  'AzureServiceBus'
  'SqlServer'
])
param intakeTransport string = 'AzureServiceBus'

@description('Deploy the twin\'s Service Bus namespace (sb-<slug>-twin, Standard) with the twin-intake queue. Requires Microsoft.ServiceBus to be registered in the subscription.')
param deployServiceBus bool = true

@description('How the twin authenticates to Service Bus when deployServiceBus is true: ManagedIdentity (needs roleAssignments/write) or SharedAccessKey (Contributor-compatible).')
@allowed([
  'ManagedIdentity'
  'SharedAccessKey'
])
param serviceBusAuth string = 'SharedAccessKey'

@description('Archive raw intake events older than the retention window as compressed daily files in a private Blob container.')
param deployArchive bool = true

@description('Incoming-webhook URL for alerts (Teams or Slack). Empty (default) keeps alerts off.')
@secure()
param alertWebhookUrl string = ''

@description('Alert payload format for the webhook.')
@allowed([
  'Slack'
  'Teams'
  'Generic'
])
param alertFormat string = 'Slack'

@description('Days raw intake events stay in SQL before they move to the archive.')
param retentionDays int = 30

@description('Size budget for the raw intake table in SQL (MB): above it, the oldest complete days are archived early.')
param retentionMaxRawMb int = 350

@description('Days of raw archive day files kept (ADR-065): older files are deleted, so a rebuild replays a bounded raw history. 0 keeps all.')
param retentionArchiveDays int = 2

@description('Days of event journal kept whole in SQL; older days move to the archive with end-of-day state checkpoints (ADR-035).')
param journalRetentionDays int = 14

@description('Size budget for the event journal in SQL (MB): above it, the oldest complete days are archived early.')
param journalMaxMb int = 250

@description('Short name of the observed system; names every twin resource (log-<slug>-twin, ca-<slug>-twin, ...). Changing it on an existing deployment creates new resources.')
param systemSlug string = 'cmdemo1'

@description('Platform tag on every twin resource.')
param platformTag string = 'clear-measure'

@description('Platform definition JSON for a platform other than cmdemo1 (see docs/setup/README.md). Empty observes cmdemo1.')
param platformJson string = ''

@description('The twin databases stay on Basic (5 DTU, 2 GB; decided Nov 22, 2026): this template only ever sets Basic. false leaves an existing database untouched (deploy-twin.sh passes it for prod while prod is off Basic, so a release neither keeps that tier by setting it nor shrinks it without a decision).')
param manageSqlDatabaseTier bool = true

@description('The twin\'s own environment (#77). prod is the live twin (names unchanged). tdd, uat and staging test a release first (the system lifecycle tdd -> uat -> staging -> prod): their own Container App, Basic database and intake queue, scale to zero, no archive, no polling or live webhooks.')
@allowed([
  'tdd'
  'uat'
  'staging'
  'prod'
])
param environmentName string = 'prod'

@description('ADR-055: this instance mirrors live (polls, takes webhooks): every environment of every watched system, whatever stage the twin itself is deployed to. false (default since the cost decision of Dec 9 2026): release-proving only in tdd, uat and staging (no polling or webhooks, scales to zero); prod always keeps one replica.')
param mirrorEnvironment bool = false

var compactSlug = replace(toLower(systemSlug), '-', '')
@description('Suffix of the globally named resources (Key Vault, SQL server, storage). Empty: derived from the resource group. deploy-twin.sh passes the existing one, so the names stay the same after an in-place move to another resource group (#74).')
@minLength(0)
@maxLength(5)
param nameSuffix string = ''

var suffix = empty(nameSuffix) ? take(uniqueString(subscription().id, resourceGroup().id, '${systemSlug}-twin'), 5) : nameSuffix
var tags = {
  system: systemSlug
  platform: platformTag
  purpose: 'digital-twin'
  layer: 'platform-observer'
}

var isProd = environmentName == 'prod'
var envSuffix = isProd ? '' : '-${environmentName}'
var deployArchiveHere = deployArchive && isProd
// A mirroring tdd or uat twin polls and takes webhooks, so its raw events need the archive too: its own container in the
// prod twin's storage account (which this deploy only reads).
var archiveForEnvironment = deployArchive && !isProd && mirrorEnvironment
var archiveHere = deployArchiveHere || archiveForEnvironment
var logName = 'log-${systemSlug}-twin'
var caeName = 'cae-${systemSlug}-twin'
var appName = 'ca-${systemSlug}-twin${envSuffix}'
var kvName = take('kv${compactSlug}twin${suffix}', 24)
var sqlServerName = 'sql-${systemSlug}-twin-${suffix}'
var sqlDbName = 'sqldb-${systemSlug}-twin${envSuffix}'
var intakeQueueName = 'twin-intake${envSuffix}'
var sqlAdminLogin = 'twinadmin'
var sqlConnectionString = 'Server=tcp:${sqlServerName}${az.environment().suffixes.sqlServerHostname},1433;Database=${sqlDbName};User ID=${sqlAdminLogin};Password=${sqlAdminPassword};Encrypt=True;TrustServerCertificate=False;Connection Timeout=30;'

resource logWorkspace 'Microsoft.OperationalInsights/workspaces@2023-09-01' = {
  name: logName
  location: location
  tags: tags
  properties: {
    sku: {
      name: 'PerGB2018'
    }
    retentionInDays: 30
    // Cost (Jeffrey, Dec 9 2026): at most 1 GB a day is ingested; above it the day's logs are dropped until midnight UTC.
    workspaceCapping: {
      dailyQuotaGb: 1
    }
  }
}

resource managedEnvironment 'Microsoft.App/managedEnvironments@2024-03-01' = {
  name: caeName
  location: location
  tags: tags
  properties: {
    appLogsConfiguration: {
      destination: 'log-analytics'
      logAnalyticsConfiguration: {
        customerId: logWorkspace.properties.customerId
        sharedKey: logWorkspace.listKeys().primarySharedKey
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

// Access-policy Key Vault avoids Microsoft.Authorization/roleAssignments/write (Contributor-compatible)
resource keyVault 'Microsoft.KeyVault/vaults@2023-07-01' = {
  name: kvName
  location: location
  tags: tags
  properties: {
    sku: {
      family: 'A'
      name: 'standard'
    }
    tenantId: subscription().tenantId
    enableRbacAuthorization: false
    enableSoftDelete: true
    softDeleteRetentionInDays: 7
    accessPolicies: [
      {
        tenantId: subscription().tenantId
        objectId: deployerObjectId
        permissions: {
          secrets: ['get', 'list', 'set']
        }
      }
    ]
  }
}

resource sqlPasswordSecret 'Microsoft.KeyVault/vaults/secrets@2023-07-01' = {
  parent: keyVault
  name: 'sql-admin-password'
  properties: {
    value: sqlAdminPassword
  }
}

resource sqlServer 'Microsoft.Sql/servers@2023-08-01' = {
  name: sqlServerName
  location: sqlLocation
  tags: tags
  properties: {
    administratorLogin: sqlAdminLogin
    administratorLoginPassword: sqlAdminPassword
    minimalTlsVersion: '1.2'
    publicNetworkAccess: 'Enabled'
  }
}

resource allowAzureServices 'Microsoft.Sql/servers/firewallRules@2023-08-01' = {
  parent: sqlServer
  name: 'AllowAllWindowsAzureIps'
  properties: {
    startIpAddress: '0.0.0.0'
    endIpAddress: '0.0.0.0'
  }
}

// Basic (5 DTU, 2 GB, fixed ~$5/mo) is always-on: avoids Serverless free-tier auto-pause lockout under continuous 45-60s polling.
resource sqlDatabase 'Microsoft.Sql/servers/databases@2023-08-01' = if (manageSqlDatabaseTier) {
  parent: sqlServer
  name: sqlDbName
  location: sqlLocation
  tags: tags
  sku: {
    name: 'Basic'
    tier: 'Basic'
  }
  properties: {
    maxSizeBytes: 2147483648
  }
}

var archiveAccountName = take('st${compactSlug}twin${suffix}', 24)
var archiveContainerName = 'raw-intake-archive${envSuffix}'

resource archiveAccount 'Microsoft.Storage/storageAccounts@2023-05-01' = if (deployArchiveHere) {
  name: archiveAccountName
  location: location
  tags: tags
  sku: {
    name: 'Standard_LRS'
  }
  kind: 'StorageV2'
  properties: {
    accessTier: 'Cool'
    minimumTlsVersion: 'TLS1_2'
    supportsHttpsTrafficOnly: true
    allowBlobPublicAccess: false
  }
}

resource archiveBlobService 'Microsoft.Storage/storageAccounts/blobServices@2023-05-01' = if (deployArchiveHere) {
  parent: archiveAccount
  name: 'default'
}

resource archiveContainer 'Microsoft.Storage/storageAccounts/blobServices/containers@2023-05-01' = if (deployArchiveHere) {
  parent: archiveBlobService
  name: archiveContainerName
  properties: {
    publicAccess: 'None'
  }
}

resource archiveAccountExisting 'Microsoft.Storage/storageAccounts@2023-05-01' existing = if (archiveForEnvironment) {
  name: archiveAccountName
}

resource archiveBlobServiceExisting 'Microsoft.Storage/storageAccounts/blobServices@2023-05-01' existing = if (archiveForEnvironment) {
  parent: archiveAccountExisting
  name: 'default'
}

resource archiveContainerEnvironment 'Microsoft.Storage/storageAccounts/blobServices/containers@2023-05-01' = if (archiveForEnvironment) {
  parent: archiveBlobServiceExisting
  name: archiveContainerName
  properties: {
    publicAccess: 'None'
  }
}

// Shared key via listKeys (Contributor-compatible: no role assignment needed); passed only as a Container App secret.
var archiveConnectionString = deployArchiveHere
  ? 'DefaultEndpointsProtocol=https;AccountName=${archiveAccountName};AccountKey=${archiveAccount!.listKeys().keys[0].value};EndpointSuffix=${environment().suffixes.storage}'
  : archiveForEnvironment
  ? 'DefaultEndpointsProtocol=https;AccountName=${archiveAccountName};AccountKey=${archiveAccountExisting!.listKeys().keys[0].value};EndpointSuffix=${environment().suffixes.storage}'
  : ''

var archiveSecrets = archiveHere ? [{ name: 'archive-connection', value: archiveConnectionString }] : []

var archiveEnv = archiveHere
  ? [
      { name: 'Twin__Archive__Provider', value: 'AzureBlob' }
      { name: 'Twin__Archive__Container', value: archiveContainerName }
      { name: 'Twin__Archive__ConnectionString', secretRef: 'archive-connection' }
      { name: 'Twin__Retention__Days', value: string(retentionDays) }
      { name: 'Twin__Retention__MaxRawMb', value: string(retentionMaxRawMb) }
      { name: 'Twin__Retention__ArchiveDays', value: string(retentionArchiveDays) }
      { name: 'Twin__JournalRetention__Days', value: string(journalRetentionDays) }
      { name: 'Twin__JournalRetention__MaxJournalMb', value: string(journalMaxMb) }
    ]
  : [
      { name: 'Twin__Archive__Provider', value: 'None' }
    ]

var alertSecrets = empty(alertWebhookUrl) ? [] : [{ name: 'alert-webhook-url', value: alertWebhookUrl }]
var alertEnv = concat([{ name: 'Twin__Alerts__Format', value: alertFormat }], empty(alertWebhookUrl) ? [] : [{ name: 'Twin__Alerts__WebhookUrl', secretRef: 'alert-webhook-url' }])

var twinIdentityName = 'id-${systemSlug}-twin'
var serviceBusNamespaceName = 'sb-${systemSlug}-twin'
var platformEnv = empty(platformJson) ? [] : [{ name: 'Twin__Platform__Json', value: platformJson }]

module serviceBus 'servicebus.bicep' = if (deployServiceBus) {
  name: 'deploy-${systemSlug}-twin-servicebus${envSuffix}'
  params: {
    location: location
    namespaceName: serviceBusNamespaceName
    queueName: intakeQueueName
    identityName: twinIdentityName
    tags: tags
    auth: serviceBusAuth
  }
}

var intakeOnServiceBus = deployServiceBus && intakeTransport == 'AzureServiceBus'
var serviceBusUsesKey = intakeOnServiceBus && serviceBusAuth == 'SharedAccessKey'

resource serviceBusAppRule 'Microsoft.ServiceBus/namespaces/authorizationRules@2024-01-01' existing = if (serviceBusUsesKey) {
  name: '${serviceBusNamespaceName}/twin-intake-app'
  dependsOn: [
    serviceBus
  ]
}

var serviceBusSecrets = serviceBusUsesKey ? [{ name: 'servicebus-connection', value: serviceBusAppRule!.listKeys().primaryConnectionString }] : []

var intakeEnv = serviceBusUsesKey
  ? [
      { name: 'Twin__Messaging__Transport', value: 'AzureServiceBus' }
      { name: 'Twin__Messaging__ServiceBusConnectionString', secretRef: 'servicebus-connection' }
      { name: 'Twin__Messaging__QueueName', value: intakeQueueName }
    ]
  : intakeOnServiceBus
  ? [
      { name: 'Twin__Messaging__Transport', value: 'AzureServiceBus' }
      { name: 'Twin__Messaging__ServiceBusNamespace', value: serviceBus!.outputs.namespaceFqdn }
      { name: 'Twin__Messaging__ManagedIdentityClientId', value: serviceBus!.outputs.identityClientId }
      { name: 'Twin__Messaging__QueueName', value: intakeQueueName }
    ]
  : [
      { name: 'Twin__Messaging__Transport', value: 'SqlServer' }
    ]

// ADR-055: every instance mirrors every environment of every watched system; Twin__EnvironmentName is only the stage the
// twin itself runs in (reported by /health as deployStage). Without live mirroring, tdd and uat only prove a release:
// no polling, no follow-up refreshes, no live webhooks. Mirroring tdd and uat poll GitHub less often than prod, because
// the three instances share one GitHub token and its hourly quota (webhooks carry the news; polls are the backstop).
// Cost (Jeffrey, Dec 9 2026): console logs at Warning (errors and warnings kept; EF Core SQL text and HttpClient
// request lines at Information were most of log-cmdemo1-twin's ingestion), and the health probe of the watched apps
// once an hour, so the apps it probes can scale to zero between reads.
var loggingEnv = [
  { name: 'Logging__LogLevel__Default', value: 'Warning' }
  { name: 'Logging__LogLevel__Microsoft.Hosting.Lifetime', value: 'Information' }
  { name: 'Twin__ProbeIntervalSeconds', value: '3600' }
]

var environmentEnv = concat(loggingEnv, [
  { name: 'Twin__EnvironmentName', value: environmentName }
], isProd ? [] : mirrorEnvironment ? [
  { name: 'Twin__GitHubPollSeconds', value: '1800' }
  { name: 'Twin__GitHubBoardPollSeconds', value: '900' }
] : [
  { name: 'Twin__EnableBackgroundWorkers', value: 'false' }
])

var twinPublicUrl = 'https://${appName}.${managedEnvironment.properties.defaultDomain}'

resource twinApp 'Microsoft.App/containerApps@2025-01-01' = {
  name: appName
  location: location
  tags: tags
  dependsOn: [
    sqlDatabase
    allowAzureServices
    archiveContainer
    // archiveContainerEnvironment is not listed: with mirrorEnvironment false (tdd, uat, staging since ADR-070) it is not
    // deployed, and ARM refuses a dependsOn on it ("not defined in the template"). The app only needs its connection string.
  ]
  identity: intakeOnServiceBus && serviceBusAuth == 'ManagedIdentity'
    ? {
        type: 'UserAssigned'
        userAssignedIdentities: {
          '${resourceId('Microsoft.ManagedIdentity/userAssignedIdentities', twinIdentityName)}': {}
        }
      }
    : {
        type: 'None'
      }
  properties: {
    environmentId: managedEnvironment.id
    workloadProfileName: 'Consumption'
    configuration: {
      activeRevisionsMode: 'Single'
      ingress: {
        external: true
        targetPort: 8080
        transport: 'auto'
        allowInsecure: false
      }
      registries: [
        {
          server: acrServer
          username: acrUsername
          passwordSecretRef: 'acr-password'
        }
      ]
      secrets: concat([
        { name: 'acr-password', value: acrPassword }
        #disable-next-line use-secure-value-for-secure-inputs
        { name: 'twin-db-connection', value: sqlConnectionString }
        { name: 'azure-client-secret', value: azureClientSecret }
        { name: 'octopus-api-key', value: octopusApiKey }
        { name: 'gh-pat', value: gitHubPat }
        { name: 'webhook-secret', value: webhookSecret }
        { name: 'twin-api-key', value: twinApiKey }
      ], archiveSecrets, serviceBusSecrets, alertSecrets)
    }
    template: {
      containers: [
        {
          name: 'twin'
          image: containerImage
          resources: {
            cpu: isProd ? json('1.0') : json('0.5')
            memory: isProd ? '2Gi' : '1Gi'
          }
          env: concat([
            { name: 'ASPNETCORE_URLS', value: 'http://+:8080' }
            { name: 'AZURE_CLIENT_ID', value: azureClientId }
            { name: 'AZURE_TENANT_ID', value: azureTenantId }
            { name: 'AZURE_SUBSCRIPTION_ID', value: azureSubscriptionId }
            { name: 'OCTOPUS_URL', value: octopusUrl }
            { name: 'TWIN_PUBLIC_URL', value: twinPublicUrl }
            { name: 'ConnectionStrings__TwinDb', secretRef: 'twin-db-connection' }
            { name: 'AZURE_CLIENT_SECRET', secretRef: 'azure-client-secret' }
            { name: 'OCTOPUS_API_KEY', secretRef: 'octopus-api-key' }
            { name: 'GH_PAT', secretRef: 'gh-pat' }
            { name: 'WEBHOOK_SECRET', secretRef: 'webhook-secret' }
            { name: 'TWIN_API_KEY', secretRef: 'twin-api-key' }
          ], intakeEnv, archiveEnv, alertEnv, platformEnv, environmentEnv)
          probes: [
            {
              type: 'Startup'
              httpGet: { path: '/_healthcheck', port: 8080 }
              initialDelaySeconds: 5
              periodSeconds: 5
              timeoutSeconds: 5
              // Up to ~7.5 min: first-time Wolverine schema migration is slow on the Basic tier database.
              failureThreshold: 90
            }
            {
              type: 'Readiness'
              httpGet: { path: '/_healthcheck', port: 8080 }
              periodSeconds: 15
              timeoutSeconds: 5
              failureThreshold: 4
            }
            {
              type: 'Liveness'
              httpGet: { path: '/_healthcheck', port: 8080 }
              initialDelaySeconds: 20
              periodSeconds: 30
              timeoutSeconds: 10
              failureThreshold: 5
            }
          ]
        }
      ]
      // A mirroring instance polls, so it keeps one replica; release-proving tdd and uat scale to zero between releases.
      scale: {
        minReplicas: isProd || mirrorEnvironment ? 1 : 0
        maxReplicas: 1
      }
    }
  }
}

output twinAppName string = twinApp.name
output twinFqdn string = twinApp.properties.configuration.ingress.fqdn
output twinUrl string = 'https://${twinApp.properties.configuration.ingress.fqdn}'
output managedEnvironmentName string = managedEnvironment.name
output keyVaultName string = keyVault.name
output sqlServerName string = sqlServer.name
output sqlDatabaseName string = sqlDbName
output archiveAccountName string = archiveHere ? archiveAccountName : ''
output intakeTransport string = intakeOnServiceBus ? 'AzureServiceBus' : 'SqlServer'
