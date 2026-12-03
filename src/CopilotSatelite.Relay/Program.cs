using CopilotSatelite.Relay;

// Copilot Satelite relay: joins two machines that cannot reach each other directly and carries their already
// encrypted traffic between them. Only the clients listed in RELAY_CLIENTS may use it.
RelayApp.Create(args, RelayAccess.FromEnvironment()).Run();
