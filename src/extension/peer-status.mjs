// Returns the authenticated peer identifier exposed by the bridge status contract.
export function PeerDeviceId(status)
{
	return status.peer_device_id ?? null;
}
