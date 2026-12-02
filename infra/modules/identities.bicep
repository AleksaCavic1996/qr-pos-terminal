// User-assigned managed identities. No passwords or keys exist for any of these sign-ins.
//
//   id-qrpos-api       the API and the scheduled background job: rows in the qrpos database, its own
//                      secrets in Key Vault, the webhook signing secret in the shared vault
//   id-qrpos-migrator  only the migration job: changes the schema, creates the API's database role
//   id-qrpos-deploy    GitHub Actions: rolls out new images, nothing else
//
// User-assigned (not system-assigned) so that the identities and their roles exist before the apps.

param location string
param tags object

@description('Subject prefix of the GitHub OIDC token for the repository whose main branch may deploy.')
param githubSubjectPrefix string

resource apiIdentity 'Microsoft.ManagedIdentity/userAssignedIdentities@2023-01-31' = {
  name: 'id-qrpos-api'
  location: location
  tags: tags
}

resource migratorIdentity 'Microsoft.ManagedIdentity/userAssignedIdentities@2023-01-31' = {
  name: 'id-qrpos-migrator'
  location: location
  tags: tags
}

// GitHub Actions signs in as this identity with a short-lived OIDC token. There is no client
// secret: Azure trusts a token only if GitHub issued it for this repository and the main branch.
resource deployIdentity 'Microsoft.ManagedIdentity/userAssignedIdentities@2023-01-31' = {
  name: 'id-qrpos-deploy'
  location: location
  tags: tags

  resource githubMain 'federatedIdentityCredentials' = {
    name: 'github-main'
    properties: {
      issuer: 'https://token.actions.githubusercontent.com'
      subject: '${githubSubjectPrefix}:ref:refs/heads/main'
      audiences: ['api://AzureADTokenExchange']
    }
  }
}

output apiIdentityId string = apiIdentity.id
output apiIdentityName string = apiIdentity.name
output apiPrincipalId string = apiIdentity.properties.principalId
output apiClientId string = apiIdentity.properties.clientId

output migratorIdentityId string = migratorIdentity.id
output migratorIdentityName string = migratorIdentity.name
output migratorPrincipalId string = migratorIdentity.properties.principalId
output migratorClientId string = migratorIdentity.properties.clientId

output deployPrincipalId string = deployIdentity.properties.principalId
output deployClientId string = deployIdentity.properties.clientId
