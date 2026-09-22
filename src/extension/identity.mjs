import { createHash } from "node:crypto";

// The protocol's identifiers are opaque 32-character hex, and the host's session identifiers are not: they are
// dashed UUIDs today and are not promised to stay that shape. Hashing gives a well-formed identifier for any of
// them, and gives the same one every time, which is what reconnecting and retiring an earlier run rely on.
export function Identify(host_session_id)
{
	return createHash("sha256").update(host_session_id).digest("hex").slice(0, 32);
}
