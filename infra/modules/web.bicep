// The cashier and customer pages: static files built by Vite, served by Static Web Apps.
// Free tier: global CDN and HTTPS at no cost. The pages call the API on its own address (CORS),
// because linking an API backend to the site needs the Standard tier.

@description('Static Web Apps runs in a few regions only, and West Europe refused new sites for this subscription.')
param location string = 'eastus2'
param tags object

@description('Principal id of the identity GitHub Actions deploys with. It reads the upload token.')
param deployPrincipalId string

resource site 'Microsoft.Web/staticSites@2024-04-01' = {
  name: 'swa-qrpos-${uniqueString(resourceGroup().id)}'
  location: location
  tags: tags
  sku: {
    name: 'Free'
    tier: 'Free'
  }
  // Files are uploaded by deploy.ps1 and by CI, not built from a linked repository.
  properties: {}
}

output siteName string = site.name
output url string = 'https://${site.properties.defaultHostname}'

var contributorRoleId = subscriptionResourceId('Microsoft.Authorization/roleDefinitions', 'b24988ac-6180-42a0-ab88-20f7382dd24c')

resource deployUploads 'Microsoft.Authorization/roleAssignments@2022-04-01' = {
  scope: site
  name: guid(site.id, deployPrincipalId, contributorRoleId)
  properties: {
    principalId: deployPrincipalId
    principalType: 'ServicePrincipal'
    roleDefinitionId: contributorRoleId
  }
}
