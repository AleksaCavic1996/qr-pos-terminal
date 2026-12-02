// Entry point for the Azure infrastructure of the QR POS terminal.
// Deployed at subscription scope, so the resource group is part of the template and one module can
// reach into the webhook processor's group for the resources the two projects share.
// Use infra/deploy.ps1: it finds the shared resources and supplies the secrets without printing them.
//
//   rg-qr-pos                 this project: identities, Key Vault, the API and its jobs, the pages
//   rg-webhook-processor      the other project: PostgreSQL server, Container Apps environment and
//                             the webhook signing secret, shared (see modules/shared.bicep)
//
// The gateway and the terminal stay on the desk: the board talks to the PC over USB, and the
// gateway calls the API over HTTPS with requests signed by the terminal's secret.
targetScope = 'subscription'

param location string = 'northeurope'
param resourceGroupName string = 'rg-qr-pos'

@description('Image tag for the API and its jobs, for example sha-<commit>.')
param imageTag string

param databaseName string = 'qrpos'

@description('Resource group of the webhook processor, which owns the shared resources.')
param sharedResourceGroupName string = 'rg-webhook-processor'
param sharedPostgresServerName string
param sharedEnvironmentName string
param sharedVaultName string

@description('The webhook processor\'s endpoint that receives payment events.')
param webhookUrl string

// GitHub issues tokens with an immutable subject: names plus numeric owner and repository ids.
// Read it with: gh api repos/<owner>/<repo>/actions/oidc/customization/sub
@description('Subject prefix of the GitHub OIDC token for the repository whose main branch may deploy.')
param githubSubjectPrefix string = 'repo:AleksaCavic1996@95768451/qr-pos-terminal@1456934346'

@description('Object id of the deploying user. Manages the secrets in Key Vault. Empty = no assignment.')
param deployerPrincipalId string = ''

@secure()
param paymentTokenSecret string
@secure()
param cashierPassword string
@secure()
param cashierJwtKey string
@secure()
param terminalSecret string

var tags = {
  project: 'qr-pos-terminal'
  managedBy: 'bicep'
}

resource resourceGroup 'Microsoft.Resources/resourceGroups@2024-03-01' = {
  name: resourceGroupName
  location: location
  tags: tags
}

resource sharedGroup 'Microsoft.Resources/resourceGroups@2024-03-01' existing = {
  name: sharedResourceGroupName
}

resource sharedEnvironment 'Microsoft.App/managedEnvironments@2025-01-01' existing = {
  scope: sharedGroup
  name: sharedEnvironmentName
}

module identities 'modules/identities.bicep' = {
  name: 'qrpos-identities'
  scope: resourceGroup
  params: {
    location: location
    tags: tags
    githubSubjectPrefix: githubSubjectPrefix
  }
}

module keyVault 'modules/keyvault.bicep' = {
  name: 'qrpos-keyvault'
  scope: resourceGroup
  params: {
    location: location
    tags: tags
    deployerPrincipalId: deployerPrincipalId
    apiPrincipalId: identities.outputs.apiPrincipalId
    paymentTokenSecret: paymentTokenSecret
    cashierPassword: cashierPassword
    cashierJwtKey: cashierJwtKey
    terminalSecret: terminalSecret
  }
}

module shared 'modules/shared.bicep' = {
  name: 'qrpos-shared'
  scope: sharedGroup
  params: {
    postgresServerName: sharedPostgresServerName
    databaseName: databaseName
    migratorPrincipalId: identities.outputs.migratorPrincipalId
    migratorIdentityName: identities.outputs.migratorIdentityName
    apiPrincipalId: identities.outputs.apiPrincipalId
    sharedVaultName: sharedVaultName
  }
}

module web 'modules/web.bicep' = {
  name: 'qrpos-web'
  scope: resourceGroup
  params: {
    tags: tags
    deployPrincipalId: identities.outputs.deployPrincipalId
  }
}

module apps 'modules/apps.bicep' = {
  name: 'qrpos-apps'
  scope: resourceGroup
  params: {
    location: location
    tags: tags
    imageTag: imageTag
    environmentId: sharedEnvironment.id
    apiIdentityId: identities.outputs.apiIdentityId
    apiIdentityName: identities.outputs.apiIdentityName
    apiPrincipalId: identities.outputs.apiPrincipalId
    apiClientId: identities.outputs.apiClientId
    migratorIdentityId: identities.outputs.migratorIdentityId
    migratorIdentityName: identities.outputs.migratorIdentityName
    migratorClientId: identities.outputs.migratorClientId
    deployPrincipalId: identities.outputs.deployPrincipalId
    postgresHost: shared.outputs.postgresHost
    databaseName: databaseName
    webUrl: web.outputs.url
    webhookUrl: webhookUrl
    signingSecretUri: shared.outputs.signingSecretUri
    tokenSecretUri: keyVault.outputs.tokenSecretUri
    passwordSecretUri: keyVault.outputs.passwordSecretUri
    jwtSecretUri: keyVault.outputs.jwtSecretUri
    terminalSecretUri: keyVault.outputs.terminalSecretUri
  }
}

output resourceGroupName string = resourceGroup.name
output apiUrl string = apps.outputs.apiUrl
output webUrl string = web.outputs.url
output webSiteName string = web.outputs.siteName
output keyVaultName string = keyVault.outputs.vaultName
output migrateJobName string = apps.outputs.migrateJobName
output backgroundJobName string = apps.outputs.backgroundJobName
output imageTag string = imageTag
output deployClientId string = identities.outputs.deployClientId
output tenantId string = tenant().tenantId
output subscriptionId string = subscription().subscriptionId
