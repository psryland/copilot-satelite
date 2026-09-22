import assert from "node:assert/strict";
import { test } from "node:test";
import { PeerDeviceId } from "../peer-status.mjs";

// Sharing must use the peer field returned by the bridge rather than looking for a local device field that is
// not part of the status contract.
test("a connected bridge status identifies the machine a session can be shared with", () =>
{
	const status = {
		peer_connected: true,
		peer_device_id: "48c8d6bff40047fb9f5c7826a54f8e1e",
		bindings: [],
	};

	assert.equal(PeerDeviceId(status), status.peer_device_id);
});

// An absent peer identifier leaves sharing disabled even if other status fields are present.
test("a status without a peer cannot identify a sharing target", () =>
{
	assert.equal(PeerDeviceId({ peer_connected: false, peer_device_id: null, bindings: [] }), null);
});
