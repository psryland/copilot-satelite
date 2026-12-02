// Copilot Satelite — Azure infrastructure.
//
// Deploys:
//   - Log Analytics workspace for container logs
//   - Container Apps managed environment (Consumption)
//   - Container App running the relay (WebSockets at wss://<fqdn>/), scaled to zero when no PC is connected
//
// The relay only joins two WebSockets that name the same pipe and copies bytes between them. The bridges run TLS with pinned
// certificates inside that pipe, so the relay never sees plain text and cannot pose as either PC.
// The relay image is a public GitHub Container Registry package built by .github/workflows/relay-image.yml, so no registry is deployed here.

targetScope = 'resourceGroup'

@description('Short prefix for resource names')
@minLength(2)
@maxLength(10)
param name_prefix string = 'satelite'

@description('Azure region for the logs and container app')
param location string = resourceGroup().location

@description('Public relay image reference, pinned by digest so each new image starts a new revision, e.g. "ghcr.io/psryland/copilot-satelite-relay@sha256:..."')
param relay_image string

resource logs 'Microsoft.OperationalInsights/workspaces@2023-09-01' = {
	name: '${name_prefix}-logs'
	location: location
	properties: {
		sku: {
			name: 'PerGB2018'
		}
		retentionInDays: 30
	}
}

resource environment 'Microsoft.App/managedEnvironments@2024-03-01' = {
	name: '${name_prefix}-env'
	location: location
	properties: {
		appLogsConfiguration: {
			destination: 'log-analytics'
			logAnalyticsConfiguration: {
				customerId: logs.properties.customerId
				sharedKey: logs.listKeys().primarySharedKey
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

resource relay 'Microsoft.App/containerApps@2024-03-01' = {
	name: '${name_prefix}-relay'
	location: location
	properties: {
		environmentId: environment.id
		workloadProfileName: 'Consumption'
		configuration: {
			// HTTP ingress carries WebSocket upgrades, so 'auto' transport is enough
			ingress: {
				external: true
				targetPort: 8080
				transport: 'auto'
				allowInsecure: false
			}
		}
		template: {
			containers: [
				{
					name: 'relay'
					image: relay_image
					resources: {
						cpu: json('0.25')
						memory: '0.5Gi'
					}
					probes: [
						{
							type: 'Liveness'
							httpGet: {
								path: '/healthz'
								port: 8080
							}
							periodSeconds: 30
						}
						{
							type: 'Readiness'
							httpGet: {
								path: '/healthz'
								port: 8080
							}
							periodSeconds: 10
						}
					]
				}
			]

			// Waiting ends live in the relay's memory, so at most one replica may run.
			// More replicas would split the two ends of one pipe across processes that cannot see each other.
			// The replica stops when no requests are open (each WebSocket is an open request) for the cool-down period, so the relay
			// costs nothing while unused. The first connection after that waits while a replica starts.
			scale: {
				minReplicas: 0
				maxReplicas: 1
				rules: [
					{
						name: 'connections'
						http: {
							metadata: {
								concurrentRequests: '1000'
							}
						}
					}
				]
			}
		}
	}
}

@description('Relay WebSocket URL to compile into the bridge as Protocol.Relay')
output relay_url string = 'wss://${relay.properties.configuration.ingress.fqdn}/'
