// The API and its two jobs, all running the same image in the shared Container Apps environment.
//
//   ca-qrpos-api          public HTTPS; the cashier pages, the customer page and the gateway call it
//   job-qrpos-migrate     started by each deployment: applies migrations, grants the API its rows
//   job-qrpos-background  every 5 minutes: expires forgotten payments and retries webhooks
//
// The API scales to zero when nobody calls it. While it runs it does the background work itself
// every few seconds; the scheduled job covers the time it is asleep (see BackgroundPass.cs).

param location string
param tags object

@description('Image tag to run, for example sha-<commit>. CI publishes one per commit on main.')
param imageTag string

param imageRepository string = 'ghcr.io/aleksacavic1996/qr-pos-api'

@description('Resource id of the shared Container Apps environment (in the webhook processor\'s group).')
param environmentId string

param apiIdentityId string
param apiIdentityName string
param apiPrincipalId string
param apiClientId string
param migratorIdentityId string
param migratorIdentityName string
param migratorClientId string

@description('Principal id of the identity GitHub Actions deploys with.')
param deployPrincipalId string

param postgresHost string
param databaseName string

@description('Address of the customer and cashier pages, without a trailing slash.')
param webUrl string

@description('The webhook processor\'s endpoint that receives payment events.')
param webhookUrl string

param signingSecretUri string
param tokenSecretUri string
param passwordSecretUri string
param jwtSecretUri string
param terminalSecretUri string

param terminalId string = 'term-01'
param terminalName string = 'Demo prodavnica'

var image = '${imageRepository}:${imageTag}'

// No password in any of these: the user name is the identity and the password is an access token.
var apiConnectionString = 'Host=${postgresHost};Port=5432;Database=${databaseName};Username=${apiIdentityName};SSL Mode=Require'
var migratorConnectionString = 'Host=${postgresHost};Port=5432;Database=${databaseName};Username=${migratorIdentityName};SSL Mode=Require'

// Container Apps reads these from Key Vault with the API's identity; the values never pass through
// the template or the pipeline.
var apiSecrets = [
  { name: 'payment-token-secret', keyVaultUrl: tokenSecretUri, identity: apiIdentityId }
  { name: 'cashier-password', keyVaultUrl: passwordSecretUri, identity: apiIdentityId }
  { name: 'cashier-jwt-key', keyVaultUrl: jwtSecretUri, identity: apiIdentityId }
  { name: 'terminal-secret', keyVaultUrl: terminalSecretUri, identity: apiIdentityId }
  { name: 'webhook-signing-secret', keyVaultUrl: signingSecretUri, identity: apiIdentityId }
]

// What the API and the background job both need: the database and webhook delivery.
var commonEnv = [
  { name: 'ConnectionStrings__Postgres', value: apiConnectionString }
  { name: 'Postgres__UseManagedIdentity', value: 'true' }
  { name: 'AZURE_CLIENT_ID', value: apiClientId }
  { name: 'Database__MigrateOnStartup', value: 'false' }
  { name: 'Webhooks__Url', value: webhookUrl }
  { name: 'Webhooks__SigningSecret', secretRef: 'webhook-signing-secret' }
  // Every webhook request otherwise writes four lines; failures are still logged by the dispatcher.
  { name: 'Logging__LogLevel__System.Net.Http.HttpClient', value: 'Warning' }
]

resource api 'Microsoft.App/containerApps@2025-01-01' = {
  name: 'ca-qrpos-api'
  location: location
  tags: tags
  identity: {
    type: 'UserAssigned'
    userAssignedIdentities: {
      '${apiIdentityId}': {}
    }
  }
  properties: {
    environmentId: environmentId
    workloadProfileName: 'Consumption'
    configuration: {
      activeRevisionsMode: 'Single'
      ingress: {
        external: true
        targetPort: 8080
        transport: 'auto'
        allowInsecure: false
      }
      secrets: apiSecrets
    }
    template: {
      containers: [
        {
          name: 'api'
          image: image
          resources: {
            cpu: json('0.25')
            memory: '0.5Gi'
          }
          env: concat(commonEnv, [
            { name: 'Payments__TokenSecret', secretRef: 'payment-token-secret' }
            { name: 'Payments__PayUrlBase', value: '${webUrl}/p/' }
            { name: 'Cashier__Password', secretRef: 'cashier-password' }
            { name: 'Cashier__JwtSigningKey', secretRef: 'cashier-jwt-key' }
            { name: 'Cors__Origins__0', value: webUrl }
            { name: 'Terminals__0__Id', value: terminalId }
            { name: 'Terminals__0__Name', value: terminalName }
            { name: 'Terminals__0__Secret', secretRef: 'terminal-secret' }
            // Rate limits per caller need the caller's address, which the ingress passes in X-Forwarded-For.
            { name: 'ForwardedHeaders__Enabled', value: 'true' }
            // Health probes run every 30 seconds; without this each one writes several log lines.
            { name: 'Logging__LogLevel__Microsoft.AspNetCore', value: 'Warning' }
          ])
          probes: [
            {
              type: 'Liveness'
              httpGet: {
                path: '/health/live'
                port: 8080
              }
              periodSeconds: 30
            }
            {
              type: 'Readiness'
              httpGet: {
                path: '/health/ready'
                port: 8080
              }
              periodSeconds: 30
              timeoutSeconds: 5
            }
          ]
        }
      ]
      scale: {
        minReplicas: 0
        // One replica: the rate limits are counted in memory, so a second replica would double them.
        // The gateway polls once a second, which is far below what one replica handles.
        maxReplicas: 1
      }
    }
  }
}

