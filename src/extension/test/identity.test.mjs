import assert from "node:assert/strict";
import { test } from "node:test";
import { Identify } from "../identity.mjs";

// What the bridge accepts, which is the whole reason this conversion exists.
const IsId = value => /^[0-9a-f]{32}$/.test(value);

// The host's session identifiers are dashed UUIDs, which are neither the right length nor all hex, so passing
// one through unchanged means the bridge refuses every real session.
test("a host session identifier becomes one the bridge will accept", () =>
{
	assert.equal(IsId("c3caece7-8d85-4d14-8c29-20805b06392d"), false);
	assert.equal(IsId(Identify("c3caece7-8d85-4d14-8c29-20805b06392d")), true);
});

// Reconnecting and retiring an earlier run both depend on a session naming itself the same way every time.
test("the same session is always named the same way", () =>
{
	assert.equal(Identify("session-a"), Identify("session-a"));
	assert.notEqual(Identify("session-a"), Identify("session-b"));
});

// Nothing promises the host's identifiers stay UUID-shaped, so any string has to produce a usable identifier.
test("an identifier of any shape is accepted", () =>
{
	for (const host_session_id of ["", "x", "Z".repeat(500), "has spaces and / slashes"])
		assert.equal(IsId(Identify(host_session_id)), true);
});
