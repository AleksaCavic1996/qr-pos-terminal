// What this project takes from the webhook processor's resource group (azure-webhook-processor).
//
// The two projects share one PostgreSQL server and one Container Apps environment. The server has
// no public endpoint and accepts only Microsoft Entra sign-in, so the apps have to run in the
// environment that sits in the same private network. Sharing also keeps the cost at zero: one
// Burstable server is covered by the free offer, a second one would not be.
//
// Deployed into the other resource group, and limited to:
//   - a separate database, qrpos, on the shared server
//   - the migrator identity as a Microsoft Entra administrator of the server (see below)
//   - read access for the API to the one secret both projects must agree on
// It never changes the server itself or anything the webhook processor already has.

@description('Name of the PostgreSQL Flexible Server of the webhook processor.')
param postgresServerName string

param databaseName string

param migratorPrincipalId string
param migratorIdentityName string

param apiPrincipalId string

@description('Key Vault of the webhook processor. Holds the secret its API checks webhook signatures with.')
param sharedVaultName string
param signingSecretName string = 'webhook-signing-secret'

resource server 'Microsoft.DBforPostgreSQL/flexibleServers@2024-08-01' existing = {
  name: postgresServerName
}

resource database 'Microsoft.DBforPostgreSQL/flexibleServers/databases@2024-08-01' = {
  parent: server
  name: databaseName
  properties: {
    charset: 'UTF8'
    collation: 'en_US.utf8'
  }
}

// Only Azure can register an administrator, because nothing outside the private network can reach
// the server to run SQL. The administrator is the migration job's identity, which runs for a few
// seconds per deployment. It creates the API's own role with row access to qrpos only, so the
// long-running API never holds administrator rights.
// Trade-off: the migrator could reach the other project's database too. A server per project
// would remove that, at the cost of a second server.
resource migratorAdministrator 'Microsoft.DBforPostgreSQL/flexibleServers/administrators@2024-08-01' = {
  parent: server
  name: migratorPrincipalId
  properties: {
    principalType: 'ServicePrincipal'
    principalName: migratorIdentityName
    tenantId: subscription().tenantId
  }
  // The server accepts one management operation at a time.
  dependsOn: [database]
}

resource sharedVault 'Microsoft.KeyVault/vaults@2023-07-01' existing = {
  name: sharedVaultName
}

resource signingSecret 'Microsoft.KeyVault/vaults/secrets@2023-07-01' existing = {
  parent: sharedVault
  name: signingSecretName
}

var secretsUserRoleId = subscriptionResourceId('Microsoft.Authorization/roleDefinitions', '4633458b-17de-408a-b874-0445c86b69e6')

// One source of truth for the shared secret: the API reads it from the receiver's vault instead of
// keeping a copy that could drift. The role is on this one secret, not on the vault.
resource apiReadsSigningSecret 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  scope: signingSecret
  name: guid(signingSecret.id, apiPrincipalId, secretsUserRoleId)
  properties: {
    principalId: apiPrincipalId
    principalType: 'ServicePrincipal'
    roleDefinitionId: secretsUserRoleId
  }
}

output postgresHost string = server.properties.fullyQualifiedDomainName
output signingSecretUri string = signingSecret.properties.secretUri