resource migrateJob 'Microsoft.App/jobs@2025-01-01' = {
  name: 'job-qrpos-migrate'
  location: location
  tags: tags
  identity: {
    type: 'UserAssigned'
    userAssignedIdentities: {
      '${migratorIdentityId}': {}
    }
  }
  properties: {
    environmentId: environmentId
    workloadProfileName: 'Consumption'
    configuration: {
      triggerType: 'Manual'
      replicaTimeout: 300
      replicaRetryLimit: 0
      manualTriggerConfig: {
        parallelism: 1
        replicaCompletionCount: 1
      }
    }
    template: {
      containers: [
        {
          name: 'migrate'
          image: image
          args: ['migrate']
          resources: {
            cpu: json('0.25')
            memory: '0.5Gi'
          }
          env: [
            { name: 'ConnectionStrings__Postgres', value: migratorConnectionString }
            { name: 'Postgres__UseManagedIdentity', value: 'true' }
            { name: 'AZURE_CLIENT_ID', value: migratorClientId }
            // The role the API signs in as, and the identity behind it.
            { name: 'Database__AppRole', value: apiIdentityName }
            { name: 'Database__AppRoleObjectId', value: apiPrincipalId }
          ]
        }
      ]
    }
  }
}

resource backgroundJob 'Microsoft.App/jobs@2025-01-01' = {
  name: 'job-qrpos-background'
  location: location
  tags: tags
  identity: {
    type: 'UserAssigned'
    userAssignedIdentities: {
      '${apiIdentityId}': {}
    }
  }
  properties: {
    environmentId: environmentId
    workloadProfileName: 'Consumption'
    configuration: {
      triggerType: 'Schedule'
      replicaTimeout: 120
      replicaRetryLimit: 0
      scheduleTriggerConfig: {
        cronExpression: '*/5 * * * *'
        parallelism: 1
        replicaCompletionCount: 1
      }
      secrets: [
        { name: 'webhook-signing-secret', keyVaultUrl: signingSecretUri, identity: apiIdentityId }
      ]
    }
    template: {
      containers: [
        {
          name: 'background'
          image: image
          args: ['background-pass']
          resources: {
            cpu: json('0.25')
            memory: '0.5Gi'
          }
          env: commonEnv
        }
      ]
    }
  }
}

// ---- What the deployment pipeline may do ------------------------------------------------------
// Only this: put a new image on the API and the two jobs, and start the migration job.
// It cannot touch the database, Key Vault, the identities' roles or the shared resources.

var contributorRoleId = subscriptionResourceId('Microsoft.Authorization/roleDefinitions', 'b24988ac-6180-42a0-ab88-20f7382dd24c')
var identityOperatorRoleId = subscriptionResourceId('Microsoft.Authorization/roleDefinitions', 'f1a07417-d97a-45cb-824c-7a7467783830')

resource deployChangesApi 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  scope: api
  name: guid(api.id, deployPrincipalId, contributorRoleId)
  properties: {
    principalId: deployPrincipalId
    principalType: 'ServicePrincipal'
    roleDefinitionId: contributorRoleId
  }
}

resource deployChangesMigrate 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  scope: migrateJob
  name: guid(migrateJob.id, deployPrincipalId, contributorRoleId)
  properties: {
    principalId: deployPrincipalId
    principalType: 'ServicePrincipal'
    roleDefinitionId: contributorRoleId
  }
}

resource deployChangesBackground 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  scope: backgroundJob
  name: guid(backgroundJob.id, deployPrincipalId, contributorRoleId)
  properties: {
    principalId: deployPrincipalId
    principalType: 'ServicePrincipal'
    roleDefinitionId: contributorRoleId
  }
}

// Updating an app that has a user-assigned identity requires permission to assign that identity.
resource attachedIdentities 'Microsoft.ManagedIdentity/userAssignedIdentities@2023-01-31' existing = [
  for id in [apiIdentityId, migratorIdentityId]: {
    name: last(split(id, '/'))
  }
]

resource deployKeepsIdentities 'Microsoft.Authorization/roleAssignments@2022-04-01' = [
  for i in range(0, 2): {
    scope: attachedIdentities[i]
    name: guid(attachedIdentities[i].id, deployPrincipalId, identityOperatorRoleId)
    properties: {
      principalId: deployPrincipalId
      principalType: 'ServicePrincipal'
      roleDefinitionId: identityOperatorRoleId
    }
  }
]

output apiUrl string = 'https://${api.properties.configuration.ingress.fqdn}'
output migrateJobName string = migrateJob.name
output backgroundJobName string = backgroundJob.name
